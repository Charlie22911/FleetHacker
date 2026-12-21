import hashlib
import json
import os
import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from fh_engines import zsteg, binwalk


class Engines(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        runtime = os.environ.get("FH_STEGO_RUNTIME")
        fixtures = os.environ.get("FH_STEGO_FIXTURES")
        if not runtime or not fixtures:
            raise unittest.SkipTest(
                "Set FH_STEGO_RUNTIME and FH_STEGO_FIXTURES for engine integration checks."
            )
        cls.root = Path(runtime).resolve()
        cls.fixtures = Path(fixtures).resolve()
        if not cls.root.is_dir() or not cls.fixtures.is_dir():
            raise ValueError(
                "The engine runtime and fixture paths must be existing directories."
            )

    def test_original_zsteg_recovers_generated_payload(self):
        result = zsteg(self.fixtures / "lsb.png", "png", self.root)
        expected = hashlib.sha256(
            (self.fixtures / "payload.zip").read_bytes()
        ).hexdigest()
        self.assertTrue(
            any(f.get("payloadSha256") == expected for f in result["findings"]),
            json.dumps(result)[:3000],
        )

    def test_original_binwalk_validates_appended_payload(self):
        result = binwalk(self.fixtures / "appended.jpg", "jpeg", self.root)
        expected = hashlib.sha256(
            (self.fixtures / "payload.zip").read_bytes()
        ).hexdigest()
        self.assertTrue(
            any(f.get("payloadSha256") == expected for f in result["findings"]),
            json.dumps(result)[:3000],
        )

    def test_clean_format_headers_are_informational(self):
        result = binwalk(self.fixtures / "clean.png", "png", self.root)
        self.assertFalse(
            any(f["kind"] == "validated_payload" for f in result["findings"])
        )


if __name__ == "__main__":
    unittest.main()
