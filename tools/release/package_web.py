"""Publish one Web client, three Service bundles and a portable Docker context."""
import argparse
from pathlib import Path
import shutil
import tempfile

import notices
from packaging_common import ARTIFACTS, archive, legal, publish, version

DEPLOY = ("Dockerfile", "compose.yaml", "entrypoint.sh", "install.sh", "upload.sh", "verify.sh")


def bundle(work, release, rid):
    suffix = f"web-{rid}" if rid else "web"
    stage = work / f"Forehold-{release}-{suffix}"
    server = stage / "server"
    options = ("-r", rid, "--self-contained", "true") if rid else ("--self-contained", "false", "-p:UseAppHost=false")
    publish("Service", release, server, "-p:DebugType=None", *options)
    for path in server.iterdir():
        if path.name == "createdump" or path.suffix == ".pdb" or (
                not rid and not path.name.endswith((".dll", ".deps.json", ".runtimeconfig.json"))):
            if path.is_dir():
                shutil.rmtree(path)
            else:
                path.unlink()
    shutil.copytree(work / "client/wwwroot", stage / "client/wwwroot")
    for name in ("client/wwwroot/index.html", "server/Forehold.Service.dll",
                 "server/Forehold.Service.deps.json", "server/Forehold.Service.runtimeconfig.json"):
        if not (stage / name).stat().st_size:
            raise ValueError(f"Empty {name}")

    (stage / "deploy").mkdir()
    for name in DEPLOY:
        source = notices.ROOT / "deploy/web" / name
        (stage / "deploy" / name).write_bytes(source.read_bytes().replace(b"\r\n", b"\n"))
    shutil.copyfile(stage / "deploy/entrypoint.sh", stage / "entrypoint.sh")
    legal(stage, "web", rid)
    executables = list(stage.rglob("*.sh"))
    if rid:
        executables.append(server / "Forehold.Service")
    archive(stage, executables)
    if not rid:
        context = ARTIFACTS / "web-docker"
        if context.exists():
            shutil.rmtree(context)
        context.mkdir()
        for directory in ("server", "client"):
            shutil.copytree(stage / directory, context / directory)
        for name in ("LICENSE", "THIRD-PARTY-NOTICES.txt"):
            shutil.copyfile(stage / name, context / "server" / name)
        shutil.copyfile(stage / "entrypoint.sh", context / "entrypoint.sh")
        context.chmod(0o755)
        for path in context.rglob("*"):
            path.chmod(0o755 if path.is_dir() or path == context / "entrypoint.sh" else 0o644)


def package(release):
    ARTIFACTS.mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(dir=ARTIFACTS) as temp:
        work = Path(temp)
        publish("Web", release, work / "client", "-p:RunAOTCompilation=false")
        for rid in (None, *notices.LINUX):
            bundle(work, release, rid)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("version", type=version)
    package(parser.parse_args().version)
