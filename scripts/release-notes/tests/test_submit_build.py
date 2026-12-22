"""Tests for submit-build.py: SBOM arguments and requests, and the retries of an intake request."""
import argparse
import gzip
import http.client
import importlib.util
import io
import pathlib
import unittest
import urllib.parse
from unittest import mock

SCRIPT = pathlib.Path(__file__).resolve().parents[1] / "submit-build.py"
spec = importlib.util.spec_from_file_location("submit_build", SCRIPT)
submit_build = importlib.util.module_from_spec(spec)
spec.loader.exec_module(submit_build)


class ParseSbomTests(unittest.TestCase):
    def test_artifact_and_path(self):
        self.assertEqual(submit_build.parse_sbom("relay=out/relay.cdx.json"), ("relay", "out/relay.cdx.json"))

    def test_bare_path_is_the_whole_build(self):
        self.assertEqual(submit_build.parse_sbom("sbom.cdx.json"), ("", "sbom.cdx.json"))
        self.assertEqual(submit_build.parse_sbom("=sbom.cdx.json"), ("", "sbom.cdx.json"))

    def test_missing_path_is_refused(self):
        with self.assertRaises(argparse.ArgumentTypeError):
            submit_build.parse_sbom("relay=")


class SbomRequestTests(unittest.TestCase):
    endpoint = "https://api.example.test/api/v4/ReleaseNotes/Builds"
    token = "t" * 40

    def test_artifact_sbom_is_posted_gzip_to_the_receipt(self):
        raw = b'{"bomFormat":"CycloneDX","specVersion":"1.6"}'
        request = submit_build.sbom_request(self.endpoint + "/", self.token, "00000000-0000-0000-0000-000000000001",
                                            "ResgridRelay-Console-2.1.40-linux-x64.tar.gz", raw)
        url = urllib.parse.urlsplit(request.full_url)
        self.assertEqual(url.path, "/api/v4/ReleaseNotes/Builds/00000000-0000-0000-0000-000000000001/Sboms")
        self.assertEqual(urllib.parse.parse_qs(url.query), {"subject": ["ResgridRelay-Console-2.1.40-linux-x64.tar.gz"]})
        self.assertEqual(request.get_method(), "POST")
        self.assertEqual(request.get_header("Content-encoding"), "gzip")
        self.assertEqual(request.get_header("X-resgrid-release-producer"), self.token)
        self.assertEqual(gzip.decompress(request.data), raw)

    def test_whole_build_sbom_has_no_subject(self):
        request = submit_build.sbom_request(self.endpoint, self.token, "abc", "", b"{}")
        self.assertEqual(urllib.parse.urlsplit(request.full_url).query, "")

    def test_same_document_compresses_identically(self):
        first = submit_build.sbom_request(self.endpoint, self.token, "abc", "", b"{}")
        second = submit_build.sbom_request(self.endpoint, self.token, "abc", "", b"{}")
        self.assertEqual(first.data, second.data)


class TruncatedResponse(io.BytesIO):
    def read(self, *_):
        raise http.client.IncompleteRead(b'{"buildId":')


class SendTests(unittest.TestCase):
    def send(self, *responses):
        """Sends one request to an opener giving these responses; returns the result and the bodies sent."""
        sent, answers = [], iter(responses)

        def opened(request, timeout):
            sent.append(request.data)
            answer = next(answers)
            if isinstance(answer, Exception):
                raise answer
            return answer

        request = submit_build.sbom_request("https://api.example.test/Builds", "t" * 40, "abc", "", b"{}")
        with mock.patch.object(submit_build.time, "sleep"):
            try:
                return submit_build.send(mock.Mock(open=opened), request), sent
            except submit_build.Unavailable as error:
                return error, sent

    def test_a_response_cut_off_after_the_post_is_retried_with_the_same_body(self):
        for first in (TruncatedResponse(), io.BytesIO(b'{"buildId":'), ConnectionResetError()):
            with self.subTest(type(first).__name__):
                result, sent = self.send(first, io.BytesIO(b'{"buildId": "abc"}'))
                self.assertEqual(result, {"buildId": "abc"})
                self.assertEqual(len(sent), 2)
                self.assertEqual(sent[0], sent[1])

    def test_an_intake_that_keeps_cutting_off_is_unavailable(self):
        result, sent = self.send(*(TruncatedResponse() for _ in range(5)))
        self.assertIsInstance(result, submit_build.Unavailable)
        self.assertEqual(len(sent), 5)


if __name__ == "__main__":
    unittest.main()
