"""Translate the release label to the Version field used in a DEB."""

import re


def debian_version(label):
    if not label or not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+(?:-[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)*)?", label):
        raise ValueError(f"Invalid Linux release version: {label!r}")
    # dpkg separates the upstream version and Debian revision at the last hyphen.
    # Set the revision explicitly so the whole prerelease suffix sorts with its upstream version.
    return label + "-1" if "-" in label else label
