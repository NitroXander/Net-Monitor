#!/usr/bin/env python3
"""Build a signed, sideloadable Android APK using only the Android SDK and a JDK."""
import argparse
import base64
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET
import zipfile

ROOT = Path(__file__).resolve().parent.parent
PROJECT = ROOT / "src" / "NetMonitor.Android"
WINDOWS = os.name == "nt"


def run(args, env=None):
    args = [str(a) for a in args]
    print("+", " ".join(args), flush=True)
    subprocess.run(args, cwd=ROOT, check=True, env=env)


def version_key(path):
    result = []
    for part in path.name.replace("android-", "").split("."):
        try:
            result.append(int(part))
        except ValueError:
            result.append(0)
    return result


def find_sdk(explicit):
    candidates = [explicit, os.environ.get("ANDROID_HOME"), os.environ.get("ANDROID_SDK_ROOT")]
    if WINDOWS and os.environ.get("LOCALAPPDATA"):
        candidates.append(str(Path(os.environ["LOCALAPPDATA"]) / "Android" / "Sdk"))
    candidates.append(str(Path.home() / "Android" / "Sdk"))
    for c in candidates:
        if c and (Path(c) / "platforms").is_dir():
            return Path(c)
    raise SystemExit("Android SDK not found. Set ANDROID_HOME or pass --sdk.")


