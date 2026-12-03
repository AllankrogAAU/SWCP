import json
from pathlib import Path
from typing import Any


def prepare_sandbox_data(sandbox_payload: dict[str, Any]) -> dict[str, Any]:
    compilation = sandbox_payload["compilation"]
    return {
        "compilation": {
            "success": compilation["success"],
            "stderr": compilation["stderr"][:25],
            "stdout": compilation["stdout"][:78],
        },
        "testResults": [
            {
                "passed": test["passed"],
                "stdout": test["stdout"][:78],
                "stderr": test["stderr"][:25],
                "exitCode": test["exitCode"],
            }
            for test in sandbox_payload["testResults"]
        ],
        "errorClassification": sandbox_payload["errorClassification"],
    }


def format_model_input(source_code: str, sandbox_data: dict[str, Any]) -> str:
    model_data = {"source_code": source_code, "sandbox": sandbox_data}
    return json.dumps(model_data, ensure_ascii=False, separators=(",", ":"))


def backend_for_class(class_id: int) -> str:
    if class_id == 0:
        return "azure"
    if class_id == 1:
        return "local"
    raise ValueError(f"Unsupported DeBERTa class id {class_id}.")


class DebertaSubmissionRouter:
    def __init__(self, tokenizer: Any, model: Any, device: Any = None) -> None:
        self.tokenizer = tokenizer
        self.model = model
        self.device = device
        self.max_length = int(model.config.max_position_embeddings)
        if self.max_length < 1:
            raise ValueError("The DeBERTa model must define a positive max position length.")

    @classmethod
    def from_pretrained(cls, model_path: Path) -> "DebertaSubmissionRouter":
        import torch
        from transformers import AutoModelForSequenceClassification, AutoTokenizer

        device = torch.device("cuda" if torch.cuda.is_available() else "cpu")
        tokenizer = AutoTokenizer.from_pretrained(model_path, local_files_only=True)
        model = AutoModelForSequenceClassification.from_pretrained(
            model_path,
            local_files_only=True,
            use_safetensors=True,
        )
        if device.type == "cuda":
            model = model.half()
        model.to(device)
        model.eval()
        return cls(tokenizer, model, device=device)

    def route_batch(self, items: list[tuple[str, dict[str, Any]]]) -> list[str]:
        import torch

        if not items:
            return []

        model_inputs = [
            format_model_input(source_code, sandbox_data)
            for source_code, sandbox_data in items
        ]
        encoded = self.tokenizer(
            model_inputs,
            return_tensors="pt",
            padding=True,
            truncation=True,
            max_length=self.max_length,
        )
        if self.device is not None:
            encoded = {k: v.to(self.device) for k, v in encoded.items()}
        with torch.inference_mode():
            logits = self.model(**encoded).logits
            class_ids = torch.argmax(logits, dim=-1).tolist()
        return [backend_for_class(int(class_id)) for class_id in class_ids]

    def route(self, source_code: str, sandbox_data: dict[str, Any]) -> str:
        return self.route_batch([(source_code, sandbox_data)])[0]
