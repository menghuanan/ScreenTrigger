import json
from pathlib import Path
import unittest

from backend.vision.observation import validate
from backend.vision.types import RecognitionError


class RecognitionVectors(unittest.TestCase):
    def test_contract(self):
        source = Path(__file__).resolve().parents[2] / "schema/recognition-v2.cases.json"
        cases = json.loads(source.read_text(encoding="utf8"))
        for case in cases:
            with self.subTest(case=case["id"]):
                if case["expect"]["valid"]:
                    validate(case["value"])
                else:
                    with self.assertRaises(RecognitionError):
                        validate(case["value"])
        for score in (float("nan"), float("inf")):
            cases[0]["value"]["matches"][0]["confidence"] = score
            with self.assertRaises(RecognitionError):
                validate(cases[0]["value"])
