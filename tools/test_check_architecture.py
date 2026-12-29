"""Exercise real MSBuild evaluation against disposable copies of the projects."""
import shutil
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

import check_architecture as guard


class ArchitectureTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        src = Path(temp.name).resolve() / "src"
        shutil.copytree(guard.SRC, src, ignore=shutil.ignore_patterns("bin", "obj"))
        override = patch.object(guard, "SRC", src)
        override.start()
        self.addCleanup(override.stop)

    def add(self, name, xml):
        path = guard.project(name)
        text = path.read_text(encoding="utf-8")
        path.write_text(text.replace("</Project>", xml + "</Project>"), encoding="utf-8")

    def test_new_shared_inputs(self):
        ui = guard.SRC / "Forehold.UI"
        (ui / "Extra.cs").touch()
        (ui / "Strings/extra.json").touch()
        (ui / "Assets/Connections/extra.svg").touch()
        for name in (*guard.HOSTS, "Service", "Client"):
            guard.check_project(name)

    def test_removed_and_duplicated_inputs(self):
        self.add("Web", '<ItemGroup><Compile Remove="$(MSBuildProjectDirectory)/../Forehold.UI/**/*.cs" /></ItemGroup>')
        shared = guard.SRC / "Forehold.UI/Forehold.UI.projitems"
        duplicate = '<ItemGroup><FujuStrings Include="$(MSBuildThisFileDirectory)Strings/*.json" /></ItemGroup>'
        text = shared.read_text(encoding="utf-8")
        shared.write_text(text.replace("</Project>", duplicate + "</Project>"), encoding="utf-8")
        with self.assertRaisesRegex(SystemExit, "Web UI Compile"):
            guard.check_project("Web")
        with self.assertRaisesRegex(SystemExit, "Desktop UI FujuStrings: expected 1, got 2"):
            guard.check_project("Desktop")

    def test_cross_host_inputs(self):
        self.add("Desktop", '<ItemGroup><Compile Include="../Forehold.Web/*.cs" /></ItemGroup>')
        self.add("Web", '<ItemGroup><ProjectReference Include="../Forehold.Desktop/*.csproj" /></ItemGroup>')
        with self.assertRaisesRegex(SystemExit, "forbidden Compile"):
            guard.check_project("Desktop")
        with self.assertRaisesRegex(SystemExit, "forbidden ProjectReference"):
            guard.check_project("Web")

    def test_service_cannot_link_desktop_manifests(self):
        manifests = guard.project("Desktop").parent / "Manifests"
        manifests.mkdir(exist_ok=True)
        (manifests / "Extra.cs").touch()
        self.add("Service", '<Import Project="extra.props" />')
        guard.project("Service").with_name("extra.props").write_text(
            '<Project><ItemGroup><Compile Include="../Forehold.Desktop/Manifests/*.cs" /></ItemGroup></Project>')
        with self.assertRaisesRegex(SystemExit, "forbidden Compile"):
            guard.check_project("Service")

    def test_inactive_service_desktop_link(self):
        self.add("Service", '<ItemGroup Condition="false"><Compile Include="../Forehold.Desktop/*.cs" /></ItemGroup>')
        with self.assertRaisesRegex(SystemExit, "forbidden Compile"):
            guard.check_project("Service")

    def test_compose_project_is_host_only(self):
        for name in ("Web", "Application", "Client"):
            self.add(name, '<ItemGroup><ProjectReference Include="../Forehold.Compose/Forehold.Compose.csproj" /></ItemGroup>')
            with self.subTest(name=name), self.assertRaisesRegex(SystemExit, "Forehold.Compose"):
                guard.check_project(name)

    def test_web_cannot_link_compose_through_shared_ui(self):
        shared = guard.SRC / "Forehold.UI/Forehold.UI.projitems"
        link = '<ItemGroup><Compile Include="$(MSBuildThisFileDirectory)../Forehold.Compose/*.cs" /></ItemGroup>'
        shared.write_text(shared.read_text().replace("</Project>", link + "</Project>"))
        with self.assertRaisesRegex(SystemExit, "forbidden Compile"):
            guard.check_project("Web")

    def test_web_cannot_reference_compose_binary(self):
        self.add("Web", '<ItemGroup><Reference Include="Forehold.Compose" /></ItemGroup>')
        with self.assertRaisesRegex(SystemExit, "forbidden Reference"):
            guard.check_project("Web")

    def test_hosts_require_compose_reference(self):
        for name in ("Desktop", "Service"):
            self.add(name, '<ItemGroup><ProjectReference Remove="../Forehold.Compose/*.csproj" /></ItemGroup>')
            with self.subTest(name=name), self.assertRaisesRegex(SystemExit, "expected 1, got 0"):
                guard.check_project(name)

    def test_compose_excludes_fuju(self):
        self.add("Compose", '<ItemGroup><PackageReference Include="Fuju.Editor" /></ItemGroup>')
        with self.assertRaisesRegex(SystemExit, "forbidden PackageReference"):
            guard.check_project("Compose")

    def test_imported_core_reference(self):
        self.add("Application", '<Import Project="extra.props" />')
        guard.project("Application").with_name("extra.props").write_text(
            '<Project><ItemGroup><ProjectReference Include="../Forehold.Service/*.csproj" /></ItemGroup></Project>')
        with self.assertRaisesRegex(SystemExit, "Forbidden project reference"):
            guard.check_project("Application")

    def test_client_requires_application(self):
        self.add("Client", '<ItemGroup><ProjectReference Remove="@(ProjectReference)" /></ItemGroup>')
        with self.assertRaisesRegex(SystemExit, "Client ProjectReference"):
            guard.check_project("Client")

    def test_client_host_symbol(self):
        guard.project("Client").with_name("Extra.cs").write_text("#if DEBUG || !FOREHOLD_WEB\n#endif\n")
        with self.assertRaisesRegex(SystemExit, "host symbol"):
            guard.check_project("Client")

    def test_inactive_host_import(self):
        self.add("Client", '<Import Project="../Forehold.Web/extra.props" Condition="false" />')
        with self.assertRaisesRegex(SystemExit, "forbidden import"):
            guard.check_project("Client")

    def test_service_requires_direct_resources(self):
        service = guard.project("Service")
        shutil.copytree(guard.SRC / "Forehold.UI/Strings", service.parent / "Strings")
        text = service.read_text(encoding="utf-8")
        service.write_text(text.replace("../Forehold.UI/Strings", "Strings"), encoding="utf-8")
        with self.assertRaisesRegex(SystemExit, "Service Compose resources"):
            guard.check_project("Service")

    def test_service_metadata(self):
        self.add("Service", '<ItemGroup><EmbeddedResource Update="@(EmbeddedResource)" WithCulture="true" /></ItemGroup>')
        with self.assertRaisesRegex(SystemExit, "invalid Compose resource metadata"):
            guard.check_project("Service")


if __name__ == "__main__":
    unittest.main()
