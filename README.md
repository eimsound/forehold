<h1 align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/images/forehold-horizontal-dark.svg">
    <img src="docs/images/forehold-horizontal.svg" alt="Forehold" width="260">
  </picture>
</h1>

<p align="center"><strong>Manage containers, Compose projects, and Kubernetes workloads from your desktop or browser.</strong></p>

<p align="center">
  <a href="docs/README.zh-CN.md">简体中文</a> ·
  <a href="#quick-start">Quick start</a> ·
  <a href="https://github.com/eimsound/forehold/releases">Releases</a> ·
  <a href="docs/web.md">Forehold Web</a> ·
  <a href="LICENSE">MIT</a>
</p>

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/containers-dark-en.png">
  <img src="docs/images/containers-en.png" width="100%" alt="Forehold lists local containers with their status, published ports, images and Compose projects.">
</picture>

**Which container publishes port 8081?** Once you have loaded the container list, press **Ctrl+K** and enter `host:8081` to [search open workspaces](docs/search.md). In the example above, `shop-api-1` maps `127.0.0.1:8081` on the engine host to `8080/tcp` in the container. `shop-postgres-1` exposes `5432/tcp` without publishing it on the host, so `host:5432` won't find it.

Opening a cached result returns to its workspace without fetching its details. Press **/** outside editors and the dock or use **Ctrl+F** to filter the current list. A plain number like `8081` also matches text and container ports. [Port mappings](docs/projects.md) do not confirm a listener is running.

Select the container and press **L** outside editors and the dock to search a [log snapshot](docs/logs.md). Open **Metrics** for one reading or [start sampling](docs/insights.md#engine-overview-and-container-details) for a chart. [Compare containers](docs/compare.md#desktop-and-web) using observations you already have.

## Quick start

Desktop runs as your local account. [Forehold Web](docs/web.md) runs the same operations under the service account after single-user login. **Anyone with the password or a valid login cookie has the service account’s full access.** Keep the service on a trusted network.

Both use the same C# clients for [Docker and Podman](docs/remote-connections.md), [node diagnostics](docs/nodes.md) and Kubernetes. Install `ssh`, your Compose CLI and kubeconfig `exec` plugins on the machine that makes the connection. Browsing candidate configurations is passive. Connecting can execute configured tools.

### Run the desktop app

From [GitHub Releases](https://github.com/eimsound/forehold/releases), download the **Native AOT** package for your system and its matching `.sha256` file. Version `0.1.0-preview.2` runs without a .NET installation. Verify the checksum before running an AppImage or extracting an archive in full.

| Platform | Package suffix | Start |
| --- | --- | --- |
| Windows x64 | `win-x64.zip` | Compare PowerShell `Get-FileHash` output with the digest, then extract and run `Forehold.exe`. The preview is unsigned. |
| Apple silicon, macOS 27+ | `osx-arm64.tar.gz` | Verify with `shasum -a 256 -c <archive>.sha256`, extract and open `Forehold.app`. The app has an ad-hoc signature and no notarization. |
| Linux x64 or ARM64 | `linux-x64.AppImage` or `linux-arm64.AppImage` | Make the file executable and run it as your regular user. |
| Linux x64 or ARM64 | `linux-x64.tar.gz` or `linux-arm64.tar.gz` | Run `./forehold` with `Assets/` alongside it. See [desktop setup](docs/desktop.md#connect) for the `forehold.desktop` shortcut. |

On Linux, use glibc 2.39 or newer with ICU, fontconfig and fonts for your language. The release builds use Ubuntu 24.04. For the x64 AppImage, run these commands in the download directory.

```sh
file=Forehold-0.1.0-preview.2-linux-x64.AppImage
sha256sum -c "$file.sha256" && chmod +x "$file" && "./$file"
```

If FUSE is unavailable, use the tarball instead.

```sh
name=Forehold-0.1.0-preview.2-linux-x64
sha256sum -c "$name.tar.gz.sha256" &&
  tar -xzf "$name.tar.gz" &&
  "./$name/forehold"
```

### Connect from the desktop

Desktop uses your local permissions without a Forehold login. Click **+** at the bottom of the left rail to add a connection. Opening the picker or saving a profile does not contact the target. Socket access can give extensive control over a host.

- Under **Engines & clusters**, choose **Docker** or **Podman**. Enter a connection name and the absolute Unix socket path. Choose **Save**, then **Connect**. See [engine installation options](docs/installation.md) if needed.
- For a VM, use **Connect by product** and check the [preset’s API and endpoint](docs/remote-connections.md#choose-a-product). For a saved Docker context or Podman connection, use **Transport & import → Import JSON**. Save the profile and verify the endpoint before connecting.
- Under **Engines & clusters**, choose **Kubernetes**, preview your kubeconfig and add the contexts you trust. Check the destination even if you recognize its [alias or avatar](docs/avatars.md). Select [**Connect**](docs/desktop-kubernetes.md#kubernetes-on-desktop) to open Pods in the configured namespace. If the context has no namespace, choose one first.

Connecting enables the reads, writes, streams and terminals the target supports. Unavailable actions explain missing tools, permissions or state in place. Controllers can undo changes to managed resources.

**Settings → General → Confirm changes** is on by default. The optional prompt checks the session generation and full target ID or UID. Changing an alias or avatar keeps active sessions running.

Logs, `KEY=VALUE` environment entries, mount sources and Inspect JSON can expose credentials. Kubernetes Secret data starts collapsed and can be revealed with one click.

Use [Settings](docs/desktop.md#settings-and-workspaces) to manage connections, appearance and language. The UI follows system preferences with English fallback. You can switch between English and Simplified Chinese immediately.

### Open Forehold Web

Choose the portable `web` archive for ASP.NET Core 11, a self-contained `web-linux-x64` or `web-linux-arm64` archive, or the Linux amd64/arm64 image `ghcr.io/eimsound/forehold-web:0.1.0-preview.2`. [Deploy with Docker](docs/web.md#deploy-with-docker) or open the [service](docs/service.md) over HTTPS. Sign in and check the server-side destination before connecting.

## Work across connections

When you switch between Kubernetes clusters, Forehold keeps each connected cluster in its own [workspace](docs/workspaces.md). For a second view of the same profile or another engine, right-click the profile and choose **Open separately**. Each window holds up to six workspaces. Each has its own session. Switching stops metrics sampling. Active tasks, port forwards and live logs can continue.

Select a running container and press **L** for logs or **S** for a terminal. **Live…** starts collection. **Follow** controls scrolling. See [container streams](docs/container-io.md) and [Pod streams](docs/pod-streams.md).

## Review a Compose change

[Compare a local file](docs/project-check.md) with cached service and image names without uploading it. To work on execution-host files, choose [Projects → Edit YAML](docs/desktop-editor.md#compose-yaml-editor). Check the engine, project, ordered files, environment files and profiles. Choose **Compare changes** and press **F7** to jump between edits.

![The Compose comparison shows a web image upgrade, a port change from 8080 to 8081 and a new Redis restart policy.](docs/images/compose-diff-en.png)

**Save** writes the file. **Dry Run** validates the edits. Use [project actions](docs/compose-actions.md) for existing replicas or **Deploy** for changes to the project. Desktop and Web delegate to `docker compose`, `podman compose` or `nerdctl compose` on the execution host.

## Check a rollout

In the `shop` namespace below, `checkout` has one ready replica out of two. In [Overview](docs/cluster-overview.md#kubernetes-overview-and-scale-checks), load each resource type you need. Check the [Deployment fields](docs/kube-fields.md#english), then follow [Children](docs/related.md#kubernetes-navigation-and-diagnostics) through ReplicaSets to Pods. Check Events and previous logs after a restart.

![Deployments in the shop namespace, with checkout showing two desired replicas and one ready.](docs/images/deployments-en.png)

Select the namespace and check the object UID. [Create, Apply and Delete](docs/cluster-manifests.md#workload-lifecycle) act on real workloads. Use a server dry run to preview effects. Refresh after submitting and verify the rollout by UID. An autoscaler can change the replica count again.

Resolve a Pod, Service or workload port and verify the destination. Desktop listens locally. Web exposes the service-side listener through the authenticated `/workspace/forward/{tab}/{handle}/` proxy. Stop the forward when finished.

The current Kubernetes list [updates as resources change](docs/watch.md). Filtering and sorting stay local. Switch away for 30 seconds and Forehold stops watching that workspace. When you return it resumes from the last applied version. If the API server has dropped that version, Forehold fetches a fresh list.

## Development

Desktop Native AOT and Web `browser-wasm` share the [Fuju](https://github.com/eimsound/Fuju) UI and C# application code. Engine and Kubernetes clients run inside the desktop app or the same-origin `Forehold.Service`.

Install the [packaging prerequisites](tools/release/README.md) for the target host. These Linux x64 examples write packages and checksums to `artifacts/release/`.

```sh
tools/release/linux-x64.sh 0.1.0-preview.2
python3 tools/release/package_web.py 0.1.0-preview.2
```

See the [build and test guide](.agents/docs/development/build.md) for the full suite, [isolated Kubernetes tests](.agents/docs/development/envtest.md) and [release packaging](tools/release/README.md). To report a problem, [open an issue](https://github.com/eimsound/forehold/issues) with your platform, version and reproduction steps. Remove credentials, kubeconfigs and sensitive log data first.

## License

[MIT](LICENSE). Third-party components retain their own licenses. Each package includes third-party notices.
