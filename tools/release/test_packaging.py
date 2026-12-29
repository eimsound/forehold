"""Offline checks for release names, archive metadata and checksum format."""
import argparse
import hashlib
import os
from pathlib import Path
import shutil
import subprocess
import tarfile
import tempfile
import unittest
from unittest.mock import patch
import zipfile

import appimage
import package_desktop
import package_web
import packaging_common as packaging


class Packaging(unittest.TestCase):
    def test_mac_link_target(self):
        with patch("subprocess.run") as probe, patch("subprocess.check_output") as sdk:
            for status, version, minimum in ((0, "", "27.0"), (1, "26.4\n", "26.4"), (1, "", "26.0")):
                probe.return_value.returncode = status
                sdk.return_value = version
                options = package_desktop.mac_options(Path("stage"), "1.2.3")
                self.assertIn(f"-p:AppleMinOSVersion={minimum}", options)

    def test_invalid_runtime_override(self):
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp) / "runtime"
            path.write_bytes(b"\x7fELF" + bytes(4) + b"AI\x02")
            with patch.dict(os.environ, FOREHOLD_APPIMAGE_RUNTIME=str(path)):
                for rid in appimage.RUNTIMES:
                    with self.assertRaisesRegex(ValueError, "SHA-256"):
                        appimage.runtime(rid)

    @staticmethod
    def publish_desktop(project, release, out, flag, rid, *options):
        (out / "Assets").mkdir(parents=True)
        (out / "Assets/forehold.png").write_bytes(b"icon")
        (out / ("Forehold.exe" if rid == "win-x64" else "Forehold")).write_bytes(b"app")

    def test_windows_name(self):
        with tempfile.TemporaryDirectory() as temp, patch.object(packaging, "OUTPUT", Path(temp)), \
                patch.object(package_desktop, "ARTIFACTS", Path(temp)), \
                patch.object(package_desktop, "publish", self.publish_desktop), patch.object(package_desktop, "legal"):
            package_desktop.package("win-x64", "1.2.3")
            with zipfile.ZipFile(Path(temp) / "Forehold-1.2.3-win-x64.zip") as packed:
                self.assertEqual(packed.read("Forehold-1.2.3-win-x64/Forehold.exe"), b"app")

    @unittest.skipUnless(shutil.which("mksquashfs") and shutil.which("unsquashfs"), "requires squashfs-tools")
    def test_linux_packages(self):
        # Exercise real offset extraction without downloading or executing a runtime.
        prefix = b"\x7fELF" + bytes(4) + b"AI\x02" + bytes(512)
        with tempfile.TemporaryDirectory() as temp, patch.object(packaging, "OUTPUT", Path(temp)), \
                patch.object(package_desktop, "ARTIFACTS", Path(temp)), \
                patch.object(package_desktop, "publish", self.publish_desktop), \
                patch("notices.generate", lambda out, *_: out.write_bytes(b"base notices\n")), \
                patch.object(appimage, "runtime", return_value=prefix), patch("platform.machine", return_value="other"):
            for rid in ("linux-x64", "linux-arm64"):
                with self.subTest(rid=rid):
                    package_desktop.package(rid, "1.2.3")
                    name = f"Forehold-1.2.3-{rid}"
                    with tarfile.open(Path(temp) / (name + ".tar.gz")) as packed:
                        self.assertEqual({m.name.split("/", 1)[1]: m.mode for m in packed}, {
                            "forehold": 0o755, "forehold.desktop": 0o644, "Assets/forehold.png": 0o644,
                            "LICENSE": 0o644, "THIRD-PARTY-NOTICES.txt": 0o644})
                        desktop = packed.extractfile(name + "/forehold.desktop").read()
                        self.assertEqual(packed.extractfile(name + "/forehold").read(), b"app")
                    for line in ("[Desktop Entry]", "Type=Application", "Name=Forehold", "Exec=forehold",
                                 "Icon=forehold", "Terminal=false", "Categories=Development;System;",
                                 "StartupWMClass=app.forehold.desktop"):
                        self.assertIn(line.encode(), desktop.splitlines())
                    self.assertRegex(desktop, rb"(?m)^Comment=.+$")
                    image = Path(temp) / (name + ".AppImage")
                    data = image.read_bytes()
                    self.assertTrue(data.startswith(prefix + b"hsqs"))
                    self.assertEqual(image.stat().st_mode & 0o777, 0o755)
                    checksum = image.with_suffix(".AppImage.sha256")
                    self.assertEqual(checksum.read_text(), f"{hashlib.sha256(data).hexdigest()}  {image.name}\n")
                    root = Path(temp) / rid
                    subprocess.run(["unsquashfs", "-quiet", "-no-progress", "-o", str(len(prefix)),
                                    "-d", root, image], check=True)
                    self.assertEqual((root / ".DirIcon").readlink(), Path("forehold.png"))
                    for path in ("AppRun", "usr/bin/forehold"):
                        self.assertEqual((root / path).stat().st_mode & 0o777, 0o755)
                    self.assertEqual((root / "usr/bin/forehold").read_bytes(), b"app")
                    for path in ("forehold.desktop", "usr/share/applications/forehold.desktop"):
                        self.assertEqual((root / path).read_bytes(), desktop)
                    for path in ("forehold.png", "usr/bin/Assets/forehold.png",
                                 "usr/share/icons/hicolor/256x256/apps/forehold.png"):
                        self.assertEqual((root / path).read_bytes(), b"icon")
                    notices = (root / "THIRD-PARTY-NOTICES.txt").read_bytes()
                    for label in (b"base notices", b"AppImage/type2-runtime 20251108", b"libfuse", b"musl",
                                  b"squashfuse", b"libzstd", b"zlib", b"mimalloc"):
                        self.assertIn(label, notices)
                    package_desktop.package(rid, "1.2.3")
                    self.assertEqual(image.read_bytes(), data)

    @unittest.skipUnless(os.name == "posix", "requires POSIX permissions")
    def test_portable_context(self):
        def publish(project, release, server, *options):
            (server / "unused").mkdir(parents=True)
            (server / "unused/file").touch()
            for suffix in (".dll", ".deps.json", ".runtimeconfig.json"):
                (server / ("Forehold.Service" + suffix)).write_bytes(b"service")

        with tempfile.TemporaryDirectory() as temp, patch.object(package_web, "ARTIFACTS", Path(temp)), \
                patch.object(package_web, "publish", publish), patch.object(packaging, "OUTPUT", Path(temp)), \
                patch("notices.generate", lambda out, *_: out.write_bytes(b"notices")):
            work = Path(temp)
            previous = os.umask(0o077)
            try:
                (work / "client/wwwroot").mkdir(parents=True)
                (work / "client/wwwroot/index.html").write_bytes(b"site")
                package_web.bundle(work, "1.2.3", None)
            finally:
                os.umask(previous)
            context = work / "web-docker"
            self.assertFalse((context / "server/unused").exists())
            for path in (context, *context.rglob("*")):
                mode = 0o755 if path.is_dir() or path == context / "entrypoint.sh" else 0o644
                self.assertEqual(path.stat().st_mode & 0o777, mode, path)

    def test_version(self):
        for value in ("0.1.0-preview.2", "1.2.3", "1.2.3-rc-1"):
            self.assertEqual(value, packaging.version(value))
        for value in ("v1.2.3", "1.2", "1.2.3-", "1.2.3-a..b", "01.2.3", "1.2.3-01", "1.2.3+build"):
            with self.assertRaises(argparse.ArgumentTypeError, msg=value):
                packaging.version(value)

    def test_reproducible_archives(self):
        with tempfile.TemporaryDirectory() as temp, patch.object(packaging, "OUTPUT", Path(temp) / "release"):
            stage = Path(temp) / "Forehold"
            stage.mkdir()
            app = stage / "app"
            app.write_bytes(b"executable")
            (stage / "LICENSE").write_text("license")
            for windows in (False, True):
                with self.subTest(windows=windows):
                    archive = packaging.OUTPUT / ("Forehold.zip" if windows else "Forehold.tar.gz")
                    packaging.archive(stage, [app], windows=windows)
                    data = archive.read_bytes()
                    os.utime(app, (1600000000, 1600000000))
                    packaging.archive(stage, [app], windows=windows)
                    self.assertEqual(data, archive.read_bytes())
                    checksum = archive.with_name(archive.name + ".sha256")
                    self.assertEqual(checksum.read_bytes(), f"{hashlib.sha256(data).hexdigest()}  {archive.name}\n".encode())
                    if windows:
                        with zipfile.ZipFile(archive) as packed:
                            self.assertIsNone(packed.testzip())
                            self.assertEqual(packed.read("Forehold/app"), b"executable")
                    else:
                        with tarfile.open(archive) as packed:
                            self.assertEqual(packed.getmember("Forehold/app").mode, 0o755)
                            self.assertEqual(packed.getmember("Forehold/LICENSE").mode, 0o644)


if __name__ == "__main__":
    unittest.main()
