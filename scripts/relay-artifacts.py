import hashlib
import json
import os
import re
from pathlib import Path

version = os.environ["VERSION"]
result = []
for path in sorted(Path("dist").glob("ResgridRelay-*")):
    match = re.search(r"-(win|linux|osx)-(x64|arm64)\.", path.name)
    if not match:
        continue
    system, architecture = match.groups()
    with path.open("rb") as source:
        digest = hashlib.file_digest(source, "sha256").hexdigest()
    result.append(dict(name=path.name, platform=dict(win="windows",linux="linux",osx="macos")[system],
                       architecture=architecture, version=version, digest="sha256:" + digest))
docker = Path("dist/docker-digest.txt")
if docker.exists():
    result.append(dict(name="relay", platform="docker", registry=os.environ["DOCKER_IMAGE"],
                       version=version, digest=docker.read_text().strip()))
Path("release-artifacts.json").write_text(json.dumps(result), encoding="utf-8")
