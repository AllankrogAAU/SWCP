from pathlib import Path
from typing import Any


def format_model_input(category: str, source_code: str) -> str:
    return f"{category}\n{source_code}"


def backend_for_class(class_id: int) -> str:
    if class_id == 0:
        return "azure"
    if class_id == 1:
        return "local"
    raise ValueError(f"Unsupported DeBERTa class id {class_id}.")


class DebertaSubmissionRouter:
    def __init__(self, tokenizer: Any, model: Any) -> None:
        self.tokenizer = tokenizer
        self.model = model
        self.max_length = int(model.config.max_position_embeddings)
        if self.max_length < 1:
            raise ValueError("The DeBERTa model must define a positive max position length.")

    @classmethod
    def from_pretrained(cls, model_path: Path) -> "DebertaSubmissionRouter":
        from transformers import AutoModelForSequenceClassification, AutoTokenizer

        tokenizer = AutoTokenizer.from_pretrained(model_path, local_files_only=True)
        model = AutoModelForSequenceClassification.from_pretrained(
            model_path,
            local_files_only=True,
            use_safetensors=True,
        )
        model.eval()
        return cls(tokenizer, model)

    def route(self, category: str, source_code: str) -> str:
        import torch

        model_input = format_model_input(category, source_code)
        encoded = self.tokenizer(
            model_input,
            return_tensors="pt",
            truncation=True,
            max_length=self.max_length,
        )
        with torch.inference_mode():
            logits = self.model(**encoded).logits
            class_id = int(torch.argmax(logits, dim=-1).item())
        return backend_for_class(class_id)
