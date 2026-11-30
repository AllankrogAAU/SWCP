import unittest

from router import backend_for_class, format_model_input


class DebertaRouterTests(unittest.TestCase):
    def test_formats_category_and_source_code_with_one_newline(self) -> None:
        self.assertEqual(
            "loops\nint main() { return 0; }",
            format_model_input("loops", "int main() { return 0; }"),
        )

    def test_maps_classifier_classes_to_llm_backends(self) -> None:
        self.assertEqual("azure", backend_for_class(0))
        self.assertEqual("local", backend_for_class(1))

    def test_rejects_unknown_classifier_classes(self) -> None:
        with self.assertRaises(ValueError):
            backend_for_class(2)


if __name__ == "__main__":
    unittest.main()
