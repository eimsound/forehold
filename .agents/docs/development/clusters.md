# D4 cluster sessions

Desktop and Service use the same C# [ClusterClient](../../../src/Forehold.Clusters/ClusterClient.cs) in process. The browser calls Service. For application code use [DesktopSlot.OpenClusterAsync](application.md) or the [workspace adapters](desktop-cluster.md) so selection changes invalidate the lease. The lower-level API below is useful for protocol tests.

## Select a context

```csharp
using var client = ClusterClient.CreateInProcess(lifetime);
var choices = await client.CallAsync(new Request {
    Operation = Operation.Candidates, File = absolutePath
}, ct);
if (choices.State != State.Ok) return;
// Let the user select an exact, supported context from these candidates.
var activation = await client.CallAsync(new Request {
    Operation = Operation.Activate, File = absolutePath, Context = selectedContext,
    Fingerprint = choices.Fingerprint
}, ct);
if (activation.State != State.Ok) return;
var query = new Request {
    Operation = Operation.List, Version = "v1", Resource = "pods",
    Scope = Scope.Namespace, Namespace = selectedNamespace
};
var snapshot = await client.CallAsync(query, ct);
if (snapshot.State != State.Ok) return;
query.Operation = Operation.Subscribe;
query.WatchId = snapshot.WatchId;
await foreach (var batch in client.SubscribeAsync(query, ct))
{
    // Handle state, resets, ordered changes and cursor updates.
}
```

[Candidate discovery](platform.md) parses local configuration without running credential plugins. Activation reloads it, checks the supplied fingerprint and initializes transport for the exact case-sensitive context. A supported candidate can still fail authentication or lack access to a resource. Replacing or disposing the [session](../../../src/Forehold.Clusters/InProcess.cs) cancels its lifetime. Check the lease generation before publishing results.

## Read and subscribe

- [Discovery](../../../src/Forehold.Clusters/KubeDiscovery.cs) lists API versions with `Operation.Discover` and an empty version. Supply a group and version to get resources. Advertised verbs describe server support. Check the response to each operation for authorization.
- Use the plural resource name and `Scope.Namespace` with an explicit namespace, `Scope.All` across namespaces or `Scope.Cluster` for cluster resources. Use `Operation.Lookup` for an exact name when listing is denied. Pin the returned UID for detail and write requests. A replacement with the same name requires a new selection.
- [KubeSync](../../../src/Forehold.Clusters/KubeSync.cs) builds a baseline from paginated reads. Only an `Ok` list with zero rows means empty. On failure mark prior data stale. If watch access is denied, keep manual refresh available.
- Subscribe with the same collection and the list's `WatchId`. Apply batches in order. Clear the previous collection on `Reset` even if the batch is empty, then apply subsequent chunks. Retain each processed `Cursor` for `WatchCursor` on resume, including bookmarks. A continuous watch can relist after expiry. If the subscription ends with `Expired`, fetch a new baseline.
- Metrics may lack UID or revision. Preserve missing samples and distinguish them from zero. Treat raw logs, manifests and API responses as sensitive when recording diagnostics.

See [cluster operations](cluster-operations.md) for writes, streams and forwarding.

## Verification

Run `dotnet test tests/Forehold.Clusters.Tests -c Release` for local fixtures. For the optional [restricted-context test](../../../tests/Forehold.Clusters.Tests/Integration.cs), configure [envtest](envtest.md) and run from the repository root. This test writes to a disposable Deployment and observes the change through a subscription.

```sh
python3 tools/envtest/run.py env FOREHOLD_TEST_SCALE=isolated-envtest \
  dotnet test tests/Forehold.Clusters.Tests -c Release --no-build --filter FullyQualifiedName~RestrictedContext
```
