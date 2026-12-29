# Forehold service

`Forehold.Service` serves the published `browser-wasm` UI and runs the same C# application sessions as Desktop. **A valid login gives the holder the full capabilities of the service account.** Engine sockets may confer control of the host. Keep the service, passwords and login cookies private.

## Manual Web hosting

Publish both projects as shown in [Deploy with Docker](web.md#deploy-with-docker). To run directly on a machine with ASP.NET Core 11, set these variables in a private shell. Adjust the paths and provide a certificate trusted by your browser.

```bash
export FOREHOLD_WEBROOT="$WEB_BUILD/client/wwwroot"
export FOREHOLD_AUTH_DIR="$HOME/.forehold/auth"
export FOREHOLD_DATA_DIR="$HOME/.forehold/data"
export ASPNETCORE_URLS=https://127.0.0.1:8443
export ASPNETCORE_Kestrel__Certificates__Default__Path="$HOME/server.crt"
export ASPNETCORE_Kestrel__Certificates__Default__KeyPath="$HOME/server.key"
read -rsp 'Forehold password ' FOREHOLD_PASSWORD
export FOREHOLD_PASSWORD
dotnet "$WEB_BUILD/server/Forehold.Service.dll"
unset FOREHOLD_PASSWORD
```

- Use an absolute, physical web root. Keep server state outside it. Protect both state directories and run one writer per directory. Without them login and profile changes live in memory.
- Supply a nonblank password up to 4,096 UTF-8 bytes. `--password` takes precedence over `FOREHOLD_PASSWORD` and can be visible in process listings. Restart with a changed password to revoke stored sessions.
- Optional `FOREHOLD_CONFIG` names a JSON file, for example `{"Limit":16,"IdleSeconds":300}`. The workspace limit accepts 1–256 and idle timeout accepts 1–3,600 seconds. Optional `Profiles` seed a new store. Once `profiles.json` exists, manage connections in the UI.
- Use HTTPS and preserve Host, Origin and same-origin WebSocket upgrades through a proxy. Keep `/auth/` and `/workspace/` out of caches and request captures. See [Web streams](web-streams.md).

## Execution host

Add profiles after login. Use socket paths, kubeconfigs, client certificates, SSH configuration and project files available to the service account. In a container, mount the necessary files and sockets and install required tools inside the image. The supplied deployment mounts the Docker socket. A read-only mount still lets the service send writes through that socket.

The service uses host `ssh`, `docker compose`, `podman compose`, `nerdctl compose` and kubeconfig `exec` plugins. These run as the service account. Inspect external configuration and build inputs before using them. Missing tools, target permissions and runtime state appear at the affected action.

## Kubernetes

Select the context and namespace in the workspace. Kubernetes enforces the selected identity’s permissions. [Logs and terminals](pod-streams.md) run through the authenticated service. A forward binds on the service host. Open `/workspace/forward/{tab}/{handle}/` using the link for that workspace. The HTTP and WebSocket proxy checks login, workspace and active forward. Stopping the forward invalidates the link. Only open trusted applications on this origin.

## Compose projects

Provide the CLI and files on the service host. Choose files in merge order, environment files and profiles before [deploying](compose-actions.md). A local comparison uses the file selected in the browser and the cached inventory. Editing or deploying a server project can modify real files and resources.
