"""Reassemble an unchanged signed APK from small temporary draft assets."""
import hashlib
import json
import os
import pathlib
import re
import subprocess
import tempfile


def require(condition, message):
    if not condition:
        raise ValueError(message)


def api(path):
    return json.loads(subprocess.check_output(["gh", "api", path], text=True))


def sha(path):
    with path.open("rb") as f:
        return hashlib.file_digest(f, "sha256").hexdigest()


def check_asset(asset, size, digest):
    require(asset["state"] == "uploaded" and asset["size"] == size
            and asset["digest"] == "sha256:" + digest, f"Asset mismatch: {asset['name']}")


def validate_manifest(manifest, filename, expected, prefix):
    require(manifest["filename"] == filename and manifest["sha256"] == expected, "APK identity mismatch")
    parts = manifest["parts"]
    require(isinstance(parts, list) and 1 <= len(parts) <= 512, "Invalid part count")
    for i, part in enumerate(parts):
        require(part["name"] == f"{prefix}-{i:03d}.part" and re.fullmatch(r"[0-9a-f]{64}", part["sha256"])
                and type(part["size"]) is int and 0 < part["size"] <= 4 * 1024 * 1024, "Invalid part metadata")
    require(type(manifest["size"]) is int and 0 < manifest["size"] <= 512 * 1024 * 1024
            and sum(p["size"] for p in parts) == manifest["size"], "Invalid APK size")
    return parts


def main():
    repo = os.environ["GITHUB_REPOSITORY"]
    tag = os.environ["RELEASE_TAG"]
    release_id = os.environ["DRAFT_RELEASE_ID"]
    arch = os.environ["APK_ARCH"]
    expected = os.environ["APK_SHA256"].lower()
    require(os.environ["GITHUB_REF"] == "refs/heads/main", "Run only from main")
    require(re.fullmatch(r"v[0-9]+\.[0-9]+\.[0-9]+(?:-[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)*)?", tag)
            and re.fullmatch(r"[0-9]+", release_id) and arch in ("arm32", "arm64")
            and re.fullmatch(r"[0-9a-f]{64}", expected), "Invalid input")
    base = f"repos/{repo}"
    filename = f"Di-Tunnel-{tag[1:]}-{arch}.apk"
    prefix = f"ditunnel-transfer-{tag[1:]}-{arch}"
    manifest_name = prefix + ".json"

    def get_assets():
        release = api(f"{base}/releases/{release_id}")
        require(release["id"] == int(release_id) and release["tag_name"] == tag and release["draft"]
                and release["prerelease"] == ("-" in tag), "Expected existing draft release")
        assets = {a["name"]: a for a in release["assets"]}
        require(len(assets) == len(release["assets"]), "Duplicate release asset names")
        return assets

    def download(asset, path):
        require(asset["state"] == "uploaded" and asset["size"] > 0, "Asset is not complete")
        with path.open("wb") as stream:
            subprocess.run(["gh", "api", "-H", "Accept: application/octet-stream",
                            f"{base}/releases/assets/{asset['id']}"], stdout=stream, check=True)
        check_asset(asset, path.stat().st_size, sha(path))

    with tempfile.TemporaryDirectory(prefix="ditunnel-android-") as temp:
        root = pathlib.Path(temp)
        assets = get_assets()
        checksum = root / (filename + ".sha256")
        require(assets[checksum.name]["size"] <= 1024, "Unexpected checksum size")
        download(assets[checksum.name], checksum)
        require(checksum.read_text(encoding="utf-8-sig").strip() == f"{expected}  {filename}", "Signed APK checksum mismatch")
        if manifest_name not in assets:
            final = assets.get(filename)
            require(final is not None and not any(n.startswith(prefix) for n in assets), "Missing manifest")
            check_asset(final, final["size"], expected)
            print("APK already verified; no temporary parts remain")
            return
        manifest_file = root / manifest_name
        require(assets[manifest_name]["size"] <= 100000, "Manifest too large")
        download(assets[manifest_name], manifest_file)
        manifest_digest = sha(manifest_file)
        manifest = json.loads(manifest_file.read_text(encoding="utf-8-sig"))
        parts = validate_manifest(manifest, filename, expected, prefix)
        names = {p["name"] for p in parts} | {manifest_name}
        require(all(n in names for n in assets if n.startswith(prefix)), "Unexpected transfer asset")
        if filename not in assets:
            output = root / filename
            with output.open("wb") as stream:
                for part in parts:
                    asset = assets[part["name"]]
                    check_asset(asset, part["size"], part["sha256"])
                    path = root / part["name"]
                    download(asset, path)
                    stream.write(path.read_bytes())
            require(output.stat().st_size == manifest["size"] and sha(output) == expected, "APK reconstruction failed")
            require(filename not in get_assets(), "APK appeared concurrently; retry after verifying")
            subprocess.run(["gh", "release", "upload", tag, "--repo", repo, str(output)], check=True)
        assets = get_assets()
        check_asset(assets[filename], manifest["size"], expected)
        # Only delete temporary assets whose names, sizes and hashes have been checked.
        # Keep the manifest until all parts are gone, so interrupted cleanup can resume.
        for part in parts:
            if part["name"] in assets:
                check_asset(assets[part["name"]], part["size"], part["sha256"])
                subprocess.run(["gh", "api", "-X", "DELETE", f"{base}/releases/assets/{assets[part['name']]['id']}"], check=True)
        assets = get_assets()
        check_asset(assets[filename], manifest["size"], expected)
        check_asset(assets[manifest_name], manifest_file.stat().st_size, manifest_digest)
        require(not any(n.startswith(prefix) and n != manifest_name for n in assets), "Temporary parts remain")
        subprocess.run(["gh", "api", "-X", "DELETE", f"{base}/releases/assets/{assets[manifest_name]['id']}"], check=True)
        assets = get_assets()
        check_asset(assets[filename], manifest["size"], expected)
        require(not any(n.startswith(prefix) for n in assets), "Temporary assets remain")
        print(f"Reconstructed unchanged signed {filename}; SHA-256 verified; draft retained")


if __name__ == "__main__":
    main()
