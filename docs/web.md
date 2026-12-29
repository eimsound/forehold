# Forehold Web

Use the desktop interface in a recent browser with WebAssembly and either WebGL 2 or WebGPU. The self-hosted service connects to engines and Kubernetes on your behalf. Only Web requires a Forehold password.

## Sign in and connect

1. Open the HTTPS address from your administrator on a trusted network. For a self-signed certificate, compare its SHA-256 fingerprint with the administrator's copy over a trusted channel. Stop if they differ. If the browser blocks the certificate, ask for a trusted one.
2. Sign in with the single deployment password. **The login provides the service account’s full access.**
3. Add or select a connection, check the server-side endpoint and choose **Connect**. Reads, writes, streams and terminals are available as supported by the target. Disabled controls explain missing tools, permissions or state.
4. **Settings → General → Confirm changes** is on by default. Confirmation binds to the session generation and full target ID or UID. Turning it off removes the extra prompt.

**Your login expires seven days after sign-in or the last successful renewal.** After a 15-minute cooldown, the next successful login check or workspace POST rotates the browser cookie and renews your login. WebSocket traffic alone, failed HTTP requests and requests during the cooldown leave the expiry unchanged.

Browser tabs share the login. Each page has its own workspaces and unsaved edits. Reloading starts fresh. By default, a workspace expires after five minutes of inactivity. Requests to a connected service, terminal input and terminal resizing count as activity. Reading output and searching a snapshot locally do not. After a disconnect, verify the target and reconnect.

Save your work across tabs before choosing **Sign out**. This ends the shared browser login. If sign-out fails, retry until confirmed. Closing a tab alone leaves the login available. Changing the server password and restarting revokes existing logins.

The interface follows the browser language and falls back to English. Choose English or Simplified Chinese in **Settings**. Changes apply immediately across this page.

## Workspace tabs

Right-click a connection in the left rail and choose **Open separately** to keep the current workspace running. Use **+** beside command search to open the same profile again. A page holds up to **six workspaces**. Each starts disconnected. Switching from a connected cluster to another cluster opens or reuses its workspace. Other direct profile changes replace the current session and clear its dock.

- Click a numbered tab or press **Ctrl+Page Up** or **Ctrl+Page Down** if the browser allows it. Check the active target before acting. Each workspace keeps its history, filters, tasks, dock and forwards. Live logs can keep collecting out of sight. After 30 seconds away, Forehold pauses that workspace’s Kubernetes watch. Returning resumes it from the last applied version. Restart metrics sampling manually when you return.
- Each dock holds **eight tabs** shared by logs and terminals. Each workspace can have **four Web streams**, including pending connections and the active Kubernetes list watch. A project with four live replicas uses all four. Collapsing the dock keeps sessions open. Close unused tabs to release them.
- Finish saves and check running forwards before closing a workspace. Use **×** on its tab or in the status bar for the last workspace. **Cancel** keeps the forwards running. **Stop and continue** asks the owners to stop the listed forwards. Check the owning workspace if a stop is unconfirmed.

In **Settings → Connections**, edit a Kubernetes connection to set an [alias and avatar](avatars.md). Choose **Automatic**, a built-in icon or a local image. The picture stays on your device. Changes apply across this page until reload or sign-out. Changing an alias or avatar keeps sessions and forwards active. Check the underlying endpoint and identity before making changes.

## Containers and images

Browse containers, projects, images, volumes, networks and native Podman pods. Check **Inspect** for raw JSON and mount sources. **Env** displays `KEY=VALUE`. Treat logs, snapshots and screenshots as sensitive. A controller can reverse changes to managed containers. Refresh after an uncertain result before acting again.

## Logs and terminals

Select a running container and press **L** for [logs](logs.md) or **S** for a terminal. **Follow** controls scrolling and **Live…** collects new output. [Web streams](web-streams.md) use same-origin WSS.

## Compose projects

[Edit YAML](desktop-editor.md) works on the service host. Check the ordered files, environment files, profiles and CLI. Save, validation, replica actions and [deployment](compose-actions.md) are separate operations.

## Kubernetes

Connect using a service-side kubeconfig. Choose a namespace and inspect [live lists](watch.md), [YAML](cluster-manifests.md) or [Pod logs and terminals](pod-streams.md). Secret data starts collapsed. Reveal it only when needed. A forward listens on service loopback. Use its authenticated `/workspace/forward/{tab}/{handle}/` link and stop it when done.

## Node diagnostics

Choose a [node connection](nodes.md) and check the API, path and namespace as seen by the service.

## Release bundles

