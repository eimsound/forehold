"""Check direct dependencies and evaluated Release inputs without building."""
from collections import Counter
import json
from pathlib import Path
import re
import subprocess
import xml.etree.ElementTree as xml

SRC = Path(__file__).resolve().parents[1] / "src"
HOSTS = ("Desktop", "Web")
HOST_SYMBOL = re.compile(r"\b(?:FOREHOLD_)?(?:WEB|DESKTOP|SERVICE|BROWSER|WASM)\b")

# Composition belongs above the independent lower modules.
allowed = {name: set() for name in ("Connections", "Diagnostics", "Runtime", "Clusters",
                                   "Transports", "Projects", "Nodes")}
allowed["Hosting"] = {"Connections"}
allowed["Runtime"] = {"Connections", "Hosting"}
allowed["Application"] = set(allowed)
allowed["Client"] = {"Application"}
allowed["Compose"] = {"Connections", "Projects"}
allowed["Service"] = {"Application", "Compose"}
allowed["Desktop"] = {"Application", "Client", "Compose"}
allowed["Web"] = {"Application", "Client"}


def project(name):
    return SRC / f"Forehold.{name}/Forehold.{name}.csproj"


def evaluate(source):
    result = subprocess.run([
        "dotnet", "msbuild", str(source), "-nologo", "-m:1", "-p:Configuration=Release",
        "-p:NuGetAudit=false", "-getProperty:DefineConstants",
        "-getItem:Compile,EmbeddedResource,FujuStrings,None,ProjectReference,Reference,PackageReference",
    ], stdout=subprocess.PIPE)
    if result.returncode:
        raise SystemExit(f"Cannot evaluate {source.name}: {result.stdout.decode(errors='replace')}")
    return json.loads(result.stdout)


def exactly_once(label, actual, expected):
    counts = Counter(actual)
    for path in sorted(expected | counts.keys()):
        if path not in expected or counts[path] != 1:
            raise SystemExit(f"{label}: expected {int(path in expected)}, got {counts[path]} for {path}")


def shared_inputs(name, items):
    ui = SRC / "Forehold.UI"
    strings = set(ui.glob("Strings/*.json"))
    if not strings:
        raise SystemExit("Missing UI localization JSON")
    if name == "Service":
        legacy = project("Desktop").parent / "Strings"
        if legacy.is_symlink() or legacy.is_file():
            raise SystemExit("Remove the Desktop/Strings link to UI translations")
        # Compare lexical FullPath before resolving any symlinks.
        compose = []
        for item in items["EmbeddedResource"]:
            path = Path(item["FullPath"])
            logical = item.get("LogicalName", "")
            if ui in path.parents or logical.startswith("Compose."):
                if logical != f"Compose.{path.name}" or item.get("WithCulture") != "false":
                    raise SystemExit(f"Service: invalid Compose resource metadata for {path}")
                compose.append(path)
        exactly_once("Service Compose resources", compose, strings)
        return

    code = {p for p in ui.rglob("*.cs") if not {"bin", "obj"}.intersection(p.relative_to(ui).parts)}
    assets = {p for p in ui.glob("Assets/Connections/*") if p.suffix in (".svg", ".png")}
    if not code or not assets:
        raise SystemExit("Missing shared UI code or connection assets")
    expected = {"Compile": code, "FujuStrings": strings, "EmbeddedResource": assets, "None": set()}
    # The same icon is copied on Desktop and embedded on Web.
    icons = set(ui.glob("Assets/*.png"))
    if not icons:
        raise SystemExit("Missing shared UI icon")
    expected["None" if name == "Desktop" else "EmbeddedResource"].update(icons)
    for kind, paths in expected.items():
        actual = []
        for item in items[kind]:
            path = Path(item["FullPath"])
            if ui not in path.parents and ui not in path.resolve().parents:
                continue
            if path not in icons and Path(item["DefiningProjectFullPath"]) != ui / "Forehold.UI.projitems":
                raise SystemExit(f"{name}: {path} must come from Forehold.UI.projitems")
            actual.append(path)
        exactly_once(f"{name} UI {kind}", actual, paths)


def check_client(tree, data, refs):
    exactly_once("Client ProjectReference", refs, {project("Application")})
    constants = [data["Properties"]["DefineConstants"]]
    constants.extend(node.text or "" for node in tree.iter("DefineConstants"))
    constants.extend(node.attrib["Condition"] for node in tree.iter() if "Condition" in node.attrib)
    if any(HOST_SYMBOL.search(value) for value in constants):
        raise SystemExit("Client: host symbol in project")
    for item in data["Items"]["Compile"]:
        path = Path(item["FullPath"])
        for line in path.read_text(encoding="utf-8-sig").splitlines():
            directive = re.match(r"\s*#\s*(if|elif|define|undef)\b", line)
            if directive and HOST_SYMBOL.search(line.split("//", 1)[0]):
                raise SystemExit(f"Client: host symbol in {path}: {line.strip()}")


def check_project(name):
    source = project(name)
    tree = xml.parse(source)
    blocked = {project(n).parent for n in (*HOSTS, "Service", "Compose") if n != name}
    if name not in HOSTS:
        blocked.add(SRC / "Forehold.UI")

    # Retain checks on declarations even when their conditions are inactive.
    for node in tree.iter("Import"):
        target = node.attrib["Project"]
        if any(root.name.casefold() in target.casefold() for root in blocked):
            raise SystemExit(f"{name}: forbidden import {target}")
    for node in tree.iter("Compile"):
        target = node.get("Include", "")
        if any(root.name.casefold() in target.casefold() for root in blocked):
            raise SystemExit(f"{name}: forbidden Compile input {target}")

    data = evaluate(source)
    items = data["Items"]
    refs = [Path(i["FullPath"]).resolve() for i in items["ProjectReference"]]
    permitted = {project(d) for d in allowed[name]}
    declared = {(source.parent / node.attrib["Include"].replace("\\", "/")).resolve()
                for node in tree.iter("ProjectReference") if "Include" in node.attrib}
    for path in (declared | set(refs)) - permitted:
        if name in HOSTS:
            raise SystemExit(f"{name}: forbidden ProjectReference input {path}")
        raise SystemExit(f"Forbidden project reference: {source} -> {path}")
    if name in (*HOSTS, "Service", "Compose"):
        exactly_once(f"{name} ProjectReference", refs, permitted)

    for kind, inputs in items.items():
        for item in inputs:
            if kind in ("Reference", "PackageReference"):
                target = item["Identity"] + " " + item.get("HintPath", "")
                if any(root.name.casefold() in target.casefold() for root in blocked):
                    raise SystemExit(f"{name}: forbidden {kind} input {target}")
                if name == "Compose" and "fuju" in target.casefold():
                    raise SystemExit(f"Compose: forbidden {kind} input {target}")
                continue
            path = Path(item["FullPath"]).resolve()
            if not blocked.intersection(path.parents):
                continue
            # Hosts reference the assembly directly, never its sources or via shared UI.
            if kind == "ProjectReference" and path == project("Compose") and Path(item["DefiningProjectFullPath"]) == source:
                continue
            if name == "Service" and kind == "EmbeddedResource" and path.parent == SRC / "Forehold.UI/Strings":
                continue
            raise SystemExit(f"{name}: forbidden {kind} input {path}")

    if name == "Client":
        check_client(tree, data, refs)
    if name in (*HOSTS, "Service"):
        shared_inputs(name, items)


if __name__ == "__main__":
    for module in allowed:
        check_project(module)
