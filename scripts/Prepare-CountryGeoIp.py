#!/usr/bin/env python3
"""Prepare the pinned full country database without installing system packages."""
import hashlib
import json
from pathlib import Path
import re
import shutil
import tempfile
import urllib.request


def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def prepare(root):
    spec = json.loads((root / "eng/country-geoip-version.json").read_text(encoding="utf-8-sig"))
    if not re.fullmatch(r"\d{12}", spec["version"]) or not re.fullmatch(r"[a-f0-9]{64}", spec["sha256"]):
        raise RuntimeError("Invalid country GeoIP manifest")
    destination = root / ".tools/country-geoip" / spec["version"] / "geoip.dat"
    if destination.is_file() and digest(destination) == spec["sha256"]:
        return destination
    destination.parent.mkdir(parents=True, exist_ok=True)
    temporary = None
    try:
        with tempfile.NamedTemporaryFile(dir=destination.parent, suffix=".download", delete=False) as output:
            temporary = Path(output.name)
            with urllib.request.urlopen(spec["url"], timeout=60) as response:
                shutil.copyfileobj(response, output)
        if digest(temporary) != spec["sha256"]:
            raise RuntimeError("Country GeoIP SHA-256 mismatch")
        temporary.replace(destination)
        return destination
    finally:
        if temporary is not None:
            temporary.unlink(missing_ok=True)


if __name__ == "__main__":
    print(prepare(Path(__file__).resolve().parent.parent))
