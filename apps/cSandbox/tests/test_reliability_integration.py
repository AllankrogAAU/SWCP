import asyncio
import os
from uuid import uuid4

import nats
import pytest
from nats.js.api import AckPolicy, ConsumerConfig, RetentionPolicy, StreamConfig

pytestmark = pytest.mark.skipif(
    os.getenv("SANDBOX_RELIABILITY_INTEGRATION") != "1",
    reason="set SANDBOX_RELIABILITY_INTEGRATION=1 to run against JetStream",
)

NATS_URL = os.getenv("NATS_URL", "nats://localhost:4222")


def test_jetstream_deduplicates_repeated_publish_ids() -> None:
    async def run() -> None:
        connection = await nats.connect(NATS_URL)
        jetstream = connection.jetstream()
        stream_name = f"WP4_{uuid4().hex[:12].upper()}"
        subject = f"wp4.{uuid4().hex}.tasks"
        message_id = f"{uuid4()}-sandbox-0"
        stream_created = False

        try:
            await jetstream.add_stream(
                StreamConfig(
                    name=stream_name,
                    subjects=[subject],
                    retention=RetentionPolicy.WORK_QUEUE,
                    duplicate_window=60,
                )
            )
            stream_created = True
            first = await jetstream.publish(
                subject, b"task", headers={"Nats-Msg-Id": message_id}
            )
            duplicate = await jetstream.publish(
                subject, b"task", headers={"Nats-Msg-Id": message_id}
            )

            assert duplicate.duplicate
            assert duplicate.seq == first.seq
            stream_info = await jetstream.stream_info(stream_name)
            assert stream_info.state.messages == 1
        finally:
            if stream_created:
                await jetstream.delete_stream(stream_name)
            await connection.close()

    asyncio.run(run())


def test_jetstream_redelivers_unacked_work_after_worker_disconnect() -> None:
    async def run() -> None:
        connection = await nats.connect(NATS_URL)
        stream_name = f"WP4_{uuid4().hex[:12].upper()}"
        subject = f"wp4.{uuid4().hex}.tasks"
        durable = f"wp4-{uuid4().hex[:12]}"
        stream_created = False

        try:
            jetstream = connection.jetstream()
            await jetstream.add_stream(
                StreamConfig(
                    name=stream_name,
                    subjects=[subject],
                    retention=RetentionPolicy.WORK_QUEUE,
                )
            )
            stream_created = True
            await jetstream.add_consumer(
                stream_name,
                ConsumerConfig(
                    durable_name=durable,
                    filter_subject=subject,
                    ack_policy=AckPolicy.EXPLICIT,
                    ack_wait=0.3,
                    max_deliver=3,
                ),
            )
            subscription = await jetstream.pull_subscribe_bind(
                durable, stream=stream_name
            )
            await jetstream.publish(subject, b"work-in-flight")

            first_message = (await subscription.fetch(batch=1, timeout=2))[0]
            assert first_message.metadata.num_delivered == 1

            await connection.close()
            connection = await nats.connect(NATS_URL)
            await asyncio.sleep(0.7)
            subscription = await connection.jetstream().pull_subscribe_bind(
                durable, stream=stream_name
            )

            redelivered = (await subscription.fetch(batch=1, timeout=2))[0]
            assert redelivered.data == b"work-in-flight"
            assert redelivered.metadata.num_delivered == 2
            await redelivered.ack()
        finally:
            if stream_created:
                await connection.jetstream().delete_stream(stream_name)
            await connection.close()

    asyncio.run(run())
