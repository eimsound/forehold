#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."

docker=false envtest=false aot=false schemas=false web_fixtures=false
for arg in "$@"; do
    case "$arg" in
        --docker) docker=true ;;
        --envtest) envtest=true ;;
        --aot) aot=true ;;
        --runtime-schema) schemas=true ;;
        --web-fixtures) web_fixtures=true ;;
        *) echo "Unknown option: $arg" >&2; exit 2 ;;
    esac
done
if $envtest; then : "${ENVTEST_ASSETS:?Set ENVTEST_ASSETS to the envtest binary directory}"; fi

python3 - <<'PY'
from pathlib import Path
import xml.etree.ElementTree as xml

members = [Path(p.attrib["Path"].replace("\\", "/")) for p in xml.parse("Forehold.slnx").iter("Project")]
projects = {p for root in ("src", "tests", "tools") for p in Path(root).rglob("*.csproj")
            if not {"bin", "obj"}.intersection(p.parts)}
if sorted(members) != sorted(projects):
    raise SystemExit(f"Check duplicate or missing solution entries: {projects.symmetric_difference(members)}")
PY
python3 -B tools/check_architecture.py
python3 -B tools/test_check_architecture.py

if $schemas; then
    tmp=$(mktemp -d)
    trap 'rm -rf "$tmp"' EXIT
    mkdir -p "$tmp/src/Forehold.Runtime"
    generator="$PWD/tools/runtime/generate.py"
    (cd "$tmp" && /usr/bin/python3 "$generator")
    cmp src/Forehold.Runtime/Wire.g.cs "$tmp/src/Forehold.Runtime/Wire.g.cs"
fi
if $web_fixtures; then
    python3 -I deploy/web/test_deploy.py
    node --test tests/Forehold.Service.Tests/WebPageBrowserTests.mjs
fi

dotnet build Forehold.slnx -c Release
dotnet test Forehold.slnx -c Release --no-build

smoke=(dotnet "$PWD/tools/smoke/bin/Release/net11.0/Forehold.Smoke.dll")
if $aot; then
    dotnet publish tools/smoke -c Release -r linux-x64 -p:PublishAot=true -o artifacts/aot
    smoke=("$PWD/artifacts/aot/Forehold.Smoke")
fi
if $docker; then "${smoke[@]}" docker /run/docker.sock; fi
if $envtest; then python3 tools/envtest/run.py "${smoke[@]}" envtest; fi
