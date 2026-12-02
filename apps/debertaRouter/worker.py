import asyncio
import contextlib
import json
import logging
import os
import signal
import time
from pathlib import Path
from typing import Any

import nats
from nats.errors import TimeoutError as NatsTimeoutError
from nats.js.api import AckPolicy, ConsumerConfig, RetentionPolicy, StreamConfig

from router import DebertaSubmissionRouter, prepare_sandbox_data

NATS_URL = os.getenv("NATS_URL", "nats://localhost:4222")
TASK_STREAM = "ROUTING_TASKS"
TASK_SUBJECT = "routing.tasks"
TASK_DURABLE = "deberta-router-workers"
RESULT_STREAM = "ROUTING_RESULTS"
RESULT_SUBJECT = "routing.results"
ROUTER_MODE = os.getenv("DEBERTA_ROUTER_MODE", "model").strip().lower()
MODEL_PATH = Path(os.getenv("DEBERTA_MODEL_PATH", "/models/assignment_title+staticAnalysis+compilation_exitCode"))
HEALTH_FILE = os.getenv("ROUTER_HEALTH_FILE", "/tmp/healthy")

logging.basicConfig(level=os.getenv("LOG_LEVEL", "INFO"))
logger = logging.getLogger("deberta-router")


def touch_health_file() -> None:
    try:
        with open(HEALTH_FILE, "w", encoding="utf-8") as handle:
            handle.write(str(time.time()))
    except OSError:
        logger.exception("Could not write health heartbeat to %s", HEALTH_FILE)


def load_router() -> DebertaSubmissionRouter | None:
    if ROUTER_MODE == "model":
        return DebertaSubmissionRouter.from_pretrained(MODEL_PATH)
    if ROUTER_MODE == "stub":
        return None
    raise RuntimeError(f"Unsupported DEBERTA_ROUTER_MODE {ROUTER_MODE!r}.")


def classify_task(payload: dict[str, Any], model_router: DebertaSubmissionRouter | None) -> dict[str, Any]:
    submission_id = payload["submissionId"]
    if model_router is None:
        return {"submissionId": submission_id, "route": "azure", "error": None}

    sandbox_data = prepare_sandbox_data(payload["sandbox"])
    route = model_router.route(payload["sourceCode"], sandbox_data)
    return {"submissionId": submission_id, "route": route, "error": None}


async def process_message(message, jetstream, model_router: DebertaSubmissionRouter | None) -> None:
    payload = json.loads(message.data.decode("utf-8"))
    submission_id = payload["submissionId"]
    trace_parent = (message.headers or {}).get("traceparent") or payload.get("traceParent")
    headers = {"Nats-Msg-Id": f"{submission_id}-routing-result"}
    if trace_parent:
        headers["traceparent"] = trace_parent

    try:
        result = await asyncio.to_thread(classify_task, payload, model_router)
    except Exception as exc:
        logger.exception("Failed to classify submission %s", submission_id)
        result = {"submissionId": submission_id, "route": None, "error": str(exc)}

    await jetstream.publish(
        RESULT_SUBJECT,
        json.dumps(result).encode("utf-8"),
        headers=headers,
    )
    await message.ack()
    touch_health_file()


async def heartbeat_loop(stop_event: asyncio.Event) -> None:
    while not stop_event.is_set():
        touch_health_file()
        with contextlib.suppress(asyncio.TimeoutError):
            await asyncio.wait_for(stop_event.wait(), timeout=5.0)


async def run() -> None:
    model_router = await asyncio.to_thread(load_router)
    nc = await nats.connect(servers=[NATS_URL])
    js = nc.jetstream()

    await js.add_stream(
        StreamConfig(
            name=TASK_STREAM,
            subjects=[TASK_SUBJECT],
            retention=RetentionPolicy.WORK_QUEUE,
            duplicate_window=600,
        )
    )
    await js.add_stream(
        StreamConfig(
            name=RESULT_STREAM,
            subjects=[RESULT_SUBJECT],
            retention=RetentionPolicy.WORK_QUEUE,
            duplicate_window=600,
        )
    )

    sub = await js.pull_subscribe(
        TASK_SUBJECT,
        durable=TASK_DURABLE,
        stream=TASK_STREAM,
        config=ConsumerConfig(
            ack_policy=AckPolicy.EXPLICIT,
            ack_wait=30,
            max_deliver=5,
        ),
    )

    stop_event = asyncio.Event()
    loop = asyncio.get_running_loop()
    for sig in (signal.SIGINT, signal.SIGTERM):
        with contextlib.suppress(NotImplementedError):
            loop.add_signal_handler(sig, stop_event.set)

    heartbeat_task = asyncio.create_task(heartbeat_loop(stop_event))
    logger.info("DeBERTa router worker started (mode=%s)", ROUTER_MODE)

    try:
        while not stop_event.is_set():
            try:
                messages = await sub.fetch(1, timeout=1.0)
            except NatsTimeoutError:
                continue

            for message in messages:
                await process_message(message, js, model_router)
    finally:
        stop_event.set()
        await heartbeat_task
        await nc.drain()


if __name__ == "__main__":
    asyncio.run(run())