For browser access choose a package with `web` in the name. For local use, see [Desktop](desktop.md#connect) for `Forehold.exe`, `Forehold.app`, the Linux `.AppImage` and the Linux archive with `forehold` and `forehold.desktop`.

Download the Web archive and matching checksum from [GitHub Releases](https://github.com/eimsound/forehold/releases). Verify the archive and extract it in an empty directory. For example, on Linux with Bash use the following commands.

```bash
name=Forehold-0.1.0-preview.2-web
sha256sum -c "$name.tar.gz.sha256" && tar -xzf "$name.tar.gz" && cd "$name"
WEB_BUILD="$(pwd -P)"
```

| Suffix | Run after setting the [HTTPS, password and storage variables](service.md#manual-web-hosting) |
| --- | --- |
| `web` | Install ASP.NET Core 11 and run `dotnet ./server/Forehold.Service.dll`. |
| `web-linux-x64` or `web-linux-arm64` | On matching glibc Linux run `./server/Forehold.Service`. The runtime is included. |

In either case set `FOREHOLD_WEBROOT="$WEB_BUILD/client/wwwroot"`. Keep credentials, TLS keys and persistent data outside the extracted directory.

## Deploy with Docker

The supplied installer publishes `https://<LAN-IP>:8443/` on a trusted Linux host. The login can control Docker through the mounted socket. Restrict network and host access before installation.

For Linux amd64 and arm64 the published image is `ghcr.io/eimsound/forehold-web:0.1.0-preview.2`. Use a host with rootful Docker Engine at `/run/docker.sock` (API support in the 1.41–1.47 range), `docker compose`, OpenSSL with `-addext` and Python 3. Reserve `/opt/forehold-web` for this deployment.

To install the published image, run these commands as root on that host from the extracted bundle. The local tag matches the supplied Compose file.

```bash
image=ghcr.io/eimsound/forehold-web:0.1.0-preview.2
docker pull "$image" &&
docker tag "$image" forehold-web:local &&
install -d -m 700 /opt/forehold-web &&
cp deploy/{compose.yaml,install.sh,verify.sh} /opt/forehold-web/ &&
read -rp 'Target LAN IPv4 address ' ip &&
sh /opt/forehold-web/install.sh "$ip"
```

Alternatively, build from the extracted portable bundle with `docker build -f deploy/Dockerfile -t forehold-web:local .`. To build and transfer in one step, use a Linux machine of the same architecture as the target, with Docker, Bash, `ssh`, `scp` and verified root SSH access.

```bash
read -rp 'Target LAN IPv4 address ' ip &&
WEB_BUILD="$(pwd -P)" bash deploy/upload.sh "$ip"
```

To build from source instead, install the .NET 11 SDK and run these commands from the repository root.

```bash
dotnet workload install wasm-tools &&
WEB_BUILD="$(mktemp -d)" &&
dotnet publish src/Forehold.Service -c Release -o "$WEB_BUILD/server" &&
dotnet publish src/Forehold.Web -c Release -p:RunAOTCompilation=false -o "$WEB_BUILD/client" &&
read -rp 'Target LAN IPv4 address ' ip &&
WEB_BUILD="$WEB_BUILD" bash deploy/web/upload.sh "$ip"
```

The upload script transfers the image. Both installation paths recreate the service and verify HTTPS, login, workspace profiles and logout. The installer prints the certificate fingerprint. The checks leave engines and clusters untouched.

When both certificate files are absent, the installer generates a one-year self-signed certificate for the supplied IP. If it expires or the address changes, replace both `config/server.crt` and `config/server.key` before rerunning the installer.

The installer generates a password in the root-only file `/opt/forehold-web/password` unless you provision it first. Use mode `0600` and a strong single-line UTF-8 password of at most 4,096 bytes. The installer copies it to `config/password` for the service account. Retrieve the password only in a private terminal without recording the output.

```bash
ssh "root@$ip" 'cat /opt/forehold-web/password'
```

### Upgrades and password changes

- Repeating the upload preserves the password, certificate, profile and login data. It replaces `compose.yaml`, helper scripts and `.env`. Keep custom mounts and settings in a separately managed deployment.
- To change the password, replace `password` securely as root with mode `0600`. In the same root shell, set `ip` to the target LAN address and run `sh install.sh "$ip"` from `/opt/forehold-web`. This updates the service copy in `config/password` and recreates the service. Editing the file alone leaves the running password unchanged.
- To stop the service and keep its configuration, run `docker compose -f compose.yaml -p forehold-web down` in that directory.

See [service configuration](service.md) for manual hosting, password options, Podman sockets, Kubernetes contexts and Compose files.
