#!/bin/sh
set -eu
cd /opt/forehold-web
python3 -I - "${1:?LAN IPv4 required}" <<'PY'
import ipaddress
import json
import ssl
import sys
import time
import uuid
from http.cookiejar import CookieJar
from http.client import HTTPException
from pathlib import Path
from urllib.error import HTTPError, URLError
from urllib.request import (HTTPRedirectHandler, HTTPCookieProcessor, HTTPSHandler,
                            ProxyHandler, Request, build_opener)


class NoRedirect(HTTPRedirectHandler):
    def redirect_request(self, *args):
        return None


origin = "https://%s:8443" % ipaddress.IPv4Address(sys.argv[1])
tls = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
tls.load_verify_locations(cafile="config/server.crt")
# Keep the password and cookies in memory. Never follow a redirect, use a
# configured proxy, or report a response body, header or exception string.
client = build_opener(ProxyHandler({}), NoRedirect(), HTTPSHandler(context=tls),
                      HTTPCookieProcessor(CookieJar()))


def post(path, body=None, expected=(200,), tab=False):
    headers = {"Origin": origin, "X-Forehold-Web": "1", "Content-Type": "application/json"}
    if tab:
        headers["X-Forehold-Tab"] = str(uuid.uuid4())
    request = Request(origin + path, json.dumps(body or {}).encode(), headers)
    try:
        response = client.open(request, timeout=10)
    except HTTPError as error:
        response = error
    with response:
        if response.status not in expected:
            sys.exit("%s returned HTTP %d" % (path, response.status))
        if tab:
            return json.load(response)


def verify():
    # Wait for Kestrel without retrying a credential submission.
    deadline = time.monotonic() + 30
    while True:
        try:
            with client.open(origin + "/", timeout=3) as response:
                if response.status != 200 or not response.read(1):
                    sys.exit("Web root unavailable")
            break
        except (URLError, HTTPException, OSError):
            if time.monotonic() >= deadline:
                sys.exit("HTTPS startup check failed. Check service and certificate.")
            time.sleep(1)

    post("/auth/session", expected=(401,))
    password = Path("password").read_bytes().rstrip(b"\n").decode()
    post("/auth/login", {"password": password}, expected=(200, 204))
    try:
        post("/auth/session")
        profiles = post("/workspace/profiles", tab=True)["profiles"]
        if not isinstance(profiles, list) or any(not isinstance(p, dict) or not p.get("key")
                                                 or not p.get("kind") for p in profiles):
            sys.exit("Invalid workspace profiles")
    finally:
        post("/auth/logout", expected=(200, 204))
    post("/auth/session", expected=(401,))


try:
    verify()
except Exception:
    sys.exit("Web verification failed. Check TLS, authentication and workspace profiles.")
print("HTTPS, browser login, workspace profiles and logout verified")
PY
