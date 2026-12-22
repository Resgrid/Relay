"""Tests for github-receipt.py: a re-run keeps the receipt an earlier attempt made for the same build."""
import importlib.util
import json
import os
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

SCRIPT = Path(__file__).resolve().parent.parent / "github-receipt.py"
spec = importlib.util.spec_from_file_location("github_receipt", SCRIPT)
github_receipt = importlib.util.module_from_spec(spec)
spec.loader.exec_module(github_receipt)


class PreviousReceiptTests(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.folder = Path(folder.name)

    def receipt(self, name, attempt, notes, status="succeeded", digest="sha256:1", previous="none"):
        (self.folder / "notes").write_text(notes, encoding="utf-8")
        (self.folder / "artifacts").write_text(json.dumps([{"name": "relay", "digest": digest}]), encoding="utf-8")
        environment = dict(GITHUB_REPOSITORY="Resgrid/Relay", GITHUB_WORKFLOW="Release", GITHUB_RUN_ID="7", GITHUB_REF="refs/heads/master",
                           GITHUB_RUN_ATTEMPT=str(attempt), GITHUB_SHA="abc", GITHUB_SERVER_URL="https://github.com")
        argv = ["github-receipt.py", "--product", "relay", "--build", "2026.12.1", "--job", "release", "--status", status,
                "--notes", str(self.folder / "notes"), "--artifacts", str(self.folder / "artifacts"),
                "--previous", str(self.folder / previous), "--output", str(self.folder / name)]
        with mock.patch.dict(os.environ, environment), mock.patch.object(sys, "argv", argv):
            github_receipt.main()
        return (self.folder / name).read_bytes()

    def test_a_retry_of_the_same_build_keeps_the_receipt_byte_for_byte(self):
        first = self.receipt("first", 1, "Fixes caf\u00e9.")
        self.assertEqual(self.receipt("second", 2, "Edited since.", previous="first"), first)

    def test_a_failed_retry_does_not_replace_the_receipt_of_the_success(self):
        first = self.receipt("first", 1, "Notes.")
        self.assertEqual(self.receipt("second", 2, "Notes.", previous="first", status="failed"), first)

    def test_a_failed_attempt_or_other_artifacts_get_a_new_receipt(self):
        self.receipt("failed", 1, "Notes.", status="failed")
        self.receipt("first", 1, "Notes.")
        for case in (dict(previous="failed"), dict(previous="first", digest="sha256:2")):
            with self.subTest(case):
                self.assertEqual(json.loads(self.receipt("second", 2, "Notes.", **case))["attempt"], 2)


if __name__ == "__main__":
    unittest.main()
