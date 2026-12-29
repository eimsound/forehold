#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/../.."
[[ "$(uname -sm)" == "Linux x86_64" ]] || exit 2
exec python3 -B tools/release/package_desktop.py --rid linux-x64 "$@"
