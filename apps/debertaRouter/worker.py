import asyncio
import contextlib
from datetime import UTC, datetime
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
ROUTER_BATCH_SIZE = max(1, int(os.getenv("DEBERTA_BATCH_SIZE", "8")))
ROUTER_BATCH_TIMEOUT_S = max(0.005, float(os.getenv("DEBERTA_BATCH_TIMEOUT_S", "0.02")))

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


def classify_batch(
    payloads: list[dict[str, Any]],
    model_router: DebertaSubmissionRouter | None,
) -> list[dict[str, Any]]:
    if not payloads:
        return []
    if model_router is None:
        return [
            {"submissionId": p["submissionId"], "route": "azure", "error": None}
            for p in payloads
        ]

    batch_items = [
        (p["sourceCode"], prepare_sandbox_data(p["sandbox"]))
        for p in payloads
    ]
    routes = model_router.route_batch(batch_items)
    return [
        {"submissionId": p["submissionId"], "route": route, "error": None}
        for p, route in zip(payloads, routes, strict=True)
    ]


async def process_batch(
    messages: list[Any],
    jetstream: Any,
    model_router: DebertaSubmissionRouter | None,
) -> None:
    parsed_items: list[tuple[Any, dict[str, Any], str | None, str | None]] = []
    now = datetime.now(UTC)
    stage_started = time.perf_counter()

    for message in messages:
        payload = json.loads(message.data.decode("utf-8"))
        submission_id = payload["submissionId"]
        trace_parent = (message.headers or {}).get("traceparent") or payload.get("traceParent")
        trace_parts = trace_parent.split("-") if trace_parent else []
        trace_id = trace_parts[1] if len(trace_parts) == 4 else None
        queue_wait_ms = 0.0
        msg_ts = getattr(getattr(message, "metadata", None), "timestamp", None)
        if msg_ts is not None:
            if msg_ts.tzinfo is None:
                msg_ts = msg_ts.replace(tzinfo=UTC)
            queue_wait_ms = max(0.0, round((now - msg_ts).total_seconds() * 1000.0, 2))

        logger.info(
            json.dumps(
                {
                    "event_name": "pipeline.stage.started",
                    "stage": "routing",
                    "submission_id": str(submission_id),
                    "trace_id": trace_id,
                    "queue_wait_ms": queue_wait_ms,
                    "batch_size": len(messages),
                    "status": "processing",
                }
            )
        )
        parsed_items.append((message, payload, trace_parent, trace_id))

    payloads = [item[1] for item in parsed_items]
    try:
        results = await asyncio.to_thread(classify_batch, payloads, model_router)
    except Exception:
        # Isolate per-message failures if a batched pass raises unexpectedly
        results = []
        for payload in payloads:
            try:
                results.append((await asyncio.to_thread(classify_batch, [payload], model_router))[0])
            except Exception as exc:
                submission_id = payload["submissionId"]
                logger.exception("Failed to classify submission %s", submission_id)
                results.append({"submissionId": submission_id, "route": None, "error": str(exc)})

    duration_ms = round((time.perf_counter() - stage_started) * 1000.0, 2)
    for (message, payload, trace_parent, trace_id), result in zip(parsed_items, results, strict=True):
        submission_id = payload["submissionId"]
        headers = {"Nats-Msg-Id": f"{submission_id}-routing-result"}
        if trace_parent:
            headers["traceparent"] = trace_parent
        await jetstream.publish(
            RESULT_SUBJECT,
            json.dumps(result).encode("utf-8"),
            headers=headers,
        )
        await message.ack()
        event = {
            "event_name": (
                "pipeline.stage.failed"
                if result.get("error") is not None
                else "pipeline.stage.completed"
            ),
            "stage": "routing",
            "submission_id": str(submission_id),
            "trace_id": trace_id,
            "duration_ms": duration_ms,
            "batch_size": len(messages),
            "route": result.get("route"),
            "status": "failed" if result.get("error") is not None else "completed",
        }
        if result.get("error") is not None:
            event["error_type"] = "classification_error"
            logger.error(json.dumps(event))
        else:
            logger.info(json.dumps(event))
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
    logger.info(
        "DeBERTa router worker started (mode=%s, batch_size=%d, batch_timeout_s=%.3f)",
        ROUTER_MODE,
        ROUTER_BATCH_SIZE,
        ROUTER_BATCH_TIMEOUT_S,
    )

    try:
        while not stop_event.is_set():
            try:
                messages = await sub.fetch(ROUTER_BATCH_SIZE, timeout=ROUTER_BATCH_TIMEOUT_S)
            except NatsTimeoutError:
                continue

            await process_batch(messages, js, model_router)
    finally:
        stop_event.set()
        await heartbeat_task
        await nc.drain()


if __name__ == "__main__":
    asyncio.run(run())
