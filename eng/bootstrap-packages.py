#!/usr/bin/env python3
"""Materialize the pinned local NuGet sources before restore or Docker build."""

import argparse
import base64
import hashlib
import json
import os
from pathlib import Path
import re
import sys
import tempfile
from urllib.request import Request, urlopen
import xml.etree.ElementTree as ET


ENG = Path(__file__).resolve().parent
REGISTRY = "https://nuget.pkg.github.com/chanakya-net"
FEEDS = (
    ("identity-feed", "Sankrav.Identity", ("Sankrav.Identity.AspNetCore", "Sankrav.Identity.Client", "Sankrav.Identity.Contracts")),
)


def read_pins(ids, manifest):
    props = ET.parse(ENG.parent / "src/backend/Directory.Packages.props")
    pins = {}
    for package in props.iter("PackageVersion"):
        name = package.get("Include")
        if name not in ids:
            continue
        match = re.fullmatch(r"\[([0-9]+\.[0-9]+\.[0-9]+)\]", package.get("Version", ""))
        if not match or name in pins:
            sys.exit(f"Expected one exact stable pin for {name}")
        pins[name] = match[1]
    if set(pins) != set(ids) or len(set(pins.values())) != 1:
        sys.exit(f"Missing or inconsistent package family pins for {manifest}")
    version = next(iter(pins.values()))
    files = {f"{name}.{version}.nupkg": name for name in ids}
    hashes = {}
    for line in manifest.read_text().splitlines():
        digest, _, filename = line.partition("  ")
        if filename not in files or filename in hashes or not re.fullmatch("[0-9a-f]{64}", digest):
            sys.exit(f"Invalid package entry in {manifest}")
        hashes[filename] = digest
    if hashes.keys() != files.keys():
        sys.exit(f"Incomplete package manifest {manifest}")
    return version, files, hashes


def read_url(url, auth=None):
    request = Request(url)
    if auth:
        # Do not forward the Actions token to redirect destinations.
        request.add_unredirected_header("Authorization", auth)
    with urlopen(request, timeout=60) as response:
        return response.read()


def download_source(producer, version):
    token = os.getenv("GITHUB_TOKEN") if os.getenv("GITHUB_ACTIONS") == "true" else None
    if not token:
        base = f"https://github.com/chanakya-net/{producer}/releases/download/packages-v{version}"
        return lambda name, filename: read_url(f"{base}/{filename}")

    actor = os.environ["GITHUB_ACTOR"]
    auth = "Basic " + base64.b64encode(f"{actor}:{token}".encode()).decode()
    index = json.loads(read_url(f"{REGISTRY}/index.json", auth))
    base = f"{REGISTRY}/download"
    if not any(
        resource.get("@type") == "PackageBaseAddress/3.0.0" and resource.get("@id", "").rstrip("/") == base
        for resource in index["resources"]
    ):
        sys.exit("Unexpected GitHub Packages feed")
    return lambda name, filename: read_url(f"{base}/{name.lower()}/{version}/{filename.lower()}", auth)


def verify(data, digest, filename):
    if hashlib.sha256(data).hexdigest() != digest:
        sys.exit(f"SHA256 mismatch for {filename}. Check the pinned release and remove any corrupt cache file.")


def bootstrap(folder, producer, ids, verify_only):
    feed = ENG / folder
    manifest = feed / "SHA256SUMS"
    if feed.is_symlink() or manifest.is_symlink():
        sys.exit(f"Refusing symlink in {feed}")
    version, files, hashes = read_pins(ids, manifest)
    missing = set(files)
    stale = []
    for path in feed.iterdir():
        if path == manifest:
            continue
        if path.is_symlink() or not path.is_file():
            sys.exit(f"Unexpected feed entry {path}")
        if path.name in files:
            verify(path.read_bytes(), hashes[path.name], path.name)
            missing.remove(path.name)
        elif any(re.fullmatch(re.escape(name) + r"\.[0-9]+\.[0-9]+\.[0-9]+\.nupkg", path.name) for name in ids):
            stale.append(path)
        else:
            sys.exit(f"Unexpected package {path}")
    if verify_only and (missing or stale):
        sys.exit(f"Run eng/bootstrap-packages.py to update {feed}")
    if missing:
        fetch = download_source(producer, version)
        with tempfile.TemporaryDirectory(dir=ENG) as stage:
            for filename in sorted(missing):
                data = fetch(files[filename], filename)
                verify(data, hashes[filename], filename)
                (Path(stage) / filename).write_bytes(data)
            for filename in missing:
                (Path(stage) / filename).replace(feed / filename)
    for path in stale:
        path.unlink(missing_ok=True)
    print(f"Verified {producer} {version} in {folder}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--verify-only", action="store_true", help="Refuse missing or stale files without network access")
    args = parser.parse_args()
    try:
        for entry in FEEDS:
            bootstrap(*entry, args.verify_only)
    except (OSError, KeyError, ValueError, ET.ParseError):
        sys.exit("Package bootstrap failed. Check feed access, network connectivity, exact pins and SHA256SUMS.")
