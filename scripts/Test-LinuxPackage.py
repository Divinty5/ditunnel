#!/usr/bin/env python3
"""Read-only validation of the Linux release artifact and its checksum."""
import argparse
import hashlib
from pathlib import Path, PurePosixPath
import subprocess
import tarfile
import tempfile
import xml.etree.ElementTree as ET
from linux_package_version import debian_version


def runtime_path(name):
    parts = PurePosixPath(name).parts
    if (len(parts) > 4 and parts[:3] == ("usr", "lib", "ditunnel") and
            parts[3] in ("ui", "host") and ".." not in parts):
        return parts[3], parts[4:]
    return None


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("package", type=Path)
    parser.add_argument("--expected-version", help="expected local test version override")
    parser.add_argument("--package-revision", help="expected monotonic Linux package revision")
    args = parser.parse_args()
    props = ET.parse(Path(__file__).resolve().parent.parent / "Directory.Build.props")
    version = args.expected_version or props.findtext(".//LinuxVersion")
    revision = args.package_revision or (props.findtext(".//LinuxPackageRevision") if version == props.findtext(".//LinuxVersion") else None)
    package_version = debian_version(version, revision)
    name = f"Di-Tunnel-{version}-linux-amd64.deb"
    if args.package.name != name:
        raise RuntimeError("Unexpected release filename")
    with args.package.open("rb") as file:
        digest = hashlib.file_digest(file, "sha256").hexdigest()
    if Path(str(args.package) + ".sha256").read_text().strip() != digest + "  " + name:
        raise RuntimeError("Package checksum mismatch")
    for field, value in (("Package", "ditunnel"), ("Version", package_version), ("Architecture", "amd64")):
        if subprocess.check_output(["dpkg-deb", "--field", args.package, field], text=True).strip() != value:
            raise RuntimeError("Unexpected package " + field)
    binaries = {"./usr/lib/ditunnel/ui/Di-Tunnel.Linux", "./usr/lib/ditunnel/host/DiTunnel.NetworkHost.Linux", "./usr/lib/ditunnel/runtime/xray", "./usr/lib/ditunnel/runtime/ditunnel-awg"}
    found = set()
    bus_policy_found = False
    runtime_files = {}
    # Stream the payload without extracting paths into the caller's filesystem.
    with subprocess.Popen(["dpkg-deb", "--fsys-tarfile", args.package], stdout=subprocess.PIPE) as process:
        with tarfile.open(fileobj=process.stdout, mode="r|") as archive:
            for member in archive:
                if member.uid != 0 or member.gid != 0 or member.mode & 0o022:
                    raise RuntimeError("Unexpected payload ownership or write permissions")
                if member.isdir() and member.mode & 0o555 != 0o555:
                    raise RuntimeError("Payload directories must remain traversable")
                path = runtime_path(member.name)
                if member.islnk():
                    target = runtime_path(member.linkname)
                    if (path is None or target is None or path[0] == target[0] or
                            path[1] != target[1] or runtime_files.get(target) != member.mode):
                        raise RuntimeError("Unexpected payload hard link: " + member.name)
                elif member.isfile() and path is not None:
                    runtime_files[path] = member.mode
                if member.name in binaries:
                    if not member.isfile() or member.mode & 0o111 != 0o111 or archive.extractfile(member).read(4) != b"\x7fELF":
                        raise RuntimeError("Missing executable Linux ELF: " + member.name)
                    found.add(member.name)
                if member.name == "./usr/share/dbus-1/system.d/org.divinty5.DiTunnel.Network1.conf":
                    policy = ET.fromstring(archive.extractfile(member).read())
                    allowed = {entry.get("send_member") for group in policy.findall("policy") if group.get("context") == "default"
                               for entry in group.findall("allow") if entry.get("send_interface") == "org.divinty5.DiTunnel.Network1"
                               and entry.get("send_destination") == "org.divinty5.DiTunnel.Network1"}
                    expected = {"GetCapabilities", "Probe", "ProbeActive", "CancelProbe", "Connect", "Switch", "Disconnect", "GetStatus", "GetStatusDetails", "RestoreNetwork"}
                    if allowed != expected:
                        raise RuntimeError("D-Bus method whitelist does not match the shipped network client")
                    bus_policy_found = True
        if process.wait() != 0:
            raise RuntimeError("Cannot read payload")
    if found != binaries or not bus_policy_found:
        raise RuntimeError("Incomplete executable payload")
    with tempfile.TemporaryDirectory(prefix="ditunnel-control-") as directory:
        subprocess.run(["dpkg-deb", "--control", args.package, directory], check=True)
        for name in ("preinst", "postinst", "prerm", "postrm"):
            subprocess.run(["/bin/sh", "-n", Path(directory) / name], check=True)
    print("PASS_LINUX_PACKAGE_VERSION_CHECKSUM_ELF_OWNERSHIP_MAINTAINER_SCRIPTS", flush=True)


if __name__ == "__main__":
    main()
