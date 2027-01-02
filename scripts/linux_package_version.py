"""Translate the release label and monotonic package revision to a DEB Version."""

import re


def debian_version(label, revision=None):
    if not label or not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+(?:-[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)*)?", label):
        raise ValueError(f"Invalid Linux release version: {label!r}")
    if revision is None:
        # Read/compare historical release packages; new builds require a revision.
        return label + "-1" if "-" in label else label
    if not re.fullmatch(r"[1-9][0-9]*", str(revision)):
        raise ValueError(f"Invalid Linux package revision: {revision!r}")
    base, _, suffix = label.partition("-")
    # Epoch 1 migrates every historical epoch-0 package, including mixed
    # prerelease series. For future releases increment the numeric revision;
    # the complete visible label is encoded after it (Debian revisions cannot contain '-').
    return f"1:{base}-{revision}" + ("+" + suffix.replace("-", "+") if suffix else "")
