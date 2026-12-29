"""Disposable Linux control plane. See .agents/docs/development/envtest.md."""
import json
import os
from pathlib import Path
import signal
import socket
import subprocess as sp
import sys
import tempfile
import time
from contextlib import ExitStack

assets = Path(os.environ["ENVTEST_ASSETS"]).resolve(strict=True)
namespace = "forehold"
admin, limited = "Forehold-Admin", "Forehold-Limited"
loopback = "127.0.0.1"


def stop(process):
    try:
        os.killpg(process.pid, signal.SIGTERM)
        process.wait(timeout=5)
    except sp.TimeoutExpired:
        pass
    except ProcessLookupError:
        return
    finally:
        try:
            os.killpg(process.pid, signal.SIGKILL)
        except ProcessLookupError:
            pass
        process.wait()


def interrupt(number, frame):
    raise SystemExit(128 + number)


def run(root, stack, command):
    config = root / "config"
    env = dict(HOME=str(root), TMPDIR=str(root), KUBECONFIG=str(config),
               PATH=os.defpath, NO_PROXY=loopback, OPENSSL_CONF="/dev/null")

    def check(*args, data=None):
        return sp.check_output(args, cwd=root, env=env, text=True, input=data).strip()

    def start(args, **kwargs):
        # Defer cancellation until the child has a registered cleanup callback.
        pending = []
        for sig in signals:
            signal.signal(sig, lambda number, frame: pending.append(number))
        try:
            process = sp.Popen(args, start_new_session=True, **kwargs)
            stack.callback(stop, process)
        finally:
            for sig in signals:
                signal.signal(sig, interrupt)
        if pending:
            raise SystemExit(128 + pending[0])
        return process

    if not check(assets / "kube-apiserver", "--version").startswith("Kubernetes v1.38."):
        raise SystemExit("Expected Kubernetes 1.38")

    with ExitStack() as sockets:
        ports = []
        for _ in range(3):
            sock = sockets.enter_context(socket.socket())
            sock.bind((loopback, 0))
            ports.append(sock.getsockname()[1])
    client, peer = [f"https://{loopback}:{port}" for port in ports[:2]]
    server = f"https://{loopback}:{ports[2]}"

    def openssl(*args):
        check("openssl", *args)

    for ca in ("ca", "storage-ca"):
        openssl("req", "-new", "-x509", "-newkey", "ec", "-pkeyopt", "ec_paramgen_curve:P-256",
                "-nodes", "-keyout", ca+".key", "-out", ca+".crt", "-days", "1",
                "-subj", "/CN="+ca, "-addext", "basicConstraints=critical,CA:TRUE")
    for name, subject, extension in [
        ("storage", "/CN=storage", f"subjectAltName=IP:{loopback}"),
        ("server", "/CN=localhost", f"subjectAltName=IP:{loopback},DNS:localhost"),
        (admin, f"/CN={admin}/O=system:masters", "extendedKeyUsage=clientAuth"),
        (limited, f"/CN={limited}", "extendedKeyUsage=clientAuth"),
    ]:
        openssl("req", "-new", "-newkey", "ec", "-pkeyopt", "ec_paramgen_curve:P-256",
                "-nodes", "-keyout", name+".key", "-out", "request", "-subj", subject)
        (root / "extensions").write_text(extension+"\n")
        ca = "storage-ca" if name == "storage" else "ca"
        openssl("x509", "-req", "-in", "request", "-CA", ca+".crt", "-CAkey", ca+".key",
                "-days", "1", "-out", name+".crt", "-extfile", "extensions")
    openssl("genrsa", "-out", "sa.key", "2048")

    def kubectl(*args, context=admin, data=None):
        return check(assets / "kubectl", "--kubeconfig", config, "--context", context,
                     "--request-timeout=5s", *args, data=data)

    kubectl("config", "set-cluster", "local", "--server="+server,
            "--certificate-authority=ca.crt", "--embed-certs")
    for name in (admin, limited):
        kubectl("config", "set-credentials", name, "--client-certificate="+name+".crt",
                "--client-key="+name+".key", "--embed-certs")
        kubectl("config", "set-context", name, "--cluster=local", "--user="+name,
                "--namespace="+namespace)
    kubectl("config", "use-context", limited)

    def daemon(binary, *flags):
        log = stack.enter_context((root / binary).open("w"))
        return start([assets / binary, *flags], cwd=root, env=env, stdout=log, stderr=sp.STDOUT)

    etcd = daemon("etcd", "--cert-file=storage.crt", "--key-file=storage.key",
                  "--trusted-ca-file=storage-ca.crt", "--client-cert-auth",
                  "--peer-cert-file=storage.crt", "--peer-key-file=storage.key",
                  "--peer-trusted-ca-file=storage-ca.crt", "--peer-client-cert-auth",
                  "--listen-client-urls="+client, "--advertise-client-urls="+client,
                  "--listen-peer-urls="+peer, "--initial-advertise-peer-urls="+peer,
                  "--initial-cluster=default="+peer, "--data-dir=data")
    api = daemon("kube-apiserver", "--endpoint-reconciler-type=none", "--etcd-servers="+client,
                 "--etcd-cafile=storage-ca.crt", "--etcd-certfile=storage.crt", "--etcd-keyfile=storage.key",
                 "--bind-address="+loopback,
                 "--advertise-address="+loopback, f"--secure-port={ports[2]}",
                 "--tls-cert-file=server.crt", "--tls-private-key-file=server.key",
                 "--client-ca-file=ca.crt", "--authorization-mode=RBAC", "--anonymous-auth=false",
                 "--service-cluster-ip-range=10.0.0.0/24", "--service-account-key-file=sa.key",
                 "--service-account-signing-key-file=sa.key", "--service-account-issuer="+server,
                 "--disable-admission-plugins=ServiceAccount", "--cert-dir="+str(root))
    for _ in range(120):
        if api.poll() is not None or etcd.poll() is not None:
            break
        try:
            if sp.check_output([assets / "kubectl", "--kubeconfig", config, "--context", admin,
                                "--request-timeout=1s", "get", "--raw=/readyz"],
                               env=env, stderr=sp.DEVNULL).strip() == b"ok":
                break
        except sp.CalledProcessError:
            pass
        time.sleep(.25)
    else:
        raise SystemExit("Control plane readiness timed out")
    if api.poll() is not None or etcd.poll() is not None:
        for binary in ("etcd", "kube-apiserver"):
            print((root / binary).read_text()[-1200:], file=sys.stderr)
        raise SystemExit("Control plane exited")

    kubectl("create", "namespace", namespace)
    kubectl("create", "-f", Path(__file__).resolve().with_name("fixtures.yaml"))
    kubectl("wait", "--for=condition=Established", "crd/widgets.forehold.test")
    kubectl("create", "--raw=/apis/forehold.test/v1/namespaces/forehold/widgets", "-f", "-",
            data=json.dumps(dict(apiVersion="forehold.test/v1", kind="Widget",
                                 metadata=dict(name="sample"), spec=dict(color="blue"))))
    smoke(kubectl)
    if command:
        caller = {k: v for k, v in os.environ.items() if not k.startswith("KUBE")}
        caller.update(HOME=str(root), KUBECONFIG=str(config), FOREHOLD_KUBECONFIG=str(config),
                      FOREHOLD_ADMIN_CONTEXT=admin, FOREHOLD_LIMITED_CONTEXT=limited,
                      FOREHOLD_NAMESPACE=namespace, NO_PROXY=loopback, no_proxy=loopback)
        return start(command, env=caller).wait()


