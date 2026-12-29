"""Publish a Native AOT Desktop archive on its target platform."""
import argparse
from pathlib import Path
import shutil
import subprocess
import tempfile

import appimage
import notices
from packaging_common import ARTIFACTS, archive, legal, publish, version


def mac_options(stage, release):
    # Fuju's main Rust object targets 27.0. Probe the actual Xcode driver,
    # since hosted runners can still have a 26.x SDK.
    probe = subprocess.run(["xcrun", "clang", "-target", "arm64-apple-macos27.0",
                            "-x", "c", "-", "-o", stage.parent / "probe"],
                           input=b"int main(void) { return 0; }")
    minimum = "27.0"
    if probe.returncode:
        try:
            sdk = subprocess.check_output(["xcrun", "--sdk", "macosx", "--show-sdk-version"], text=True)
            minimum = sdk.strip() or "26.0"
        except (OSError, subprocess.CalledProcessError):
            minimum = "26.0"
    return ["-p:FujuPackage=true", "-p:FujuMacArchive=none", f"-p:FujuPackageDir={stage}/",
            f"-p:FujuAppVersion={release.partition('-')[0]}", f"-p:AppleMinOSVersion={minimum}"]


def mac_bundle(stage, published):
    app = stage / "Forehold.app"
    contents = app / "Contents"
    assets = contents / "Resources/Assets"
    assets.mkdir()
    shutil.copyfile(published / "Assets/forehold.png", assets / "forehold.png")
    # Keep the launch requirement even when the older linker needs a lower target.
    subprocess.run(["plutil", "-replace", "LSMinimumSystemVersion", "-string", "27.0",
                    contents / "Info.plist"], check=True)
    subprocess.run(["codesign", "--force", "--options", "runtime", "--sign", "-", app], check=True)
    subprocess.run(["codesign", "--verify", "--strict", app], check=True)
    return contents / "MacOS/Forehold"


def package(rid, release):
    ARTIFACTS.mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(dir=ARTIFACTS) as temp:
        published = Path(temp) / "out"
        stage = Path(temp) / f"Forehold-{release}-{rid}"
        stage.mkdir()
        mac = rid == "osx-arm64"
        windows = rid == "win-x64"
        options = mac_options(stage, release) if mac else []
        publish("Desktop", release, published, "-r", rid, "-p:PublishAot=true", *options)
        if mac:
            executable = mac_bundle(stage, published)
        else:
            executable = stage / ("Forehold.exe" if windows else "forehold")
            shutil.copyfile(published / ("Forehold.exe" if windows else "Forehold"), executable)
            if not windows:
                executable.chmod(0o755)
                shortcut = stage / "forehold.desktop"
                shutil.copyfile(notices.HERE / shortcut.name, shortcut)
                if shutil.which("desktop-file-validate"):
                    subprocess.run(["desktop-file-validate", shortcut], check=True)
            (stage / "Assets").mkdir()
            shutil.copyfile(published / "Assets/forehold.png", stage / "Assets/forehold.png")
        legal(stage, "desktop", rid)
        archive(stage, [executable], windows=windows)
        if rid in notices.LINUX:
            appimage.build(stage, rid)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--rid", choices=notices.DESKTOP, required=True)
    parser.add_argument("version", type=version)
    args = parser.parse_args()
    package(args.rid, args.version)
