"""Tests for relay-artifacts.py. Run from the repository root:  python3 -m unittest discover -s scripts/release-notes/tests"""
import hashlib
import importlib.util
import json
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

SCRIPT = Path(__file__).resolve().parent.parent / "relay-artifacts.py"
spec = importlib.util.spec_from_file_location("relay_artifacts", SCRIPT)
relay_artifacts = importlib.util.module_from_spec(spec)
spec.loader.exec_module(relay_artifacts)

DIGEST = "sha256:" + "ab" * 32


def run(dist, output, *extra):
    argv = ["relay-artifacts.py", "--dist", str(dist), "--version", "2.1.40", "--output", str(output), *extra]
    with mock.patch.object(sys, "argv", argv), mock.patch.object(relay_artifacts, "warn") as warn:
        relay_artifacts.main()
    return json.loads(output.read_text(encoding="utf-8")), warn


class RelayArtifactsTests(unittest.TestCase):
    def setUp(self):
        self.folder = tempfile.TemporaryDirectory()
        self.dist = Path(self.folder.name) / "dist"
        self.dist.mkdir()
        self.output = Path(self.folder.name) / "artifacts.json"

    def tearDown(self):
        self.folder.cleanup()

    def add(self, name, content=b"archive"):
        (self.dist / name).write_bytes(content)

    def test_each_archive_gets_its_platform_architecture_and_file_digest(self):
        self.add("ResgridRelay-Desktop-2.1.40-win-x64.zip", b"desktop")
        self.add("ResgridRelay-Console-2.1.40-linux-arm64.tar.gz")
        self.add("ResgridRelay-Console-2.1.40-osx-x64.tar.gz")
        artifacts, _ = run(self.dist, self.output)
        self.assertEqual([(a["name"], a["platform"], a["architecture"]) for a in artifacts], [
            ("ResgridRelay-Console-2.1.40-linux-arm64.tar.gz", "linux", "arm64"),
            ("ResgridRelay-Console-2.1.40-osx-x64.tar.gz", "macos", "x64"),
            ("ResgridRelay-Desktop-2.1.40-win-x64.zip", "windows", "x64"),
        ])
        desktop = artifacts[2]
        self.assertEqual(desktop["version"], "2.1.40")
        self.assertEqual(desktop["digest"], "sha256:" + hashlib.sha256(b"desktop").hexdigest())
        self.assertNotIn("variant", desktop)

    def test_checksums_and_image_record_are_not_artifacts(self):
        self.add("SHA256SUMS")
        self.add("docker-image.txt")
        artifacts, warn = run(self.dist, self.output)
        self.assertEqual(artifacts, [])
        warn.assert_not_called()

    def test_an_archive_of_another_version_is_left_out_with_a_warning(self):
        self.add("ResgridRelay-Console-2.1.39-win-x64.zip")
        artifacts, warn = run(self.dist, self.output)
        self.assertEqual(artifacts, [])
        warn.assert_called_once()

    def test_the_docker_image_is_the_relay_component_nominations_look_for(self):
        artifacts, _ = run(self.dist, self.output, "--docker-image", "resgridllc/resgridrelay", "--docker-digest", DIGEST)
        self.assertEqual(artifacts, [dict(name="relay", platform="docker", version="2.1.40",
                                          registry="resgridllc/resgridrelay", digest=DIGEST)])

    def test_a_malformed_docker_digest_is_dropped_not_sent(self):
        artifacts, warn = run(self.dist, self.output, "--docker-image", "resgridllc/resgridrelay", "--docker-digest", "sha256:xyz")
        self.assertNotIn("digest", artifacts[0])
        warn.assert_called_once()

    def test_no_docker_image_means_no_docker_entry(self):
        artifacts, _ = run(self.dist, self.output, "--docker-digest", DIGEST)
        self.assertEqual(artifacts, [])

    def test_a_missing_dist_folder_gives_an_empty_list(self):
        artifacts, _ = run(Path(self.folder.name) / "absent", self.output)
        self.assertEqual(artifacts, [])


if __name__ == "__main__":
    unittest.main()
