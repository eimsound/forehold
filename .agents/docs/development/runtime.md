# D3 Runtime reads

Reference `src/Forehold.Runtime/Forehold.Runtime.csproj` (.NET 11). Supply the explicitly activated endpoint and its lifetime. No environment or socket discovery takes place.

```csharp
using Forehold.Runtime;

using var client = await RuntimeClient.OpenAsync(socketPath, EngineKind.Docker, session);
var snapshot = await client.InventoryAsync(ct);
foreach (var container in snapshot.FindHostPort(8080))
{
    var details = await client.InspectAsync(container.Id, ct);
    var tail = await client.LogsAsync(container.Id, tail: 100, maxBytes: 65536, token: ct);
}
await foreach (var update in client.WatchAsync(ct))
{
    snapshot = update.Snapshot;
}
```

For native Podman use `EngineKind.Podman`. Docker checks HEAD ping (GET fallback on 404/405/501), then negotiates 1.41 through 1.47 against /version including the reported minimum when present. Libpod reads v5.0.0/libpod/info and requires version.APIVersion major 5. There is no automatic compatibility fallback. ApiVersion is the selected request version.

`RuntimeClient.OpenAsync(handler, baseAddress, kind, session)` accepts a dedicated HttpMessageHandler and trusted absolute HTTP(S) directory URI ending in slash. The client disposes the handler including on handshake failure. Keep the destination fixed, disable redirects, proxies and cookies throughout any custom chain, enforce TLS validation and cancellation, and allow concurrent event and ordinary requests. Pipes and SSH can supply a SocketsHttpHandler.ConnectCallback. [应用会话](application.md)通过 [EngineReview](../../../src/Forehold.Application/EngineReview.cs) 组合受审核的远端传输。

## Reads

- ListContainersAsync, ListNetworksAsync, ListImagesAsync, ListVolumesAsync and native ListPodsAsync each take an optional cancellation token. InventoryAsync combines these sequentially. Docker Pods is null. Keys are complete engine identifiers within this session. Volumes use names and cannot distinguish recreation. Keep the original ID on a selection, invalidate it on disappearance and discard results from prior sessions. D1 binding remains external.
- Container exposes Compose Project, Service and OneOff, PodId and Infrastructure, SwarmService, SystemdUnit and ClusterManaged hints plus labels. Missing evidence does not establish independence. FindHostPort(port, protocol) matches published ranges across addresses. Check Ports for the address and target.
- DetailsAsync(Resource, key, ct) returns immutable JSON for each inspect API after checking identity. InspectAsync(id, ct) adds container name and TTY. Per [PRINCIPLES.md](../../PRINCIPLES.md) (`P03`), preserve and surface complete raw Inspect data, environment values, bind-mount source paths and labels without heuristic redaction or stripping.
- MetricsAsync(id, ct) reads a single container sample. CPU percent can exceed 100 across cores. Docker uses CPU deltas and online CPU count. Memory is raw usage in bytes. Missing measurements are nullable.
- LogsAsync returns separate UTF-8 Output and Error or merged TTY output. Native Libpod uses frames even for TTY. CRLF and unterminated tails are preserved. The requested tail is limited to 1–10000 lines and its returned prefix to 1–4194304 payload bytes. Truncated flags clipping which may split a character. Frames above 16 MiB fail. ComposeLogsAsync(project, services, tail, maxBytes, token) selects all current matching replicas except one-offs. Limits apply per container, results are keyed by ID and fetched sequentially. 这些调用只返回快照。持续跟随另走 [FollowLogsAsync](../../../src/Forehold.Application/ContainerIO.cs)，需要核对执行实例和引擎身份。
- WatchAsync(ct) opens events before listing. Any activity invalidates all inventory, including partial or coalesced events. The next read remains pending while listing. Consume continuously. Each Refresh replaces the entire inventory. A minute of silence triggers verification. EOF, stream I/O failure or connection failure triggers a Disconnected refresh and reconnect after one second. No replay cursor is assumed. Snapshots span multiple reads and are not atomic. Re-read details or metrics by selected ID as needed.

HTTP errors propagate as HttpRequestException with status when available. A failed full list or rejected event subscription ends enumeration. Mark previous state stale and restart after resolving the failure. Unsupported versions raise NotSupportedException. Invalid payloads or mismatched IDs fail the call. Ordinary requests use a 30-second deadline. Cancellation can also indicate deadline expiry. Dispose the client at session end.

## Reproduce

Run `/usr/bin/python3 tools/runtime/generate.py` from the root with Python 3.10+ and PyYAML. The script verifies pinned Moby v27.5.1 and Podman v5.4.2 Swagger SHA-256 values before selecting fields. Shared network and volume fields are checked against both schemas. The committed Wire.g.cs supplies System.Text.Json source generation at build time. Opaque or inaccurate schemas such as Docker stats and the native stats envelope use JsonElement. Builds need no Swagger download.

Run `dotnet test tests/Forehold.Runtime.Tests -c Release`. Tests use temporary Unix sockets and injected handlers. Live daemon compatibility and native publishing require separate verification.

`NetworkInfo.Labels` and `VolumeInfo.Labels` expose immutable label maps (null when absent or null). 当前应用层移除原始标签的做法违反 `P03`，演进中应保留可展示的原始标签与归属信息。[项目清单](../../../src/Forehold.UI/ProjectInventory.cs)在显式查询时使用网络和卷的 `Project` 投影补充没有容器的项目，分别保留两类查询的错误。
