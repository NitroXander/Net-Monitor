#!/usr/bin/env python3
"""Verify Linux package contents, architectures, permissions and update metadata."""
import argparse
import hashlib
import io
from pathlib import Path
import tarfile
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parent.parent


def require(condition, message):
    if not condition:
        raise SystemExit(message)


def check_files(tar, prefix, arch, version):
    members = {m.name: m for m in tar.getmembers()}

    def read(name):
        path = prefix + name
        require(path in members, f"Missing {path}")
        return tar.extractfile(members[path]).read()

    require(read("version.txt").decode().strip() == version, "Incorrect version.txt")
    for name in ("netmonitor", "netmonitor-service"):
        data = read(name)
        require(data[:4] == b"\x7fELF", f"{name} is not an ELF executable")
        machine = int.from_bytes(data[18:20], "little")
        require(machine == {"x64": 62, "arm64": 183}[arch], f"{name} has the wrong architecture")
        require(members[prefix + name].mode == 0o755, f"{name} is not executable")
        read(name + ".dll")
    for name in ("install.sh", "uninstall.sh"):
        require(members.get(prefix + name) is not None and members[prefix + name].mode == 0o755,
                f"{name} is missing or not executable")
        require(b"\r\n" not in read(name), f"{name} contains Windows line endings")
    for name in ("LICENSE", "Lucide-LICENSE.txt", "netmonitor.service", "netmonitor.desktop"):
        read(name)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--arch", choices=["x64", "arm64", "all"], default="all")
    parser.add_argument("--output", default=str(ROOT / "artifacts" / "linux"))
    args = parser.parse_args()
    output = Path(args.output)
    version = ET.parse(ROOT / "Directory.Build.props").getroot().findtext("./PropertyGroup/Version")
    checksums = {}
    for line in (output / "SHA256SUMS-linux.txt").read_text(encoding="ascii").splitlines():
        digest, name = line.split(None, 1)
        checksums[name.strip()] = digest

    for arch in (["x64", "arm64"] if args.arch == "all" else [args.arch]):
        tarball = output / f"NetMonitor-{version}-linux-{arch}.tar.gz"
        deb_arch = {"x64": "amd64", "arm64": "arm64"}[arch]
        deb = output / f"netmonitor_{version}_{deb_arch}.deb"
        with tarfile.open(tarball, "r:gz") as tar:
            check_files(tar, f"NetMonitor-{version}-linux-{arch}/", arch, version)

        raw = deb.read_bytes()
        require(raw[:8] == b"!<arch>\n", "Invalid Debian archive")
        parts = {}
        offset = 8
        while offset < len(raw):
            header = raw[offset:offset + 60]
            name = header[:16].decode().strip().rstrip("/")
            size = int(header[48:58].decode().strip())
            offset += 60
            parts[name] = raw[offset:offset + size]
            offset += size + size % 2
        require(parts.get("debian-binary") == b"2.0\n", "Invalid Debian version")
        with tarfile.open(fileobj=io.BytesIO(parts["control.tar.gz"]), mode="r:gz") as tar:
            control = tar.extractfile("./control").read().decode()
            require(f"Architecture: {deb_arch}\n" in control, "Incorrect Debian architecture")
            require(f"Version: {version}\n" in control, "Incorrect Debian version")
            for script in ("postinst", "prerm", "postrm"):
                require(tar.getmember("./" + script).mode == 0o755, f"{script} is not executable")
        with tarfile.open(fileobj=io.BytesIO(parts["data.tar.gz"]), mode="r:gz") as tar:
            check_files(tar, "./opt/netmonitor/", arch, version)
            for name in ("./lib/systemd/system/netmonitor.service",
                         "./usr/share/applications/netmonitor.desktop", "./usr/bin/netmonitor"):
                require(name in tar.getnames(), f"Missing {name}")
        for path in (tarball, deb):
            require(checksums.get(path.name) == hashlib.sha256(path.read_bytes()).hexdigest(),
                    f"Checksum mismatch for {path.name}")
            print(f"PASS {path.name}")


if __name__ == "__main__":
    main()
