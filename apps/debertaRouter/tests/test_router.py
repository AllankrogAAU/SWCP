import unittest
import json

from router import backend_for_class, format_model_input, prepare_sandbox_data


class DebertaRouterTests(unittest.TestCase):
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


if __name__ == "__main__":
    unittest.main()
