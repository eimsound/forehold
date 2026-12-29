"""Assemble a type 2 AppImage from the Linux archive tree and verify without FUSE."""
import hashlib
import os
from pathlib import Path
import platform
import shutil
import subprocess
from urllib.request import urlopen

import notices
from packaging_common import digest, promote

TAG = "20251108"
RUNTIMES = {
    "linux-x64": ("x86_64", "2fca8b443c92510f1483a883f60061ad09b46b978b2631c807cd873a47ec260d"),
    "linux-arm64": ("aarch64", "00cbdfcf917cc6c0ff6d3347d59e0ca1f7f45a6df1a428a0d6d8a78664d87444"),
}
APPRUN = b'''#!/bin/sh
HERE="$(dirname "$(readlink -f "$0")")"
exec "$HERE/usr/bin/forehold" "$@"
'''


def runtime(rid):
    arch, expected = RUNTIMES[rid]
    override = os.environ.get("FOREHOLD_APPIMAGE_RUNTIME")
    if override:
        data = Path(override).read_bytes()
    else:
        url = f"https://github.com/AppImage/type2-runtime/releases/download/{TAG}/runtime-{arch}"
        with urlopen(url, timeout=60) as response:
            data = response.read()
    if hashlib.sha256(data).hexdigest() != expected:
        raise ValueError(f"SHA-256 mismatch for type2-runtime {TAG} ({arch})")
    if data[:4] != b"\x7fELF" or data[8:11] != b"AI\x02":
        raise ValueError("Expected an ELF type 2 AppImage runtime")
    return data


def appdir(stage):
    root = stage.parent / "Forehold.AppDir"
    root.mkdir()
    (root / "AppRun").write_bytes(APPRUN)
    (root / ".DirIcon").symlink_to("forehold.png")
    for source, dest in (
        ("forehold", "usr/bin/forehold"),
        ("Assets/forehold.png", "usr/bin/Assets/forehold.png"),
        ("Assets/forehold.png", "forehold.png"),
        ("Assets/forehold.png", "usr/share/icons/hicolor/256x256/apps/forehold.png"),
        ("forehold.desktop", "forehold.desktop"),
        ("forehold.desktop", "usr/share/applications/forehold.desktop"),
        ("LICENSE", "LICENSE"),
        ("THIRD-PARTY-NOTICES.txt", "THIRD-PARTY-NOTICES.txt"),
    ):
        (root / dest).parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(stage / source, root / dest)
    with (root / "THIRD-PARTY-NOTICES.txt").open("ab") as stream:
        stream.write((notices.HERE / "licenses/type2-runtime").read_bytes())
    root.chmod(0o755)
    for path in root.rglob("*"):
        if not path.is_symlink():
            path.chmod(0o755 if path.is_dir() or path.name in ("AppRun", "forehold") else 0o644)
    return root


def verify(root, extracted):
    for source in root.rglob("*"):
        target = extracted / source.relative_to(root)
        if source.is_symlink():
            if target.readlink() != source.readlink():
                raise ValueError(f"Incorrect symlink in {target}")
        elif source.is_file():
            with source.open("rb") as original, target.open("rb") as copy:
                if source.stat().st_mode != target.lstat().st_mode or digest(original) != digest(copy):
                    raise ValueError(f"Incorrect mode or contents in {target}")


def build(stage, rid):
    prefix = runtime(rid)
    root = appdir(stage)
    work = stage.parent
    payload = work / "payload.sqfs"
    # mksquashfs rejects SOURCE_DATE_EPOCH together with explicit time flags.
    env = os.environ.copy()
    env.pop("SOURCE_DATE_EPOCH", None)
    subprocess.run(["mksquashfs", root, payload, "-root-owned", "-noappend", "-no-xattrs",
                    "-all-time", "0", "-mkfs-time", "0", "-quiet", "-no-progress"], env=env, check=True)
    image = work / (stage.name + ".AppImage")
    with image.open("wb") as out, payload.open("rb") as data:
        out.write(prefix)
        shutil.copyfileobj(data, out)
    image.chmod(0o755)
    with image.open("rb") as packed:
        if packed.read(len(prefix)) != prefix or packed.read(4) != b"hsqs":
            raise ValueError(f"Invalid AppImage header in {image}")
    subprocess.run(["unsquashfs", "-o", str(len(prefix)), "-d", work / "unpacked",
                    "-quiet", "-no-progress", image], check=True)
    verify(root, work / "unpacked")
    if platform.system() == "Linux" and platform.machine() == RUNTIMES[rid][0]:
        subprocess.run([image, "--appimage-extract"], cwd=work, check=True, stdout=subprocess.DEVNULL)
        verify(root, work / "squashfs-root")
    promote(image)
