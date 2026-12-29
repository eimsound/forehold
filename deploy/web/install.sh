#!/bin/sh
set -eu
umask 077
cd /opt/forehold-web
ip=${1:?LAN IPv4 required}
socket_group=$(stat -c %g /run/docker.sock)
install -d -m 0750 -o root -g 1654 config
install -d -m 0700 -o 1654 -g 1654 auth data

python3 -I - "$ip" <<'PY'
import ipaddress
import sys
from pathlib import Path

ipaddress.IPv4Address(sys.argv[1])
password_file = Path("password")
password = password_file.read_bytes().rstrip(b"\n") if password_file.exists() else None
if password is not None and (not password or b"\0" in password):
    sys.exit("Invalid password file")

PY

if [ ! -e password ] || [ "${2:-}" = --rotate-password ]; then
  openssl rand -hex 24 >password.new
  mv password.new password
fi
test -s password
chown root:root password
chmod 0600 password
install -m 0640 -o root -g 1654 password config/password.new
mv config/password.new config/password

if [ ! -e config/server.crt ] && [ ! -e config/server.key ]; then
  openssl req -x509 -newkey rsa:3072 -nodes -days 365 -subj "/CN=$ip" -addext "subjectAltName=IP:$ip" \
    -keyout config/server.key -out config/server.crt
fi
test -s config/server.crt && test -s config/server.key || {
  echo "Expected a complete TLS certificate and key pair" >&2
  exit 1
}
chown root:1654 config/server.crt config/server.key
chmod 0640 config/server.crt config/server.key
printf 'LAN_IP=%s\nSOCKET_GROUP=%s\n' "$ip" "$socket_group" >.env
docker compose -f compose.yaml -p forehold-web up -d --no-deps --force-recreate web
sh verify.sh "$ip"
openssl x509 -in config/server.crt -noout -fingerprint -sha256
