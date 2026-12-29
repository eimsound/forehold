#!/usr/bin/env bash
set -euo pipefail
ip=${1:?LAN IPv4 required}
octet='(0|[1-9][0-9]?|1[0-9]{2}|2[0-4][0-9]|25[0-5])'
[[ "$ip" =~ ^($octet\.){3}$octet$ ]] || { echo "Expected an IPv4 address" >&2; exit 2; }
host=root@$ip
deploy=${BASH_SOURCE[0]%/*}
build=${WEB_BUILD:-artifacts/web}
test -s "$build/client/wwwroot/index.html" && test -s "$build/server/Forehold.Service.dll" || {
  echo "Expected published Linux service and Web client in WEB_BUILD" >&2
  exit 1
}

# Stage only the published files and entrypoint. Do not change WEB_BUILD.
stage=$(mktemp -d)
trap 'rm -rf "$stage"' EXIT
mkdir "$stage/client" "$stage/server"
# The framework-dependent service runs via dotnet. A reused publish directory
# can contain unrelated executables left by a previous build.
shopt -s nullglob
cp "$build/server/"*.dll "$build/server/"*.deps.json "$build/server/"*.runtimeconfig.json "$stage/server/"
cp -R "$build/client/wwwroot" "$stage/client/wwwroot"
if [[ -f "$build/server/libcoreclr.so" ]]; then
  cp "$build/server/"*.so "$stage/server/"
fi
for notice in LICENSE THIRD-PARTY-NOTICES.txt; do
  if [[ -f "$build/$notice" ]]; then cp "$build/$notice" "$stage/server/"; fi
done
cp "$deploy/entrypoint.sh" "$stage/"
chmod -R a+rX "$stage/server" "$stage/client" "$stage/entrypoint.sh"
docker build -f "$deploy/Dockerfile" -t forehold-web:local "$stage"
docker save forehold-web:local | ssh "$host" docker load
ssh "$host" 'install -d -m700 /opt/forehold-web'
scp "$deploy"/{compose.yaml,install.sh,verify.sh} "$host":/opt/forehold-web/
# shellcheck disable=SC2029
ssh "$host" sh /opt/forehold-web/install.sh "$ip"
