"""Collect notices from the NuGet graphs left by the corresponding publishes."""
import argparse
import json
from pathlib import Path

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]
LINUX = ("linux-x64", "linux-arm64")
DESKTOP = (*LINUX, "osx-arm64", "win-x64")

# Packages without bundled license text. See the upstream revisions in README.md.
LICENSES = {"Google.Protobuf/3.37.1": "protobuf", "YamlDotNet/18.1.2": "YamlDotNet",
            **{f"Grpc.{part}/2.85.0": "grpc-dotnet" for part in ("Core.Api", "Net.Common", "Net.Client")}}


def package_dir(roots, relative):
    for root in roots:
        path = Path(root)
        for part in Path(relative).parts:
            if not path.is_dir():
                break
            child = path / part
            if not child.is_dir():
                child = next((p for p in path.iterdir() if p.name.casefold() == part.casefold()), child)
            path = child
        if path.is_dir():
            return path
    raise FileNotFoundError(f"Missing restored package {relative}")


def package_files(directory, *, runtime=False):
    files = {p.name.strip().casefold(): p for p in directory.iterdir() if p.is_file()}
    licenses = [files[k] for k in ("license", "license.txt", "license.md") if k in files]
    notices = [files[k] for k in sorted(files) if k.startswith("third-party-notices")
               or k in ("notice", "notice.txt", "notice.md")]
    if not (notices if runtime else licenses):
        raise ValueError(f"Missing license or notices in {directory}")
    return licenses + notices


def dependencies(assets, runtimes):
    roots = assets["packageFolders"]
    packages = {}
    for name, item in assets["libraries"].items():
        if item["type"] != "package":
            continue
        package = name.split("/")[0].casefold()
        packages[package] = name, item["path"]
        if name in LICENSES:
            yield name, HERE / "licenses" / LICENSES[name]
        elif name.startswith("Fuju"):
            for path in package_files(package_dir(roots, item["path"])):
                yield name, path
        elif not name.startswith("Microsoft.") and package not in runtimes:
            raise ValueError(f"Review package notices for {name}")

    for framework in assets["project"]["frameworks"].values():
        for download in framework.get("downloadDependencies", []):
            version = download["version"].strip("[]").split(",")[0].strip()
            name = f"{download['name']}/{version}"
            packages.setdefault(download["name"].casefold(), (name, name.lower()))
    for package in runtimes:
        if package not in packages:
            raise ValueError(f"Publish first to restore {package}")
        name, relative = packages[package]
        for path in package_files(package_dir(roots, relative), runtime=True):
            yield name, path


def generate(output, target="desktop", rid=None):
    if target == "desktop":
        rid = rid or "linux-x64"
        projects = {"Desktop": [f"microsoft.netcore.app.runtime.nativeaot.{rid}",
                                f"runtime.{rid}.microsoft.dotnet.ilcompiler"]}
    else:
        if rid and rid not in LINUX:
            raise ValueError(f"Unsupported Web server RID {rid}")
        projects = {"Service": [f"microsoft.{app}.app.runtime.{rid}" for app in ("netcore", "aspnetcore")]
                    if rid else [], "Web": ["microsoft.net.sdk.webassembly.pack"]}

    notices = {}

    def add(name, path):
        text = path.read_text(encoding="utf-8-sig").strip()
        notices.setdefault(text, set()).add(name)

    for project, runtimes in projects.items():
        assets = json.loads((ROOT / f"src/Forehold.{project}/obj/project.assets.json").read_bytes())
        for name, path in dependencies(assets, runtimes):
            add(name, path)
    add("containerd API and Kubernetes CRI definitions", ROOT / "tools/nodes/github.com/containerd/containerd/api/LICENSE")
    add("Forehold connection icons", ROOT / "src/Forehold.UI/Assets/Connections/README.md")
    with output.open("w", encoding="utf-8", newline="\n") as stream:
        for text, names in notices.items():
            print("\n".join(sorted(names)), "=" * 72, text, "", sep="\n", file=stream)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path)
    parser.add_argument("--target", choices=("desktop", "web"), default="desktop")
    parser.add_argument("--rid", choices=DESKTOP)
    args = parser.parse_args()
    generate(args.output, args.target, args.rid)
