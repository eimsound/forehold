"""Release inputs and reproducible archive metadata for identical published files."""
import argparse
import gzip
import hashlib
from pathlib import Path
import re
import shutil
import stat
import subprocess
import tarfile
import zipfile

import notices

ARTIFACTS = notices.ROOT / "artifacts"
OUTPUT = ARTIFACTS / "release"


def version(value):
    if re.fullmatch(r"(?:0|[1-9][0-9]*)(?:\.(?:0|[1-9][0-9]*)){2}(?:-[0-9A-Za-z.-]+)?", value):
        identifiers = value.partition("-")[2].split(".") if "-" in value else []
        if all(i and not (i.isdigit() and len(i) > 1 and i.startswith("0")) for i in identifiers):
            return value
    raise argparse.ArgumentTypeError("Expected X.Y.Z or X.Y.Z-prerelease without a v prefix")


def publish(project, release, directory, *options):
    subprocess.run(["dotnet", "publish", f"src/Forehold.{project}", "-c", "Release",
                    f"-p:Version={release}", "-o", directory, *options], cwd=notices.ROOT, check=True)


def legal(stage, target, rid):
    shutil.copyfile(notices.ROOT / "LICENSE", stage / "LICENSE")
    notices.generate(stage / "THIRD-PARTY-NOTICES.txt", target, rid)


def digest(stream):
    sha = hashlib.sha256()
    for block in iter(lambda: stream.read(1024 * 1024), b""):
        sha.update(block)
    return sha.hexdigest()


def archive(stage, executables, *, windows=False):
    files = {p.relative_to(stage.parent).as_posix(): p for p in sorted(stage.rglob("*")) if p.is_file()}
    if not set(executables).issubset(files.values()):
        raise ValueError(f"Missing executable in {stage}")
    modes = {name: 0o755 if p in executables else 0o644 for name, p in files.items()}
    path = stage.parent / (stage.name + (".zip" if windows else ".tar.gz"))
    if windows:
        with zipfile.ZipFile(path, "w") as out:
            for name, file in files.items():
                info = zipfile.ZipInfo(name)
                info.create_system = 3
                info.external_attr = (stat.S_IFREG | modes[name]) << 16
                info.compress_type = zipfile.ZIP_DEFLATED
                with file.open("rb") as source, out.open(info, "w") as dest:
                    shutil.copyfileobj(source, dest)
    else:
        with path.open("wb") as raw, gzip.GzipFile("", "wb", fileobj=raw, mtime=0, compresslevel=6) as gz, \
                tarfile.open(fileobj=gz, mode="w") as out:
            for name, file in files.items():
                info = tarfile.TarInfo(name)
                info.mode = modes[name]
                info.size = file.stat().st_size
                with file.open("rb") as source:
                    out.addfile(info, source)

    # Re-read every entry before promoting either output to the release directory.
    with (zipfile.ZipFile(path) if windows else tarfile.open(path, "r:gz")) as packed:
        entries = packed.infolist() if windows else packed
        seen = []
        for entry in entries:
            name = entry.filename if windows else entry.name
            mode = stat.S_IMODE(entry.external_attr >> 16) if windows else entry.mode
            with files[name].open("rb") as original, (packed.open(entry) if windows else packed.extractfile(entry)) as copy:
                if mode != modes[name] or digest(original) != digest(copy):
                    raise ValueError(f"Archive verification failed for {name}")
            seen.append(name)
        if seen != list(files):
            raise ValueError(f"Unexpected contents in {path}")

    promote(path)


def promote(path):
    checksum = path.with_name(path.name + ".sha256")
    with path.open("rb") as stream:
        checksum.write_bytes(f"{digest(stream)}  {path.name}\n".encode())
    OUTPUT.mkdir(parents=True, exist_ok=True)
    archive_path = path.replace(OUTPUT / path.name)
    checksum_path = checksum.replace(OUTPUT / checksum.name)
    with archive_path.open("rb") as stream:
        if checksum_path.read_bytes() != f"{digest(stream)}  {path.name}\n".encode():
            raise ValueError(f"Checksum mismatch for {path.name}")
    print(f"Verified {archive_path}", flush=True)
