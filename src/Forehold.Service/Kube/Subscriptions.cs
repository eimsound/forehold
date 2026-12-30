using System.Buffers.Binary;
using System.Text.Json.Nodes;
using Forehold.Application;
using Forehold.Clusters;
using System.Text.Json;

namespace Forehold.Service;

internal sealed partial class KubeGateway
{
    WatchSource? watching, watchingNamespaces;

    // Apply changes to the action evidence on the workspace's serialized request
    // lane. WSS does not hold that lane or extend the original 30 s approval window.
    sealed class WatchQuery(Request query, long loaded)
    {
        internal bool Matches(Request other) =>
            (query.Operation, query.Group, query.Version, query.Resource, query.Scope, query.Namespace, query.WatchId) ==
            (other.Operation, other.Group, other.Version, other.Resource, other.Scope, other.Namespace, other.WatchId);
        internal long Loaded => loaded;
        static readonly Dictionary<(string Namespace, string Name), ResourceChange> Empty = [];
        readonly Lock gate = new();
        Dictionary<(string Namespace, string Name), ResourceChange> pending = [];
        int bytes;
        bool lost, reset;

        internal void Remember(WatchBatch batch, int size)
        {
            lock (gate)
            {
                if (batch.Reset)
                {
                    pending.Clear();
                    bytes = 0;
                    reset = true;
                    lost = false;
                }
                if (lost) return;
                bytes += size;
                if (batch.State is State.Expired or State.Missing or State.Unauthorized) lost = true;
                foreach (var change in batch.Changes)
                {
                    var key = (change.Row.Namespace, change.Row.Name);
                    pending[key] = change;
                    if (pending.Count > 32768 || bytes > 32 * 1024 * 1024)
                    {
                        lost = true;
                        break;
                    }
                }
                if (lost) pending.Clear();
            }
        }

        internal Dictionary<(string Namespace, string Name), ResourceChange>? Take(out bool relisted)
        {
            lock (gate)
            {
                relisted = reset;
                reset = false;
                bytes = 0;
                if (lost) return null;
                if (pending.Count == 0) return Empty;
                var result = pending;
                pending = [];
                return result;
            }
        }
    }

    void ApplyNamespaceChanges()
    {
        if (namespaceWatch == null) return;
        var changes = namespaceWatch.Take(out var reset);
        if (!reset && changes is { Count: 0 }) return;
        if (changes == null)
        {
            StopWatch(namespaceWatch);
            namespaceWatch = null;
        }
        // The picker can be live alongside any other list. Only retire evidence
        // for affected core Namespaces, including explicit GETs and open editors.
        bool Changed(string name) => reset || changes == null || changes.ContainsKey(("", name));
        if (reset || changes == null) namespaceObservation = null;
        else namespaceObservation?.Rows.RemoveWhere(r => Changed(r.Name));
        if (observed is { Group: "", Version: "v1", Resource: "namespaces" })
            observed.Rows.RemoveWhere(r => Changed(r.Name));
        if (detailObservation is { Group: "", Version: "v1", Resource: "namespaces" })
            detailObservation.Rows.RemoveWhere(r => Changed(r.Name));
        if (baseline?.Target is { Group: "", Version: "v1", Resource: "namespaces" } target && Changed(target.Name))
        {
            baseline = null;
            handle = null;
        }
    }

    void ApplyChanges()
    {
        ApplyNamespaceChanges();
        if (watch == null) return;
        var changes = watch.Take(out var reset);
        if (reset)
        {
            pending = null;
            selection?.Rows.Clear();
            observed?.Rows.Clear();
            detailObservation = null;
            baseline = null;
            handle = null;
            ForgetWorkload();
            ForgetStreams(detailOnly: true);
            podPage?.Pods.Clear();
        }
        if (changes == null)
        {
            selection = null;
            pending = null;
            ForgetYaml();
            ForgetStreams();
            return;
        }
        if (changes.Count == 0) return;
        bool Changed(string ns, string name) => changes.ContainsKey((ns, name));
        if (workload?.Review?.Target is { } controller && Changed(controller.Namespace, controller.Name))
            ForgetWorkload();
        var target = pending?.Plan?.Target ?? pending?.Choices?.FirstOrDefault()?.Source;
        if (target != null && Changed(target.Namespace, target.Name)) pending = null;
        if (streamPreview?.Attempt.Target is { } pod && Changed(pod.Namespace, pod.Name)) streamPreview = null;
        if (baseline?.Target is { } yaml && Changed(yaml.Namespace, yaml.Name)) { baseline = null; handle = null; }
        detailObservation?.Rows.RemoveWhere(r => Changed(r.Namespace, r.Name));
        observed?.Rows.RemoveWhere(r => Changed(r.Namespace, r.Name));
        selection?.Rows.RemoveWhere(r => Changed(r.Namespace, r.Name));
        var recent = TimeProvider.System.GetElapsedTime(watch.Loaded) < TimeSpan.FromSeconds(30);
        foreach (var c in changes.Values)
        {
            var r = c.Row;
            podDetail?.Pods.Remove((r.Namespace, r.Name));
            podPage?.Pods.Remove((r.Namespace, r.Name));
            if (c.Deleted || !recent) continue;
            if (r.Phase == "Running" && podPage != null) podPage.Pods[(r.Namespace, r.Name)] = PodIdentity(r);
            selection?.Rows.Add((r.Namespace, r.Name, r.Uid));
            observed?.Rows.Add((r.Namespace, r.Name, r.Uid, r.Revision));
        }
        if (selection?.Rows.Count > 32768 || observed?.Rows.Count > 32768 || podPage?.Pods.Count > 32768)
        {
            selection = null;
            pending = null;
            ForgetYaml();
            ForgetStreams();
        }
    }