def find_java():
    home = os.environ.get("JAVA_HOME")
    candidates = []
    if home:
        candidates.append(Path(home) / "bin")
    exe = ".exe" if WINDOWS else ""
    found_path = [shutil.which(n) for n in ("java", "javac", "keytool")]
    if not candidates and all(found_path):
        return tuple(Path(f) for f in found_path)
    if WINDOWS:
        candidates.append(Path(r"C:\Program Files\Java\jdk-21.0.12\bin"))
        java_root = Path(r"C:\Program Files\Java")
        if java_root.is_dir():
            candidates.extend(p / "bin" for p in sorted(java_root.glob("jdk*"), reverse=True))
    for c in candidates:
        if (c / ("java" + exe)).exists() and (c / ("javac" + exe)).exists():
            return c / ("java" + exe), c / ("javac" + exe), c / ("keytool" + exe)
    found = [shutil.which(n) for n in ("java", "javac", "keytool")]
    if not all(found):
        raise SystemExit("A JDK is required. Set JAVA_HOME.")
    return tuple(Path(f) for f in found)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--sdk")
    parser.add_argument("--output", default=str(ROOT / "artifacts" / "android"))
    args = parser.parse_args()

    sdk = find_sdk(args.sdk)
    java, javac, keytool = find_java()
    platforms = [p for p in (sdk / "platforms").iterdir() if (p / "android.jar").exists()]
    builds = [p for p in (sdk / "build-tools").iterdir() if (p / "lib" / "d8.jar").exists()]
    if not platforms or not builds:
        raise SystemExit("Install an Android platform (API 29 or newer) and Android build-tools.")
    preferred = [p for p in platforms if p.name == "android-36"]
    android = (preferred[0] if preferred else sorted(platforms, key=version_key)[-1]) / "android.jar"
    tools = sorted(builds, key=version_key)[-1]
    suffix = ".exe" if WINDOWS else ""
    aapt2 = tools / ("aapt2" + suffix)
    zipalign = tools / ("zipalign" + suffix)

    version = ET.parse(ROOT / "Directory.Build.props").getroot().findtext("./PropertyGroup/Version")
    parts = [int(x) for x in version.split(".")[:3]]
    while len(parts) < 3:
        parts.append(0)
    code = max(1, parts[0] * 10000 + parts[1] * 100 + parts[2])

    output = Path(args.output).resolve()
    output.mkdir(parents=True, exist_ok=True)

    with tempfile.TemporaryDirectory(prefix="netmonitor-android-") as temp:
        work = Path(temp)
        generated = work / "generated"
        classes = work / "classes"
        dex = work / "dex"
        assets = work / "assets"
        for d in (generated, classes, dex, assets):
            d.mkdir()

        for name in ("world.map", "countries.csv"):
            shutil.copy2(ROOT / "src" / "NetMonitor.App" / "Assets" / name, assets / name)

        compiled = work / "resources.zip"
        run([aapt2, "compile", "--dir", PROJECT / "res", "-o", compiled])
        unsigned = work / "unsigned.apk"
        run([
            aapt2, "link", "-o", unsigned, "-I", android,
            "--manifest", PROJECT / "AndroidManifest.xml",
            "--java", generated, "-A", assets,
            "--version-code", code, "--version-name", version,
            compiled
        ])

        sources = sorted((PROJECT / "src").rglob("*.java")) + sorted(generated.rglob("*.java"))
        source_list = work / "sources.txt"
        source_list.write_text("\n".join('"' + p.as_posix() + '"' for p in sources), encoding="utf-8")
        run([
            javac, "-encoding", "UTF-8", "-source", "8", "-target", "8",
            "-bootclasspath", str(android) + os.pathsep + str(tools / "core-lambda-stubs.jar"),
            "-Xlint:-options", "-d", classes, "@" + str(source_list)
        ])

        jar = work / "classes.jar"
        with zipfile.ZipFile(jar, "w", zipfile.ZIP_DEFLATED) as z:
            for p in sorted(classes.rglob("*.class")):
                z.write(p, p.relative_to(classes).as_posix())

        run([
            java, "-cp", tools / "lib" / "d8.jar", "com.android.tools.r8.D8",
            "--release", "--lib", android, "--min-api", "29", "--output", dex, jar
        ])
        with zipfile.ZipFile(unsigned, "a", zipfile.ZIP_DEFLATED) as z:
            for p in sorted(dex.glob("*.dex")):
                z.write(p, p.name)

        aligned = work / "aligned.apk"
        run([zipalign, "-f", "-p", "4", unsigned, aligned])

        env = os.environ.copy()
        release_key = env.get("NETMONITOR_ANDROID_KEYSTORE")
        if not release_key and env.get("NETMONITOR_ANDROID_KEYSTORE_BASE64"):
            release_path = work / "release.keystore"
            release_path.write_bytes(base64.b64decode(env["NETMONITOR_ANDROID_KEYSTORE_BASE64"]))
            release_key = str(release_path)

        if release_key:
            keystore = Path(release_key)
            alias = env.get("NETMONITOR_ANDROID_KEY_ALIAS", "netmonitor")
            if "NETMONITOR_ANDROID_KEYSTORE_PASSWORD" not in env:
                raise SystemExit("NETMONITOR_ANDROID_KEYSTORE_PASSWORD is required for release signing.")
            password_env = "NETMONITOR_ANDROID_KEYSTORE_PASSWORD"
            kind = "release"
        else:
            keystore = Path.home() / ".netmonitor" / "android-debug.keystore"
            keystore.parent.mkdir(parents=True, exist_ok=True)
            alias = "androiddebugkey"
            password_env = "NETMONITOR_DEBUG_KEYSTORE_PASSWORD"
            env[password_env] = "android"
            kind = "debug"
            if not keystore.exists():
                run([
                    keytool, "-genkeypair", "-keystore", keystore, "-storetype", "JKS",
                    "-alias", alias, "-keyalg", "RSA", "-keysize", "2048", "-validity", "10000",
                    "-storepass:env", password_env, "-keypass:env", password_env,
                    "-dname", "CN=NetMonitor Debug,O=NetMonitor,C=US"
                ], env=env)
                if not WINDOWS:
                    keystore.chmod(0o600)

        apk = output / f"NetMonitor-{version}-android-{kind}.apk"
        signer = [java, "-jar", tools / "lib" / "apksigner.jar"]
        sign = signer + [
            "sign", "--ks", keystore, "--ks-key-alias", alias,
            "--ks-pass", "env:" + password_env,
            "--key-pass", "env:" + ("NETMONITOR_ANDROID_KEY_PASSWORD" if release_key and "NETMONITOR_ANDROID_KEY_PASSWORD" in env else password_env),
            "--out", apk, aligned
        ]
        run(sign, env=env)
        run(signer + ["verify", "--verbose", apk])
        print(f"Created {apk}")


if __name__ == "__main__":
    try:
        main()
    except subprocess.CalledProcessError as e:
        sys.exit(e.returncode or 1)
