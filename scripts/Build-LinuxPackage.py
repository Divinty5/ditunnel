#!/usr/bin/env python3
"""Build a self-contained Ubuntu 24.04 amd64 .deb without installing anything."""
import argparse
import filecmp
import hashlib
import json
import os
from pathlib import Path
import platform
import shutil
import subprocess
import sys
import tempfile
import struct
import zipfile
import xml.etree.ElementTree as ET
from linux_package_version import debian_version


def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def run(*args, **kwargs):
    subprocess.run(list(map(str, args)), check=True, **kwargs)


def build_installer(root, artifact, version, checksum, package_version):
    installer = artifact.with_name(f"Di-Tunnel-{version}-linux-amd64.run")
    manifest = json.loads((root / "eng/linux-runtime.json").read_text())
    cache = Path(os.environ.get("DITUNNEL_LINUX_CACHE", str(root / ".tools/linux-runtime")))
    pinned_go = cache / manifest["go"]["version"] / "go/bin/go"
    go = str(pinned_go) if pinned_go.is_file() else shutil.which("go")
    if not go or not Path(go).is_file():
        raise RuntimeError("Go is required to build the native GUI installer; prepare the pinned Linux toolchain.")
    stub = root / ".tools/linux-installer/launcher"
    stub.parent.mkdir(parents=True, exist_ok=True)
    env = dict(os.environ, GOTOOLCHAIN="local", CGO_ENABLED="0", GOOS="linux", GOARCH="amd64")
    run(go, "build", "-trimpath", "-buildvcs=false", "-ldflags=-s -w", "-o", stub,
        cwd=root / "runtime/linux-installer", env=env)
    metadata = json.dumps(dict(version=version, packageVersion=package_version, package=artifact.name, sha256=checksum,
        size=artifact.stat().st_size), separators=(",", ":")).encode("utf-8")
    with installer.open("wb") as output, artifact.open("rb") as payload:
        output.write(stub.read_bytes())
        shutil.copyfileobj(payload, output)
        output.write(metadata)
        output.write(struct.pack("<I", len(metadata)))
        output.write(b"DTINST01")
    installer.chmod(0o755)
    run(installer, "--verify")
    installer.with_suffix(".run.sha256").write_text(digest(installer) + "  " + installer.name + "\n")
    archive = artifact.with_name(f"Di-Tunnel-{version}-linux-amd64-installer.zip")
    with zipfile.ZipFile(archive, "w", compression=zipfile.ZIP_DEFLATED) as zipped:
        entry = zipfile.ZipInfo(installer.name)
        entry.create_system = 3
        entry.external_attr = (0o100755 << 16)
        entry.compress_type = zipfile.ZIP_DEFLATED
        zipped.writestr(entry, installer.read_bytes())
        zipped.writestr("README.txt", "Распакуйте архив в папку и запустите установщик двойным щелчком.\n"
            "Перед обновлением завершите запущенный Di-Tunnel через «Выйти».\nАрхив содержит права запуска Linux; отдельный файл из браузера может потребовать разрешения на запуск.\n"
            "Extract the archive into a folder, then double-click the installer.\n")
    archive.with_suffix(".zip.sha256").write_text(digest(archive) + "  " + archive.name + "\n")
    return installer


def verify_runtime(directory):
    for name in ("xray", "ditunnel-awg", "geoip.dat", "geosite.dat"):
        if digest(directory / name) != (directory / (name + ".sha256")).read_text().strip():
            raise RuntimeError("Linux runtime checksum mismatch: " + name)
    metadata = json.loads((directory / "XRAY-SOURCE.json").read_text())
    if metadata.get("linuxProcessLookup") != 4 or metadata.get("binarySha256") != digest(directory / "xray"):
        raise RuntimeError("Linux process lookup metadata mismatch")
    for name in ("LICENSE-XRAY", "LICENSE-DITUNNEL", "THIRD-PARTY-NOTICES.txt", "xray-process-source/process_lookup.py"):
        if not (directory / name).is_file():
            raise RuntimeError("Missing runtime source/license: " + name)