    void StopWatch(WatchQuery? target)
    {
        if (target == null) return;
        if (watching?.Query == target) { watching.Retire(); watching = null; }
        if (watchingNamespaces?.Query == target) { watchingNamespaces.Retire(); watchingNamespaces = null; }
    }

    void StopWatch()
    {
        watching?.Retire();
        watchingNamespaces?.Retire();
        watching = watchingNamespaces = null;
    }

    async Task<JsonObject> Subscribe(ClusterSession owner, Request query, JsonObject request,
        bool namespaces, CancellationToken ct)
    {
        if (request.Count != 8 || String(request, "namespace", 63, true) != query.Namespace) throw new Failure(400);
        var cursor = String(request, "cursor", 64, true);
        query.WatchId = String(request, "watchId", 64);
        if (streams == null || query.Group == "metrics.k8s.io") return Result(State.Unsupported);
        var saved = namespaces ? namespaceWatch : watch;
        if (saved == null || !saved.Matches(query)) return Result(State.Expired);
        query.Operation = Operation.Subscribe;
        query.WatchCursor = cursor;
        StopWatch(saved);
        var source = new WatchSource(owner, query, saved, () => profiles.Check(owner.Lease.Profile));
        if (namespaces) watchingNamespaces = source;
        else watching = source;
        var grant = await streams.IssueAsync(source, source.Lifetime, ct);
        return new() { ["state"] = "Ok", ["grant"] = grant };
    }

    // Starting the subscription waits for WSS attachment. The only
    // payload is a succession of length-prefixed, projected WatchBatch messages.
    sealed class WatchSource(ClusterSession owner, Request request, WatchQuery saved,
        Action check) : IWebStreamSource
    {
        readonly CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(owner.Lease.Lifetime);
        IAsyncEnumerator<WatchBatch>? iterator;
        ReadOnlyMemory<byte> outgoing;
        int remaining = 15 * 1024 * 1024;
        int frames;
        internal WatchQuery Query => saved;
        internal CancellationToken Lifetime => lifetime.Token;

        internal void Retire()
        {
            try { lifetime.Cancel(); } catch (ObjectDisposedException) { }
        }

        public async ValueTask<WebStreamRead> ReadAsync(Memory<byte> buffer, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            check();
            if (outgoing.IsEmpty)
            {
                if (remaining < 1 << 20 || frames >= 16000) return new(0);
                iterator ??= owner.SubscribeAsync(request, ct).GetAsyncEnumerator();
                if (!await iterator.MoveNextAsync()) return new(0);
                var batch = iterator.Current;
                check();
                if (batch.WatchId != request.WatchId ||
                    request.Scope != Clusters.Scope.All && batch.Changes.Any(c => c.Row.Namespace != request.Namespace))
                    throw new Failure(403);
                batch.Token = "";
                var bytes = JsonSerializer.SerializeToUtf8Bytes(batch, KubeWire.Batch);
                if (bytes.Length > 32 << 20) throw new InvalidDataException();
                saved.Remember(batch, bytes.Length);
                var frame = new byte[bytes.Length + 4];
                BinaryPrimitives.WriteInt32BigEndian(frame, bytes.Length);
                bytes.CopyTo(frame, 4);
                outgoing = frame;
                remaining -= frame.Length;
            }
            int count = Math.Min(buffer.Length, outgoing.Length);
            outgoing[..count].CopyTo(buffer);
            outgoing = outgoing[count..];
            frames++;
            return new(count);
        }

        public async ValueTask DisposeAsync()
        {
            try { if (iterator != null) await iterator.DisposeAsync(); }
            finally { lifetime.Dispose(); }
        }
    }
}
