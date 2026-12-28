#!/usr/bin/env python3
"""Build self-contained Linux tarballs and Debian packages. Works on Linux and Windows."""
import argparse
import hashlib
import io
import os
from pathlib import Path
import shutil
import struct
import subprocess
import tarfile
import time
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parent.parent
PACKAGING = ROOT / "src" / "NetMonitor.Linux" / "packaging"


def run(args):
    print("+", " ".join(map(str, args)), flush=True)
    subprocess.run(list(map(str, args)), cwd=ROOT, check=True)


def add_bytes(tar, name, data, mode=0o644):
    info = tarfile.TarInfo(name)
    info.size = len(data)
    info.mode = mode
    info.mtime = int(time.time())
    info.uid = info.gid = 0
    info.uname = info.gname = "root"
    tar.addfile(info, io.BytesIO(data))


def add_dir(tar, name):
    info = tarfile.TarInfo(name.rstrip("/") + "/")
    info.type = tarfile.DIRTYPE
    info.mode = 0o755
    info.mtime = int(time.time())
    info.uname = info.gname = "root"
    tar.addfile(info)


def add_link(tar, name, target):
    info = tarfile.TarInfo(name)
    info.type = tarfile.SYMTYPE
    info.linkname = target
    info.mode = 0o777
    info.mtime = int(time.time())
    info.uname = info.gname = "root"
    tar.addfile(info)


def executable(path):
    if path.suffix.lower() in (".pdb",):
        return False
    if path.name in ("netmonitor", "netmonitor-service", "createdump", "install.sh", "uninstall.sh"):
        return True
    try:
        with path.open("rb") as f:
            return f.read(4) == b"\x7fELF"
    except OSError:
        return False


def content(path):
    data = path.read_bytes()
    if path.suffix in (".sh", ".service", ".desktop"):
        data = data.replace(b"\r\n", b"\n")
    return data


def icon_png():
    data = (ROOT / "src/NetMonitor.App/Assets/NetMonitor.ico").read_bytes()
    _, kind, count = struct.unpack_from("<HHH", data)
    if kind != 1:
        return None
    best = None
    for i in range(count):
        w, h, _, _, _, _, size, offset = struct.unpack_from("<BBBBHHII", data, 6 + i * 16)
        image = data[offset:offset + size]
        if image.startswith(b"\x89PNG\r\n\x1a\n"):
            width = w or 256
            if best is None or width > best[0]:
                best = (width, image)
    return best


def ar_member(out, name, data):
    header = (
        f"{name:<16}{int(time.time()):<12}{0:<6}{0:<6}{'100644':<8}{len(data):<10}`\n"
    ).encode("ascii")
    if len(header) != 60:
        raise ValueError("Invalid ar header")
    out.write(header)
    out.write(data)
    if len(data) % 2:
        out.write(b"\n")


def make_tar(entries):
    buffer = io.BytesIO()
    with tarfile.open(fileobj=buffer, mode="w:gz", format=tarfile.GNU_FORMAT) as tar:
        entries(tar)
    return buffer.getvalue()


