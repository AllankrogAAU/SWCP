import asyncio
import contextlib
import unittest
import json
import sys
import types
from unittest.mock import patch

from router import DebertaSubmissionRouter, backend_for_class, format_model_input, prepare_sandbox_data
from worker import process_batch


class FakeMessage:
    def __init__(self, data: bytes, headers: dict[str, str]) -> None:
        self.data = data
        self.headers = headers
        self.metadata = None
        self.acknowledged = False

    async def ack(self) -> None:
        self.acknowledged = True


class FakeJetStream:
    def __init__(self) -> None:
        self.published: list[tuple[str, bytes, dict[str, str] | None]] = []

    async def publish(
        self,
        subject: str,
        payload: bytes,
        headers: dict[str, str] | None = None,
    ) -> None:
        self.published.append((subject, payload, headers))


class DebertaRouterTests(unittest.TestCase):
    def test_process_batch_logs_and_propagates_trace_id(self) -> None:
        trace_parent = "00-0123456789abcdef0123456789abcdef-0123456789abcdef-01"
        message = FakeMessage(
            json.dumps(
                {
                    "submissionId": "submission-123",
                    "sourceCode": "int main(void) { return 0; }",
                    "sandbox": {},
                }
            ).encode(),
            {"traceparent": trace_parent},
        )
        jetstream = FakeJetStream()

        with (
            self.assertLogs("deberta-router", level="INFO") as captured,
            patch("worker.touch_health_file"),
        ):
            asyncio.run(process_batch([message], jetstream, None))

        events = [json.loads(record.getMessage()) for record in captured.records]
        self.assertEqual(
            ["pipeline.stage.started", "pipeline.stage.completed"],
            [event["event_name"] for event in events],
        )
        for event in events:
            self.assertEqual("submission-123", event["submission_id"])
            self.assertEqual("routing", event["stage"])
            self.assertEqual("0123456789abcdef0123456789abcdef", event["trace_id"])

        subject, payload, headers = jetstream.published[0]
        self.assertEqual("routing.results", subject)
        self.assertEqual(trace_parent, headers["traceparent"])
        self.assertEqual("submission-123", json.loads(payload)["submissionId"])
        self.assertTrue(message.acknowledged)

    def test_process_batch_failure_log_includes_submission_stage_and_trace(self) -> None:
        trace_parent = "00-0123456789abcdef0123456789abcdef-0123456789abcdef-01"
        message = FakeMessage(
            json.dumps(
                {
                    "submissionId": "submission-456",
                    "sourceCode": "int main(void) { return 0; }",
                    "sandbox": {},
                }
            ).encode(),
            {"traceparent": trace_parent},
        )
        jetstream = FakeJetStream()

        class FailingRouter:
            def route_batch(self, items: list[object]) -> list[str]:
                if items:
                    raise RuntimeError("classifier unavailable")
                return []

        with (
            self.assertLogs("deberta-router", level="ERROR") as captured,
            patch("worker.touch_health_file"),
        ):
            asyncio.run(process_batch([message], jetstream, FailingRouter()))

        failure_events = [
            json.loads(record.getMessage())
            for record in captured.records
            if record.getMessage().startswith("{")
        ]
        failure_event = next(
            event for event in failure_events
            if event["event_name"] == "pipeline.stage.failed"
        )
        self.assertEqual("submission-456", failure_event["submission_id"])
        self.assertEqual("routing", failure_event["stage"])
        self.assertEqual("0123456789abcdef0123456789abcdef", failure_event["trace_id"])
        self.assertEqual("failed", failure_event["status"])
        subject, payload, headers = jetstream.published[0]
        self.assertEqual("routing.results", subject)
        self.assertEqual(trace_parent, headers["traceparent"])
        self.assertIn("error", json.loads(payload))
        self.assertTrue(message.acknowledged)

    def test_formats_ablation_input_like_training_pipeline(self) -> None:
        source_code = "int main() { return 0; }"
        sandbox_payload = {
            "compilation": {
                "success": True,
                "stderr": "e" * 30,
                "stdout": "o" * 80,
                "exitCode": 0,
            },
            "testResults": [
                {
                    "passed": False,
                    "stdout": "t" * 80,
                    "stderr": "s" * 30,
                    "exitCode": 124,
                }
            ],
            "errorClassification": "run_timeout",
        }
        sandbox_data = prepare_sandbox_data(sandbox_payload)
        result = format_model_input(source_code, sandbox_data)

        parsed = json.loads(result)
        self.assertEqual(list(parsed), ["source_code", "sandbox"])
        self.assertEqual(parsed["source_code"], source_code)
        sandbox = parsed["sandbox"]
        self.assertEqual(list(sandbox["compilation"]), ["success", "stderr", "stdout"])
        self.assertEqual(sandbox["compilation"]["stderr"], "e" * 25)
        self.assertEqual(sandbox["compilation"]["stdout"], "o" * 78)
        self.assertEqual(sandbox["testResults"][0]["stdout"], "t" * 78)
        self.assertEqual(sandbox["testResults"][0]["stderr"], "s" * 25)
        self.assertEqual(sandbox["testResults"][0]["exitCode"], 124)
        self.assertEqual(sandbox["errorClassification"], "run_timeout")
        self.assertEqual(result, json.dumps(parsed, ensure_ascii=False, separators=(",", ":")))

    def test_maps_classifier_classes_to_llm_backends(self) -> None:
        self.assertEqual("azure", backend_for_class(0))
        self.assertEqual("local", backend_for_class(1))

    def test_rejects_unknown_classifier_classes(self) -> None:
        with self.assertRaises(ValueError):
            backend_for_class(2)

    def test_route_batch_maps_fake_classifier_predictions_to_backends(self) -> None:
        class FakeTokenizer:
            def __init__(self) -> None:
                self.items: list[str] = []

            def __call__(self, items: list[str], **kwargs: object) -> dict[str, object]:
                self.items = items
                return {"input_ids": object()}

        class FakeModel:
            config = types.SimpleNamespace(max_position_embeddings=128)

            def __init__(self) -> None:
                self.calls = 0

            def __call__(self, **encoded: object) -> types.SimpleNamespace:
                self.calls += 1
                return types.SimpleNamespace(logits=[0, 1])

        torch_stub = types.ModuleType("torch")
        setattr(torch_stub, "inference_mode", contextlib.nullcontext)
        setattr(torch_stub, "argmax", lambda logits, dim: types.SimpleNamespace(
            tolist=lambda: logits
        ))
        tokenizer = FakeTokenizer()
        model = FakeModel()
        router = DebertaSubmissionRouter(tokenizer, model)
        sandbox_data = {
            "compilation": {"success": True, "stderr": "", "stdout": ""},
            "testResults": [],
            "errorClassification": None,
        }

        with patch.dict(sys.modules, {"torch": torch_stub}):
            routes = router.route_batch(
                [
                    ("int main() { return 0; }", sandbox_data),
                    ("int main() { return 1; }", sandbox_data),
                ]
            )

        self.assertEqual(["azure", "local"], routes)
        self.assertEqual(1, model.calls)
        self.assertEqual(2, len(tokenizer.items))
        self.assertEqual("int main() { return 0; }", json.loads(tokenizer.items[0])["source_code"])
        self.assertEqual("int main() { return 1; }", json.loads(tokenizer.items[1])["source_code"])


if __name__ == "__main__":
    unittest.main()
