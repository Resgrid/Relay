#!/usr/bin/env python3
"""Write the artifact list of a Relay build receipt (schema 1 "artifacts") from the release's files.

Each archive becomes one entry: its file name, the BackOffice platform (windows, linux or macos), the architecture,
the version and the SHA-256 digest of the file. The Docker image becomes the entry named "relay" with platform
"docker", the image as its registry and the pushed manifest digest: BackOffice confirms a Docker shipment and nominates
an appliance build from that entry, so its name and platform must stay as they are. Variant is left out: Relay has
one release line.

  python3 relay-artifacts.py --dist dist --version 2.1.40 \\
      --docker-image resgridllc/resgridrelay --docker-digest sha256:... --output release-artifacts.json
"""
import argparse
import hashlib
import json
import os
import re
import sys
from pathlib import Path

PLATFORMS = {"win": "windows", "linux": "linux", "osx": "macos"}
DIGEST = re.compile(r"^sha256:[0-9a-f]{64}$")
NOT_ARCHIVES = {"SHA256SUMS", "docker-image.txt"}


def file_digest(path):
    digest = hashlib.sha256()
    with path.open("rb") as source:
        for chunk in iter(lambda: source.read(1 << 20), b""):
            digest.update(chunk)
    return "sha256:" + digest.hexdigest()


def warn(message):
    print(f"::warning title=Release receipt::{message}" if os.environ.get("GITHUB_ACTIONS") else f"warning: {message}",
          file=sys.stderr)


def archive_entries(dist, version):
    """One entry per ResgridRelay-<App>-<version>-<os>-<arch> archive. A file that does not match is left out."""
    name = re.compile(rf"^ResgridRelay-(?:Desktop|Console)-{re.escape(version)}-(win|linux|osx)-(x64|arm64)\.(?:zip|tar\.gz)$")
    entries = []
    for path in sorted(dist.iterdir()) if dist.is_dir() else []:
        if not path.is_file() or path.name in NOT_ARCHIVES:
            continue
        match = name.match(path.name)
        if not match:
            warn(f"{path.name} is not a Relay {version} archive; it is not in the receipt.")
            continue
        entries.append(dict(name=path.name, platform=PLATFORMS[match.group(1)], architecture=match.group(2),
                            version=version, digest=file_digest(path)))
    return entries


def docker_entry(image, digest, version):
    entry = dict(name="relay", platform="docker", version=version, registry=image)
    digest = (digest or "").strip().lower()
    if DIGEST.match(digest):
        entry["digest"] = digest
    else:
        warn("The Docker image digest is missing or malformed; the receipt records the image without it, so it "
             "cannot be nominated as an appliance build.")
    return entry


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--dist", type=Path, required=True, help="Folder holding the release archives")
    parser.add_argument("--version", required=True)
    parser.add_argument("--docker-image", default="", help="Image pushed by this run, e.g. resgridllc/resgridrelay")
    parser.add_argument("--docker-digest", default="", help="Manifest digest the push returned")
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()

    artifacts = archive_entries(args.dist, args.version)
    if args.docker_image:
        artifacts.append(docker_entry(args.docker_image, args.docker_digest, args.version))
    args.output.write_text(json.dumps(artifacts), encoding="utf-8")
    print(f"Release receipt artifacts: {len(artifacts)}")


if __name__ == "__main__":
    main()