def package(stage, output, arch, version):
    prefix = f"NetMonitor-{version}-linux-{arch}"
    files = sorted(p for p in stage.rglob("*") if p.is_file() and p.suffix != ".pdb")
    icon = icon_png()

    tarball = output / f"{prefix}.tar.gz"

    def tar_entries(tar):
        add_dir(tar, prefix)
        for p in files:
            rel = p.relative_to(stage).as_posix()
            add_bytes(tar, f"{prefix}/{rel}", content(p), 0o755 if executable(p) else 0o644)

    tarball.write_bytes(make_tar(tar_entries))

    deb_arch = {"x64": "amd64", "arm64": "arm64"}[arch]
    deb = output / f"netmonitor_{version}_{deb_arch}.deb"
    installed = sum(p.stat().st_size for p in files)

    def data_entries(tar):
        directories = set()

        def parents(path):
            parts = Path(path).parts[:-1]
            current = ""
            for part in parts:
                current = f"{current}/{part}" if current else part
                if current not in directories:
                    directories.add(current)
                    add_dir(tar, "./" + current)

        def put(path, data, mode=0o644):
            parents(path)
            add_bytes(tar, "./" + path, data, mode)

        for p in files:
            rel = p.relative_to(stage).as_posix()
            put("opt/netmonitor/" + rel, content(p), 0o755 if executable(p) else 0o644)
        put("lib/systemd/system/netmonitor.service", content(PACKAGING / "netmonitor.service"))
        put("usr/share/applications/netmonitor.desktop", content(PACKAGING / "netmonitor.desktop"))
        put("usr/share/doc/netmonitor/copyright", (ROOT / "LICENSE").read_bytes())
        if icon:
            put("usr/share/icons/hicolor/256x256/apps/netmonitor.png", icon[1])
        parents("usr/bin/netmonitor")
        add_link(tar, "./usr/bin/netmonitor", "/opt/netmonitor/netmonitor")

    control = f"""Package: netmonitor
Version: {version}
Section: net
Priority: optional
Architecture: {deb_arch}
Maintainer: NetMonitor contributors
Depends: nftables, libc6, libstdc++6, libgcc-s1, libfontconfig1, libx11-6, libice6, libsm6
Recommends: libnotify-bin
Installed-Size: {(installed + 1023) // 1024}
Homepage: https://github.com/NitroXander/Net-Monitor
Description: Network monitor and per-application firewall
 Monitor traffic by application, view connection history, and control
 network access using nftables.
"""
    postinst = """#!/bin/sh
set -e
if [ "$1" = configure ]; then
    getent group netmonitor >/dev/null 2>&1 || groupadd --system netmonitor
    getent group netmonitor-admin >/dev/null 2>&1 || groupadd --system netmonitor-admin
    if [ -d /run/systemd/system ]; then
        systemctl daemon-reload
        systemctl enable netmonitor.service
        systemctl restart netmonitor.service
    fi
    echo "Grant a user access with: sudo usermod -a -G netmonitor,netmonitor-admin USER"
    echo "Then log out and back in."
fi
"""
    prerm = """#!/bin/sh
set -e
if [ -d /run/systemd/system ]; then
    systemctl stop netmonitor.service || true
    if [ "$1" = remove ]; then
        systemctl disable netmonitor.service || true
    fi
fi
if [ "$1" = remove ] && [ -x /opt/netmonitor/netmonitor-service ]; then
    /opt/netmonitor/netmonitor-service --remove-firewall || true
fi
"""
    postrm = """#!/bin/sh
set -e
if [ -d /run/systemd/system ]; then
    systemctl daemon-reload || true
fi
if [ "$1" = purge ]; then
    rm -rf /var/lib/netmonitor
fi
"""

    def control_entries(tar):
        add_bytes(tar, "./control", control.encode())
        add_bytes(tar, "./postinst", postinst.encode(), 0o755)
        add_bytes(tar, "./prerm", prerm.encode(), 0o755)
        add_bytes(tar, "./postrm", postrm.encode(), 0o755)

    with deb.open("wb") as out:
        out.write(b"!<arch>\n")
        ar_member(out, "debian-binary", b"2.0\n")
        ar_member(out, "control.tar.gz", make_tar(control_entries))
        ar_member(out, "data.tar.gz", make_tar(data_entries))
    print(f"Created {tarball}\nCreated {deb}")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--arch", choices=["x64", "arm64", "all"], default="all")
    parser.add_argument("--output", default=str(ROOT / "artifacts" / "linux"))
    args = parser.parse_args()
    version = ET.parse(ROOT / "Directory.Build.props").getroot().findtext("./PropertyGroup/Version")
    if not version:
        raise SystemExit("Version missing from Directory.Build.props")
    output = Path(args.output).resolve()
    output.mkdir(parents=True, exist_ok=True)
    arches = ["x64", "arm64"] if args.arch == "all" else [args.arch]

    for arch in arches:
        stage = output / f"stage-{arch}"
        if stage.exists():
            shutil.rmtree(stage)
        stage.mkdir(parents=True)
        for project in ("NetMonitor.Linux", "NetMonitor.CrossPlatform"):
            run([
                "dotnet", "publish", ROOT / "src" / project / f"{project}.csproj",
                "-c", "Release", "-r", f"linux-{arch}", "--self-contained", "true",
                "-p:DebugType=None", "-p:DebugSymbols=false", "-o", stage
            ])
        for name in ("install.sh", "uninstall.sh", "netmonitor.service", "netmonitor.desktop"):
            shutil.copy2(PACKAGING / name, stage / name)
        shutil.copy2(ROOT / "LICENSE", stage / "LICENSE")
        shutil.copy2(ROOT / "src/NetMonitor.CrossPlatform/Assets/Lucide-LICENSE.txt", stage / "Lucide-LICENSE.txt")
        (stage / "version.txt").write_bytes((version + "\n").encode("ascii"))
        icon = icon_png()
        if icon:
            (stage / "netmonitor.png").write_bytes(icon[1])
        package(stage, output, arch, version)
        shutil.rmtree(stage)

    sums = []
    for p in sorted(output.iterdir()):
        if p.is_file() and (p.name.endswith(".deb") or p.name.endswith(".tar.gz")):
            sums.append(f"{hashlib.sha256(p.read_bytes()).hexdigest()}  {p.name}\n")
    (output / "SHA256SUMS-linux.txt").write_text("".join(sums), encoding="ascii")


if __name__ == "__main__":
    main()
