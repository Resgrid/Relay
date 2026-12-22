#!/usr/bin/env python3
"""Submit or replay a build receipt, and the SBOMs that describe it, without logging credentials or submitted prose.

Each --sbom is PATH (an SBOM of the whole build) or ARTIFACT=PATH (an SBOM of the receipt artifact of that name). Every
SBOM is a CycloneDX 1.2+ or SPDX 2.2+ JSON document of at most 50 MiB, sent gzip-compressed. Replaying the same receipt
and SBOM files is safe: the intake answers an exact repeat with the records it already holds.
"""
import argparse
import gzip
import http.client
import json
import os
import time
import urllib.error
import urllib.parse
import urllib.request

MAX_RECEIPT = 1_048_576
MAX_SBOM = 50 * 1024 * 1024
# Seconds for the whole submission and, of those, for the receipt; the SBOMs share what is left. The release job's timeout
# leaves room for it, so that slow retries end in a report of what to replay, not in a cancelled job.
TOTAL_BUDGET = 900
RECEIPT_BUDGET = 360
REQUEST_TIMEOUT = 60


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, request, body, code, message, headers, url):
        return None


class Rejected(Exception):
    """The intake refused the request; retrying the same request cannot succeed."""

    def __init__(self, code):
        super().__init__(f"HTTP {code}")
        self.code = code


class Unavailable(Exception):
    """The intake could not be reached or kept failing; replay the same files later."""


def parse_sbom(value):
    """Splits ARTIFACT=PATH; a bare PATH (or =PATH) describes the whole build."""
    subject, separator, path = value.partition("=")
    if not separator:
        subject, path = "", value
    if not path:
        raise argparse.ArgumentTypeError("--sbom needs a file path")
    return subject.strip(), path


def sbom_request(endpoint, token, build_id, subject, raw):
    url = endpoint.rstrip("/") + "/" + urllib.parse.quote(build_id, safe="") + "/Sboms"
    if subject:
        url += "?" + urllib.parse.urlencode({"subject": subject})
    return urllib.request.Request(url, data=gzip.compress(raw, mtime=0), headers={
        "Content-Type": "application/json", "Content-Encoding": "gzip", "X-Resgrid-Release-Producer": token,
    }, method="POST")


def is_receipt_result(result):
    return isinstance(result, dict) and isinstance(result.get("buildId"), str) and bool(result["buildId"].strip())


def is_sbom_result(result):
    return isinstance(result, dict) and isinstance(result.get("sha256"), str) and bool(result["sha256"].strip())


def send(opener, request, is_usable, budget):
    """Posts the request and returns the answer is_usable accepts; no attempt starts once budget seconds have passed."""
    deadline = time.monotonic() + budget
    for attempt in range(5):
        try:
            with opener.open(request, timeout=max(1, min(REQUEST_TIMEOUT, deadline - time.monotonic()))) as response:
                result = json.load(response)
            if is_usable(result):
                return result
            # Valid JSON of another shape is no confirmation, just like incomplete JSON.
            delay = 2 ** attempt
        except urllib.error.HTTPError as error:
            if not (error.code == 429 or 500 <= error.code <= 599):
                raise Rejected(error.code) from None
            raw_delay = error.headers.get("Retry-After", "")
            delay = min(int(raw_delay), 60) if raw_delay.isdigit() else 2 ** attempt
        except (OSError, http.client.HTTPException, json.JSONDecodeError, UnicodeDecodeError):
            # URLError, timeouts and resets are OSErrors; an answer cut off mid-read is an HTTPException (IncompleteRead) or
            # incomplete JSON or UTF-8. The intake may have recorded the request by then, and answers the exact repeat the same way.
            delay = 2 ** attempt
        if attempt == 4 or time.monotonic() + delay >= deadline:
            break
        time.sleep(delay)
    raise Unavailable()


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("receipt", help="Path to a schema 1 JSON receipt")
    parser.add_argument("--sbom", action="append", default=[], type=parse_sbom, metavar="[ARTIFACT=]PATH",
                        help="An SBOM to attach to the receipt; repeat for each artifact")
    args = parser.parse_args()
    endpoint = os.environ.get("RESGRID_RELEASE_NOTES_URL", "")
    token = os.environ.get("RESGRID_RELEASE_PRODUCER_TOKEN", "")
    parsed = urllib.parse.urlsplit(endpoint)
    if parsed.scheme != "https" or not parsed.hostname or parsed.username or parsed.password or parsed.query or parsed.fragment:
        parser.error("RESGRID_RELEASE_NOTES_URL must be a trusted HTTPS build intake endpoint")
    if len(token) < 32:
        parser.error("Configure RESGRID_RELEASE_PRODUCER_TOKEN")
    with open(args.receipt, "rb") as source:
        body = source.read(MAX_RECEIPT + 1)
    if len(body) > MAX_RECEIPT:
        parser.error("Receipt exceeds 1 MiB")
    receipt = json.loads(body)
    if receipt.get("schema") != 1:
        parser.error("Receipt must use schema 1")

    opener = urllib.request.build_opener(NoRedirect())
    request = urllib.request.Request(endpoint, data=body, headers={
        "Content-Type": "application/json", "X-Resgrid-Release-Producer": token,
    }, method="POST")
    deadline = time.monotonic() + TOTAL_BUDGET
    try:
        build_id = send(opener, request, is_receipt_result, RECEIPT_BUDGET)["buildId"]
    except Rejected as error:
        parser.exit(1, f"Build intake rejected the receipt ({error}).\n")
    except Unavailable:
        parser.exit(1, "Build intake is unavailable. Replay the same receipt when service returns.\n")
    print("Build receipt", build_id)

    # Read only now, one at a time: a file that can't be sent costs its own attachment, not the receipt or the others.
    failed = 0
    for index, (subject, path) in enumerate(args.sbom):
        label = subject or "whole build"
        try:
            with open(path, "rb") as source:
                raw = source.read(MAX_SBOM + 1)
        except OSError as error:
            failed += 1
            print(f"The SBOM for {label} could not be read ({type(error).__name__}).")
            continue
        if len(raw) > MAX_SBOM:
            failed += 1
            print(f"The SBOM for {label} exceeds {MAX_SBOM // (1024 * 1024)} MiB.")
            continue
        try:
            share = (deadline - time.monotonic()) / (len(args.sbom) - index)
            result = send(opener, sbom_request(endpoint, token, build_id, subject, raw), is_sbom_result, share)
            print(f"SBOM for {label}: {result.get('format')} {result.get('specVersion')}, "
                  f"{result.get('components')} components, sha256 {result.get('sha256')}")
        except Rejected as error:
            failed += 1
            reason = " (a different SBOM is already attached for it)" if error.code == 409 else ""
            print(f"Build intake rejected the SBOM for {label} ({error}){reason}.")
        except Unavailable:
            failed += 1
            print(f"Build intake is unavailable for the SBOM for {label}. Replay the same files when service returns.")
    if failed:
        parser.exit(1, f"{failed} SBOM(s) were not attached; the receipt itself was recorded.\n")


if __name__ == "__main__":
    main()
