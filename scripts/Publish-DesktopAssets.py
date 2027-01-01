"""Copy only verified desktop build artifacts to an existing draft release."""
import hashlib
import json
import os
import pathlib
import re
import subprocess
import tempfile

ARTIFACTS = {
    "windows-package": ("Setup-x64.exe",),
    "windows-x86-package": ("Setup-x86.exe",),
    "linux-release-package": ("linux-amd64.deb", "linux-amd64.run", "linux-amd64-installer.zip"),
}
TAG = re.compile(r"v[0-9]+\.[0-9]+\.[0-9]+(?:-[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)*)?\Z")
SHA = re.compile(r"[0-9a-f]{40}\Z")


def require(condition, message):
    if not condition:
        raise ValueError(message)


def gh(*args):
    return subprocess.check_output(["gh", *args], text=True)


def api(path):
    return json.loads(gh("api", path))


def sha256(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def validate_artifacts(root, tag, commit):
    """Reject wrong commits, missing files, extra files and mismatched checksums."""
    files = {}
    for artifact, suffixes in ARTIFACTS.items():
        directory = root / artifact
        names = [f"Di-Tunnel-{tag[1:]}-{suffix}" for suffix in suffixes]
        expected = {"source-commit.txt", *names, *(name + ".sha256" for name in names)}
        require(directory.is_dir(), f"Missing artifact {artifact}")
        entries = list(directory.iterdir())
        require({p.name for p in entries} == expected and all(p.is_file() and not p.is_symlink() for p in entries),
                f"Unexpected artifact contents: {artifact}")
        require((directory / "source-commit.txt").read_text(encoding="utf-8-sig").strip() == commit,
                f"Source commit mismatch: {artifact}")
        for name in names:
            package = directory / name
            checksum = directory / (name + ".sha256")
            digest = sha256(package)
            row = checksum.read_text(encoding="utf-8-sig").strip()
            require(row == f"{digest}  {name}", f"Checksum mismatch: {name}")
            for path in (package, checksum):
                files[path.name] = (path, path.stat().st_size, sha256(path))
    require(len(files) == 10, "Expected exactly ten desktop release files")
    return files


def verify_existing(release, tag, release_id, files):
    require(release["id"] == int(release_id) and release["tag_name"] == tag and release["draft"],
            "Release must be the selected existing draft")
    require(release["prerelease"] == ("-" in tag), "Release prerelease flag differs from tag")
    found = set()
    for asset in release["assets"]:
        name = asset["name"]
        if name not in files:
            continue  # Do not touch the externally signed Android files.
        require(name not in found, f"Duplicate asset: {name}")
        _, size, digest = files[name]
        require(asset["state"] == "uploaded" and asset["size"] == size and asset["digest"] == "sha256:" + digest,
                f"Existing asset does not match the verified file: {name}")
        found.add(name)
    return found


def main():
    repo = os.environ["GITHUB_REPOSITORY"]
    tag = os.environ["RELEASE_TAG"]
    run_id = os.environ["BUILD_RUN_ID"]
    release_id = os.environ["DRAFT_RELEASE_ID"]
    require(os.environ["GITHUB_REF"] == "refs/heads/main", "Run only from main")
    require(TAG.fullmatch(tag) and run_id.isascii() and run_id.isdecimal() and release_id.isascii() and release_id.isdecimal(),
            "Invalid version tag or numeric ID")
    require(int(run_id) > 0 and int(release_id) > 0, "IDs must be positive")
    base = f"repos/{repo}"
    commit = api(f"{base}/commits/{tag}")["sha"]
    require(SHA.fullmatch(commit), "Tag must resolve to a commit")
    run = api(f"{base}/actions/runs/{run_id}")
    workflow_id = api(f"{base}/actions/workflows/platform-packages.yml")["id"]
    require(run["head_repository"]["full_name"].casefold() == repo.casefold()
            and run["workflow_id"] == workflow_id and run["head_sha"] == commit
            and run["status"] == "completed" and run["conclusion"] == "success"
            and ((run["event"] == "push" and run["head_branch"] == tag)
                 or (run["event"] == "workflow_dispatch" and run["head_branch"] == "main")),
            "Run must be a successful Platform packages build for the exact tag commit")
    release_path = f"{base}/releases/{release_id}"
    verify_existing(api(release_path), tag, release_id, {})
    artifacts = api(f"{base}/actions/runs/{run_id}/artifacts?per_page=100")["artifacts"]
    for artifact in ARTIFACTS:
        matches = [a for a in artifacts if a["name"] == artifact]
        require(len(matches) == 1 and not matches[0]["expired"], f"Missing, duplicate or expired artifact: {artifact}")
    with tempfile.TemporaryDirectory(prefix="ditunnel-release-") as temp:
        root = pathlib.Path(temp)
        for artifact in ARTIFACTS:
            # Never execute anything from a build artifact.
            subprocess.run(["gh", "run", "download", run_id, "--repo", repo, "--name", artifact,
                            "--dir", str(root / artifact)], check=True)
        files = validate_artifacts(root, tag, commit)
        present = verify_existing(api(release_path), tag, release_id, files)
        missing = [str(files[name][0]) for name in sorted(files.keys() - present)]
        if missing:
            subprocess.run(["gh", "release", "upload", tag, "--repo", repo, *missing], check=True)
        require(verify_existing(api(release_path), tag, release_id, files) == set(files), "Incomplete upload")
        print(f"Verified all ten desktop files for {tag}; release remains a draft")


if __name__ == "__main__":
    main()