def smoke(kubectl):
    def user(*args, **kwargs):
        return kubectl(*args, context=limited, **kwargs)

    for resource in ("deployment/web", "service/web", "pod/web", "hpa/managed",
                     "widgets.forehold.test/sample"):
        user("get", resource)
    user("get", "hpa")
    user("auth", "can-i", "update", "deployments", "--subresource=scale")
    try:
        user("auth", "can-i", "list", "namespaces")
    except sp.CalledProcessError as error:
        if error.returncode != 1 or error.output.strip() != "no":
            raise
    else:
        raise SystemExit("Unexpected namespace list permission")
    path = f"/apis/apps/v1/namespaces/{namespace}/deployments/web/scale"
    scale = json.loads(user("get", "--raw="+path))
    scale["spec"]["replicas"] = 3
    preview = user("replace", "--raw="+path+"?dryRun=All", "-f", "-", data=json.dumps(scale))
    if (json.loads(preview)["spec"]["replicas"] != 3 or
            json.loads(user("get", "--raw="+path))["spec"]["replicas"] != 1):
        raise SystemExit("Scale dry-run failed")
    print("Forehold envtest smoke passed", flush=True)


if __name__ == "__main__":
    os.umask(0o077)
    signals = (signal.SIGINT, signal.SIGTERM, signal.SIGHUP)
    for sig in signals:
        signal.signal(sig, interrupt)
    with tempfile.TemporaryDirectory(prefix="forehold-") as directory, ExitStack() as stack:
        try:
            sys.exit(run(Path(directory), stack, sys.argv[1:]))
        finally:
            for sig in signals:
                signal.signal(sig, signal.SIG_IGN)
