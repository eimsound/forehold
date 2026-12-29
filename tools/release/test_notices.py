"""Exercise real restore graphs, including cross-target restores on Linux."""
from pathlib import Path
import subprocess
import tempfile
import unittest

import notices


def restore(project, *properties):
    subprocess.run(["dotnet", "restore", f"src/Forehold.{project}", "--verbosity", "quiet",
                    *properties], cwd=notices.ROOT, check=True)


class Notices(unittest.TestCase):
    def check_output(self, target, rid, *names):
        with tempfile.TemporaryDirectory() as temp:
            output = Path(temp) / "notices.txt"
            notices.generate(output, target, rid)
            text = output.read_text(encoding="utf-8").casefold()
            for name in (*names, *notices.LICENSES, "Forehold connection icons", "Kubernetes CRI"):
                self.assertTrue(name.casefold() in text, name)

    def test_desktop(self):
        for rid, platform in (("win-x64", "Windows"), ("osx-arm64", "Apple"),
                              ("linux-arm64", "Linux"), ("linux-x64", "Linux")):
            with self.subTest(rid=rid):
                # restore -r alone sets RuntimeIdentifiers, leaving Fuju on the host platform.
                restore("Desktop", f"-p:RuntimeIdentifier={rid}", "-p:PublishAot=true")
                self.check_output("desktop", None if rid == "linux-x64" else rid,
                                  f"Fuju.{platform}/", f"Fuju.Native.{rid}/",
                                  f"runtime.{rid}.Microsoft.DotNet.ILCompiler/",
                                  f"Microsoft.NETCore.App.Runtime.NativeAOT.{rid}/")

    def test_web(self):
        restore("Web", "-p:RunAOTCompilation=false")
        for rid in (*notices.LINUX, None):
            with self.subTest(rid=rid):
                runtime = []
                if rid:
                    restore("Service", f"-p:RuntimeIdentifier={rid}", "-p:SelfContained=true")
                    runtime = [f"Microsoft.{app}.App.Runtime.{rid}/" for app in ("NETCore", "AspNetCore")]
                else:
                    restore("Service")
                self.check_output("web", rid, "Fuju.Web/", "Fuju.Native.browser-wasm/", *runtime)

    def test_case_and_unknown_package(self):
        with tempfile.TemporaryDirectory() as temp:
            package = Path(temp) / "Fuju.Test/1.0"
            package.mkdir(parents=True)
            for name in (" LICENSE.md", "Third-Party-Notices.TXT", "Notice"):
                (package / name).touch()
            found = notices.package_dir([temp], "fuju.test/1.0")
            self.assertCountEqual(notices.package_files(found), package.iterdir())
        assets = {"packageFolders": [], "libraries": {"New/1": {"type": "package", "path": "new/1"}}}
        with self.assertRaisesRegex(ValueError, "New/1"):
            list(notices.dependencies(assets, []))


if __name__ == "__main__":
    unittest.main()