def share_identical_runtime_files(ui, host):
    """Store identical UI and service files once, preserving both publish paths."""
    shared_bytes = 0
    shared_files = 0
    for host_file in sorted(host.rglob("*")):
        ui_file = ui / host_file.relative_to(host)
        if (host_file.is_symlink() or ui_file.is_symlink() or
                not host_file.is_file() or not ui_file.is_file()):
            continue
        host_stat = host_file.stat()
        if host_stat.st_mode != ui_file.stat().st_mode or not filecmp.cmp(host_file, ui_file, shallow=False):
            continue
        host_file.unlink()
        host_file.hardlink_to(ui_file)
        shared_bytes += host_stat.st_size
        shared_files += 1
    print(f"Shared {shared_files} identical UI/host files ({shared_bytes} bytes).", flush=True)
    return shared_bytes


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--test", action="store_true", help="run managed tests and runtime tests")
    parser.add_argument("--runtime-directory", type=Path, help="reuse a previously prepared and verified Linux runtime")
    parser.add_argument("--output", type=Path, help="artifact output directory")
    parser.add_argument("--version", help="local version override, e.g. 0.7.6 or 0.7.6-wi-fi.2")
    parser.add_argument("--package-revision", help="positive, monotonically increasing Linux package revision")
    args = parser.parse_args()
    if sys.platform != "linux" or platform.machine() != "x86_64":
        parser.error("Linux amd64 is required")
    root = Path(__file__).resolve().parent.parent
    props = ET.parse(root / "Directory.Build.props")
    version = args.version or props.findtext(".//LinuxVersion")
    if args.version and args.version != props.findtext(".//LinuxVersion") and not args.package_revision:
        parser.error("--version override requires --package-revision")
    revision = args.package_revision or props.findtext(".//LinuxPackageRevision")
    if not revision:
        parser.error("LinuxPackageRevision is required for new packages (increment for every release)")
    package_version = debian_version(version, revision)
    output = (args.output or root / "artifacts/linux/release").resolve()
    output.mkdir(parents=True, exist_ok=True)
    dotnet = str(Path(os.environ["DOTNET_ROOT"]) / "dotnet") if os.environ.get("DOTNET_ROOT") else "dotnet"
    runtime = (args.runtime_directory or root / ".tools/linux-runtime/linux-x64").resolve()
    if args.runtime_directory is None:
        run(sys.executable, root / "scripts/Prepare-LinuxRuntime.py", *(["--test"] if args.test else []))
    verify_runtime(runtime)
    run(sys.executable, root / "scripts/Prepare-CountryGeoIp.py")
    build = output / "build"
    property_arg = "-p:DITUNNEL_BUILD_ROOT=" + str(build)
    version_arg = "-p:LinuxVersion=" + version
    if args.test:
        run(sys.executable, "-m", "unittest", "discover", "-s", root / "scripts/tests")
        os.environ["DITUNNEL_TEST_XRAY"] = str(runtime / "xray")
        for project in ("DiTunnel.Core.Tests", "DiTunnel.Infrastructure.Xray.Tests", "DiTunnel.App.Tests", "DiTunnel.Platform.Linux.Tests"):
            run(dotnet, "test", root / "tests" / project / (project + ".csproj"), "-c", "Release", property_arg, version_arg, "--disable-build-servers", "-m:1", "-v:minimal")
    # Stage only inside a newly created private build directory. A failed build
    # cannot delete a caller-supplied output or an installed application.
    # The checkout/output can be on a Windows mount in WSL, where chmod does not
    # preserve Unix modes. Stage on the Linux temporary filesystem so package
    # ownership and executable permissions are reproducible there as well.
    with tempfile.TemporaryDirectory(prefix="ditunnel-package-") as temporary:
        stage = Path(temporary)
        for project, name in (("DiTunnel.Linux", "ui"), ("DiTunnel.NetworkHost.Linux", "host")):
            destination = stage / "usr/lib/ditunnel" / name
            run(dotnet, "publish", root / "src" / project / (project + ".csproj"), "-c", "Release", "-r", "linux-x64",
                "--self-contained", "true", "-p:PublishTrimmed=false", "-p:PublishSingleFile=false", property_arg, version_arg,
                "--disable-build-servers", "-m:1", "-o", destination, "-v:minimal")
            for pdb in destination.glob("*.pdb"):
                pdb.unlink()
        shutil.copytree(runtime, stage / "usr/lib/ditunnel/runtime")
        country = json.loads((root / "eng/country-geoip-version.json").read_text())
        country_source = root / ".tools/country-geoip" / country["version"] / "geoip.dat"
        if digest(country_source) != country["sha256"]: raise RuntimeError("Country GeoIP checksum mismatch")
        shutil.copyfile(country_source, stage / "usr/lib/ditunnel/runtime/country-geoip.dat")
        license_dir = stage / "usr/share/doc/ditunnel"
        license_dir.mkdir(parents=True, exist_ok=True)
        for source in (root / "third-party/country-geoip-notices.txt", root / "third-party/licenses/country-geoip-GPL-3.0.txt"):
            shutil.copyfile(source, license_dir / source.name)

        files = {
            "di-tunnel": "usr/bin/di-tunnel",
            "di-tunnel.desktop": "usr/share/applications/di-tunnel.desktop",
            "ditunnel-network.service": "usr/lib/systemd/system/ditunnel-network.service",
            "org.divinty5.DiTunnel.Network1.conf": "usr/share/dbus-1/system.d/org.divinty5.DiTunnel.Network1.conf",
            "org.divinty5.ditunnel.policy": "usr/share/polkit-1/actions/org.divinty5.ditunnel.policy",
        }
        for name, relative in files.items():
            target = stage / relative
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(root / "packaging/linux" / name, target)
        icon = stage / "usr/share/pixmaps/di-tunnel.png"
        icon.parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(root / "icon.png", icon)
        doc = stage / "usr/share/doc/ditunnel"
        doc.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(root / "LICENSE", doc / "copyright")
        shutil.copyfile(root / "docs/linux-installation.md", doc / "README.md")
        for name in ("linux-vm-testing.md", "linux-protection-stage.md"):
            shutil.copyfile(root / "docs" / name, doc / name)
        # Preserve upstream package license files and notices, including the
        # self-contained .NET runtime's legal notices.
        notices = doc / "third-party"
        manifests = []
        for project in ("DiTunnel.Linux", "DiTunnel.NetworkHost.Linux"):
            assets = json.loads((build / project / "obj/project.assets.json").read_text())
            for key, library in assets["libraries"].items():
                if library.get("type") != "package":
                    continue
                manifests.append(key)
                for folder in assets["packageFolders"]:
                    package = Path(folder) / library["path"]
                    if not package.is_dir():
                        continue
                    for source in package.iterdir():
                        if source.is_file() and ("license" in source.name.lower() or "notice" in source.name.lower() or source.suffix == ".nuspec"):
                            target = notices / library["path"] / source.name
                            target.parent.mkdir(parents=True, exist_ok=True)
                            shutil.copyfile(source, target)
        (doc / "NUGET-DEPENDENCIES.txt").write_text("\n".join(sorted(set(manifests))) + "\n")
        control = stage / "DEBIAN"
        control.mkdir()
        size = sum(path.stat().st_size for path in stage.rglob("*") if path.is_file())
        app = stage / "usr/lib/ditunnel"
        size = (size - share_identical_runtime_files(app / "ui", app / "host")) // 1024
        dependencies = "libc6 (>= 2.38), libgcc-s1, libstdc++6, libicu74, libssl3t64, zlib1g, libfontconfig1, libfreetype6, libx11-6, libxcb1, libxext6, libxrender1, libxrandr2, libxi6, libxcursor1, libxfixes3, libgl1, libice6, libsm6, libdbus-1-3, libsecret-tools, gnome-keyring, polkitd, pkexec, dbus, systemd, systemd-resolved, iproute2, nftables, apt"
        (control / "control").write_text(f"Package: ditunnel\nVersion: {package_version}\nArchitecture: amd64\nSection: net\nPriority: optional\nMaintainer: Di Vinty Interactive <divinty5@users.noreply.github.com>\nInstalled-Size: {size}\nDepends: {dependencies}\nHomepage: https://github.com/Divinty5/ditunnel\nDescription: Di-Tunnel VPN client for Ubuntu 24.04\n Avalonia interface, encrypted profiles, Linux TUN, split tunneling and kill switch.\n Includes self-contained .NET and pinned Xray/AmneziaWG runtimes.\n")
        for name in ("preinst", "postinst", "prerm", "postrm"):
            shutil.copyfile(root / "packaging/linux" / name, control / name)
        for path in stage.rglob("*"):
            if path.is_dir():
                path.chmod(0o755)
            elif path.is_file():
                executable = path.name in ("Di-Tunnel.Linux", "DiTunnel.NetworkHost.Linux", "di-tunnel", "xray", "ditunnel-awg", "preinst", "postinst", "prerm", "postrm")
                path.chmod(0o755 if executable else 0o644)
        run("desktop-file-validate", stage / "usr/share/applications/di-tunnel.desktop")
        stage.chmod(0o755)
        artifact = output / f"Di-Tunnel-{version}-linux-amd64.deb"
        run("dpkg-deb", "--root-owner-group", "-Zxz", "-z9", "-Sextreme", "--threads-max=1", "--build", stage, artifact)
    checksum = digest(artifact)
    (output / (artifact.name + ".sha256")).write_text(checksum + "  " + artifact.name + "\n")
    run(sys.executable, root / "scripts/Test-LinuxPackage.py", artifact, "--expected-version", version, "--package-revision", revision)
    installer = build_installer(root, artifact, version, checksum, package_version)
    print("Linux package:", artifact, flush=True)
    print("Graphical installer:", installer, flush=True)


if __name__ == "__main__":
    main()
