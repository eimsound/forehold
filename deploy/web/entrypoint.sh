#!/bin/sh
set -eu

export FOREHOLD_WEBROOT="${FOREHOLD_WEBROOT:-/site}"
export FOREHOLD_AUTH_DIR="${FOREHOLD_AUTH_DIR:-/auth}"
export FOREHOLD_DATA_DIR="${FOREHOLD_DATA_DIR:-/data}"

use_file=yes
for arg do
  case "$arg" in --password|--password=*) use_file=no ;; esac
done
if [ "$use_file" = yes ] && [ -z "${FOREHOLD_PASSWORD+x}" ]; then
  FOREHOLD_PASSWORD=$(cat /config/password)
  test -n "$FOREHOLD_PASSWORD"
  export FOREHOLD_PASSWORD
fi
exec dotnet Forehold.Service.dll "$@"
