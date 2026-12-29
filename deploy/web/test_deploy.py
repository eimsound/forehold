"""Run with python3 -I deploy/web/test_deploy.py. No engine or remote host needed."""
import json
import ssl
import subprocess
import sys
import tempfile
import threading
import unittest
import uuid
from http.server import BaseHTTPRequestHandler, HTTPServer
from pathlib import Path

WEB = Path(__file__).resolve().parent
IP = "127.0.0.1"


class Deploy(unittest.TestCase):
    def setUp(self):
        scratch = WEB.parents[1] / "artifacts"
        scratch.mkdir(exist_ok=True)
        temp = tempfile.TemporaryDirectory(dir=scratch)
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.bin = self.root / "bin"
        self.bin.mkdir()
        # Allowlist tools so no host Docker, SSH, Go or dotnet can run.
        for name in "cat chmod cp mkdir mktemp mv rm".split():
            (self.bin / name).symlink_to("/usr/bin/" + name)
        (self.bin / "python3").symlink_to(sys.executable)
        (self.root / "config").mkdir()

    def stub(self, name, script):
        path = self.bin / name
        path.write_text("#!/bin/sh\nset -eu\n" + script + "\n")
        path.chmod(0o700)

    def script(self, name, *args, success=True, **env):
        script = (WEB / name).read_text().replace("cd /opt/forehold-web", "cd .")
        if name == "entrypoint.sh":
            script = script.replace("/config/password", "config/password")
        if name == "verify.sh":
            script = script.replace(":8443", f":{self.server.server_port}")
        command = ["/bin/sh", "-s", "--"]
        if name == "upload.sh":
            command = ["/bin/bash", "deploy/upload.sh"]
        result = subprocess.run([*command, *args], input=script, cwd=self.root,
                                env={"PATH": str(self.bin), "TMPDIR": str(self.root), **env},
                                text=True, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=10)
        for marker in ("Traceback", "fixture-password", "fixture-cookie"):
            self.assertTrue(marker not in result.stdout, "unexpected traceback or credential output")
        self.assertEqual(success, result.returncode == 0, result.stdout)
        return result.stdout

    def test_entrypoint(self):
        self.stub("dotnet", """
test "$1" = Forehold.Service.dll
test "$FOREHOLD_WEBROOT" = /site
test "$FOREHOLD_AUTH_DIR" = /auth
test "$FOREHOLD_DATA_DIR" = /data
if [ "$#" = 1 ]; then test "$FOREHOLD_PASSWORD" = "$EXPECTED"
else test -z "${FOREHOLD_PASSWORD+x}"; test "$2" = --password=argument
fi""")
        self.script("entrypoint.sh", success=False)
        self.script("entrypoint.sh", "--password=argument")
        self.script("entrypoint.sh", FOREHOLD_PASSWORD="env", EXPECTED="env")
        (self.root / "config/password").write_text("fixture-password\n")
        self.script("entrypoint.sh", EXPECTED="fixture-password", FOREHOLD_WEBROOT="")

    def test_upload(self):
        (self.root / "deploy").symlink_to(WEB)
        server = self.root / "server"
        site = self.root / "client/wwwroot"
        server.mkdir()
        site.mkdir(parents=True)
        for path in [site / "index.html", server / "Forehold.Service.dll"]:
            path.write_text("published")
        for name in ("Forehold.Service.runtimeconfig.json", "Forehold.Service.deps.json", "Forehold.Compose.dll",
                     "forehold-worker", "forehold-supervisor"):
            (server / name).write_text("fixture")
        self.stub("ssh", ":")
        self.stub("scp", ":")
        self.stub("docker", """
if [ "$1" = build ]; then
    for stage do :; done
    test "$3" = deploy/Dockerfile
    test -s "$stage/server/Forehold.Service.dll"
    if [ -n "${CHECK_NATIVE:-}" ]; then test -s "$stage/server/libcoreclr.so"; fi
    test -s "$stage/server/Forehold.Compose.dll"
    test -s "$stage/server/Forehold.Service.runtimeconfig.json"
    test -s "$stage/server/Forehold.Service.deps.json"
    test ! -e "$stage/server/forehold-worker"
    test ! -e "$stage/server/forehold-supervisor"
    test -s "$stage/client/wwwroot/index.html"
    test -s "$stage/entrypoint.sh"
    test ! -e "$stage/config"
    test ! -e "$stage/client/private"
fi""")
        (self.root / "client/private").touch()
        self.script("upload.sh", IP, WEB_BUILD=str(self.root))
        (server / "libcoreclr.so").write_text("native")
        self.script("upload.sh", IP, WEB_BUILD=str(self.root), CHECK_NATIVE="1")
        (site / "index.html").unlink()
        self.script("upload.sh", IP, success=False, WEB_BUILD=str(self.root))

    def test_install(self):
        self.stub("stat", "echo 42")
        self.stub("install", 'if [ "$1" != -d ]; then cp password config/password.new; else echo "$*" >> dirs; fi')
        self.stub("chown", ":")
        self.stub("openssl", """
if [ "$1" = rand ]; then echo fixture-password; fi
if [ "$1" = req ]; then echo key > config/server.key; echo crt > config/server.crt; fi""")
        self.stub("docker", 'test "$*" = "compose -f compose.yaml -p forehold-web up -d --no-deps --force-recreate web"')
        (self.bin / "sh").symlink_to("/bin/sh")
        (self.root / "verify.sh").write_text("echo verified\n")
        self.assertIn("verified", self.script("install.sh", IP))
        self.assertIn("0700 -o 1654 -g 1654 auth data", (self.root / "dirs").read_text())
        self.assertFalse((self.root / "config/policy.json").exists())
        password = self.root / "password"
        self.assertEqual(password.stat().st_mode & 0o777, 0o600)
        self.assertEqual(password.read_text(), "fixture-password\n")
        password.write_text("custom\n")
        crt = self.root / "config/server.crt"
        crt.write_text("existing")
        self.script("install.sh", IP)
        self.assertEqual((self.root / "config/password").read_text(), "custom\n")
        self.script("install.sh", IP, "--rotate-password")
        self.assertEqual((self.root / "config/password").read_text(), "fixture-password\n")
        self.assertEqual(crt.read_text(), "existing")
        (self.root / "config/server.key").unlink()
        self.script("install.sh", IP, success=False)
        self.assertEqual(crt.read_text(), "existing")

    def test_verify_workspace(self):
        subprocess.run(["/usr/bin/openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes",
                        "-days", "1", "-subj", "/CN=fixture", "-addext", f"subjectAltName=IP:{IP}",
                        "-keyout", "config/server.key", "-out", "config/server.crt"],
                       cwd=self.root, check=True, stderr=subprocess.DEVNULL)
        tls = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        tls.load_cert_chain(self.root / "config/server.crt", self.root / "config/server.key")
        (self.root / "password").write_text("fixture-password\n")
        rows = [{"key": "test", "kind": "docker"}]
        calls = []

        class Handler(BaseHTTPRequestHandler):
            def log_message(self, *args):
                pass

            def do_GET(self):
                self.send_response(200 if self.path == "/" else 404)
                self.end_headers()
                self.wfile.write(b"site")

            def do_POST(self):
                calls.append(self.path)
                headers = self.headers
                body = json.loads(self.rfile.read(int(headers["Content-Length"])))
                login = self.path == "/auth/login"
                workspace = self.path == "/workspace/profiles"
                tab = headers.get("X-Forehold-Tab", "")
                cookie = "__Host-Forehold=fixture-cookie"
                if (headers["Origin"] != "https://" + headers["Host"] or headers["X-Forehold-Web"] != "1"
                        or headers["Content-Type"] != "application/json"
                        or body != ({"password": "fixture-password"} if login else {})
                        or (workspace and (len(tab) != 36 or str(uuid.UUID(tab)) != tab))):
                    self.send_error(400)
                    return
                self.send_response(200 if login or headers["Cookie"] == cookie else 401)
                if login or self.path == "/auth/logout":
                    self.send_header("Set-Cookie", cookie + "; Path=/; Secure; HttpOnly" +
                                     ("" if login else "; Max-Age=0"))
                self.end_headers()
                self.wfile.write(json.dumps({"profiles": rows} if workspace else {}).encode())

        with HTTPServer((IP, 0), Handler) as self.server:
            self.server.socket = tls.wrap_socket(self.server.socket, server_side=True)
            thread = threading.Thread(target=self.server.serve_forever, daemon=True)
            thread.start()
            try:
                self.script("verify.sh", IP)
                self.assertEqual(calls, ["/auth/session", "/auth/login", "/auth/session",
                                         "/workspace/profiles", "/auth/logout", "/auth/session"])

                rows.clear()
                self.script("verify.sh", IP)
                rows.append({})
                self.assertIn("Invalid workspace profiles", self.script("verify.sh", IP, success=False))
                self.assertEqual(calls[-1], "/auth/logout")
            finally:
                self.server.shutdown()
                thread.join()


if __name__ == "__main__":
    unittest.main()
