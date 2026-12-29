using System.Collections.Concurrent;
using System.Collections.Immutable;
using Index = System.Collections.Immutable.ImmutableDictionary<(string Namespace, string Name), (string Uid, string Revision)>;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using static Forehold.Clusters.Fields;

namespace Forehold.Clusters;

public sealed partial class ClusterClient
{
    public Task<Reply> RelatedAsync(Request collection, Reference parent, CancellationToken ct = default) =>
        RunAsync((s, token) => s.Sync.RelatedAsync(collection.Clone(), parent, token), ct);
}

internal sealed class KubeSync(KubeTransport http)
{
    const string Table = "application/json;as=Table;g=meta.k8s.io;v=v1";
    const string Metadata = "application/json;as=PartialObjectMetadataList;g=meta.k8s.io;v=v1";
    const string WatchMetadata = "application/json;as=PartialObjectMetadata;g=meta.k8s.io;v=v1";

    // A yielded batch may never reach the view. Replay from the caller's checkpoint
    // with exactly the UID index it saw, including the original list (empty cursor).
    sealed record Checkpoint(string Version, Index Index, bool PartialReset = false);
    sealed class Baseline(string version, Index index)
    {
        readonly Queue<(string Cursor, Checkpoint Point)> recent = new();
        internal readonly string Id = Guid.NewGuid().ToString("N");
        internal readonly Checkpoint Initial = new(version, index);

        internal Checkpoint? Resume(string cursor)
        {
            if (cursor == "") return Initial;
            lock (recent) return recent.FirstOrDefault(entry => entry.Cursor == cursor).Point;
        }

        internal string Save(Checkpoint point)
        {
            var cursor = Guid.NewGuid().ToString("N");
            lock (recent)
            {
                if (recent.Count == 64) recent.Dequeue();
                recent.Enqueue((cursor, point));
            }
            return cursor;
        }
    }

    readonly ConcurrentDictionary<string, Baseline> lists = new();

    internal event Action<string, string, string>? PodRemoved;

    static string Path(Request q)
    {
        if (q.Scope == Scope.Namespace && q.Namespace == "" || q.Scope is Scope.All or Scope.Cluster && q.Namespace != "")
            throw new InvalidDataException("Namespace does not match the selected scope");
        return Collection(q.Group, q.Version, q.Resource, q.Namespace);
    }

    internal async Task<Reply> RelatedAsync(Request q, Reference parent, CancellationToken ct)
    {
        if (parent.Uid == "") throw new InvalidDataException("Related objects require a UID");
        q.Operation = Operation.List;
        var (reply, _) = await ListAsync(q, ct);
        var result = new Reply { State = State.Ok };
        result.Rows.AddRange(reply.Rows.Where(row => row.Owners.Any(o => o.Uid == parent.Uid) ||
            row.Involved?.Uid == parent.Uid || row.Targets.Any(t => t.Uid == parent.Uid) ||
            parent.Kind == "Service" && row.Service == parent.Name && row.Namespace == parent.Namespace));
        return result;
    }

    internal async Task<Reply> ReadAsync(Request q, CancellationToken ct)
    {
        if (q.Operation == Operation.Metrics)
        {
            if (q.Resource is not ("pods" or "nodes")) return new() { State = State.Invalid };
            q.Group = "metrics.k8s.io";
            q.Version = "v1beta1";
        }
        string path = Path(q);
        if (q.Operation is Operation.Detail or Operation.Lookup)
        {
            var obj = await http.JsonAsync(path + "/" + Segment(q.Name), ct);
            obj.Verify(q.Uid);
            return new() { State = State.Ok, Rows = { KubeProjection.Project(obj, q) } };
        }
        if (q.Operation is Operation.Watch or Operation.CheckChanges)
        {
            if (lists.TryGetValue(path, out var previous) && (q.WatchId == "" || q.WatchId == previous.Id))
            {
                q.WatchId = previous.Id;
                await foreach (var batch in SubscribeAsync(q, ct))
                {
                    if (batch.State != State.Ok && !(q.Operation == Operation.Watch && batch.State == State.Expired))
                        return new() { State = batch.State, RetrySeconds = batch.RetrySeconds, Diagnostic = batch.Diagnostic };
                    if (batch.State == State.Ok && batch.Changes.Count == 0) continue;
                    if (q.Operation == Operation.CheckChanges) return new() { State = State.Changed };
                    break;
                }
            }
            else if (q.WatchId != "" || q.Operation == Operation.CheckChanges) return new() { State = State.Expired };
        }
        var (reply, baseline) = await ListAsync(q, ct);
        reply.Relisted |= q.Operation == Operation.Watch;
        if (baseline.Initial.Version != "")
        {
            lists[path] = baseline;
            reply.WatchId = baseline.Id;
        }
        return reply;
    }

    async Task<(Reply, Baseline)> ListAsync(Request q, CancellationToken ct)
    {
        string path = Path(q);
        string accept = !KubeProjection.Dedicated(q) ? Table : q.Resource == "secrets" ? Metadata : "application/json";
        for (int attempt = 0; ; attempt++)
        {
            Reply reply = new() { State = State.Ok, Relisted = attempt > 0 };
            string cursor = "", rv = "";
            HashSet<string> seen = [];
            var index = ImmutableDictionary.CreateBuilder<(string, string), (string, string)>();
            try
            {
                do
                {
                    if (!seen.Add(cursor) || seen.Count > 512) throw new KubeError(State.Limit, "Invalid pagination");
                    var url = path + "?limit=256&continue=" + Uri.EscapeDataString(cursor);
                    JsonNode page;
                    try { page = await http.JsonAsync(url + (accept == Table ? "&includeObject=Metadata" : ""), ct, accept: accept); }
                    catch (KubeError ex) when (accept != "application/json" && ex.State is State.Invalid or State.Unsupported)
                    {
                        accept = "application/json";
                        page = await http.JsonAsync(url, ct);
                    }
                    var meta = page["metadata"];
                    if (rv != "" && rv != meta.S("resourceVersion")) throw new KubeError(State.Changed, "Inconsistent list versions");
                    if (cursor != "" && rv == "") throw new KubeError(State.Changed, "Missing collection version");
                    rv = meta.S("resourceVersion");
                    cursor = meta.S("continue");
                    bool table = page.S("kind") == "Table";
                    if (page[table ? "rows" : "items"] is not JsonArray entries) throw new InvalidDataException("Missing list entries");
                    foreach (var item in entries)
                    {
                        var obj = table ? item?["object"] : item;
                        if (obj == null) throw new InvalidDataException("Missing object metadata");
                        var row = KubeProjection.Project(obj, q);
                        if (table)
                        {
                            var columns = page.Items("columnDefinitions");
                            var cells = item.Items("cells");
                            for (int i = 0; i < Math.Min(columns.Count, cells.Count); i++)
                                row.Columns[columns[i].S("name")] = cells[i]?.ToString() ?? "";
                        }
                        index[(row.Namespace, row.Name)] = (row.Uid, row.Revision);
                        reply.Rows.Add(row);
                    }
                } while (cursor != "");
                return (reply, new(rv, index.ToImmutable()));
            }
            catch (KubeError ex) when (cursor != "" && attempt < 2 && ex.State == State.Expired) { }
        }
    }

    WatchBatch Apply(Request q, JsonNode frame, Index.Builder index, out string version)
    {
        var obj = frame["object"] ?? throw new InvalidDataException("Missing watch object");
        var type = frame.S("type");
        if (type == "ERROR") throw KubeError.Http((int)(obj.Number("code") ?? 500), obj.S("message"),
            (uint)(obj["details"].Number("retryAfterSeconds") ?? 0));
        version = obj["metadata"].S("resourceVersion");
        if (version == "") throw new InvalidDataException("Missing watch version");
        WatchBatch batch = new() { WatchId = q.WatchId, State = State.Ok };
        if (type == "BOOKMARK") return batch;
        if (type is not ("ADDED" or "MODIFIED" or "DELETED")) throw new InvalidDataException("Unknown watch event");
        var row = KubeProjection.Project(obj, q);
        var key = (row.Namespace, row.Name);
        if (row.Uid == "" || row.Name == "") throw new InvalidDataException("Missing watch identity");
        bool found = index.TryGetValue(key, out var old);
        if (type == "DELETED")
        {
            if (!found || old.Uid != row.Uid) return batch;
            index.Remove(key);
        }
        else
        {
            if (found && old.Uid != row.Uid)
                batch.Changes.Add(new ResourceChange { Deleted = true, Row = new() { Name = row.Name, Namespace = row.Namespace, Uid = old.Uid, Revision = old.Revision } });
            index[key] = (row.Uid, row.Revision);
        }
        if (q.Group == "" && q.Resource == "pods" && found && (type == "DELETED" || old.Uid != row.Uid))
            PodRemoved?.Invoke(row.Namespace, row.Name, old.Uid);
        batch.Changes.Add(new ResourceChange { Deleted = type == "DELETED", Row = row });
        return batch;
    }

    // Watch objects can be adjacent and the connection may stay open after the
    // closing brace. JSON structural bytes cannot appear inside a UTF-8 sequence.
    sealed class WatchReader(Stream stream)
    {
        const int MaxBytes = 8 << 20;
        readonly byte[] buffer = new byte[8192];
        readonly MemoryStream frame = new();
        int offset, count;

        internal async ValueTask<JsonNode?> ReadAsync(CancellationToken ct)
        {
            frame.SetLength(0);
            int depth = 0;
            bool quoted = false, escaped = false;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (offset == count)
                {
                    offset = 0;
                    count = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
                    if (count == 0)
                    {
                        if (depth != 0) throw new InvalidDataException("Incomplete watch object");
                        return null;
                    }
                }
                while (offset < count)
                {
                    char c = (char)buffer[offset++];
                    if (depth == 0)
                    {
                        if (c is ' ' or '\t' or '\r' or '\n') continue;
                        if (c != '{') throw new InvalidDataException("Expected a watch object");
                    }
                    if (frame.Length == MaxBytes) throw new KubeError(State.Limit, "Watch object exceeds 8 MiB");
                    frame.WriteByte((byte)c);
                    if (escaped) escaped = false;
                    else if (quoted && c == '\\') escaped = true;
                    else if (c == '"') quoted = !quoted;
                    else if (!quoted && c == '{') depth++;
                    else if (!quoted && c == '}' && --depth == 0)
                        return JsonNode.Parse(frame.GetBuffer().AsSpan(0, (int)frame.Length));
                }
            }
        }
    }

    internal async IAsyncEnumerable<WatchBatch> SubscribeAsync(Request q, [EnumeratorCancellation] CancellationToken ct)
    {
        var path = Path(q);
        if (!lists.TryGetValue(path, out var baseline) || baseline.Id != q.WatchId ||
            baseline.Resume(q.WatchCursor) is not { } checkpoint)
        {
            yield return new WatchBatch { State = State.Expired, WatchId = q.WatchId };
            yield break;
        }
        var index = checkpoint.Index.ToBuilder();
        var rv = checkpoint.Version;
        var accept = q.Group == "" && q.Resource == "secrets" ? WatchMetadata : "application/json";
        bool relist = checkpoint.PartialReset;
        bool continuous = q.Operation == Operation.Subscribe, refreshed = false;
        int backoff = 200;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (relist)
            {
                Reply? snapshot = null, failure = null;
                Baseline? fresh = null;
                try { (snapshot, fresh) = await ListAsync(q, ct); }
                catch (Exception ex) when (!ct.IsCancellationRequested) { failure = KubeError.Failure(ex); }
                if (failure != null || fresh == null || snapshot == null || fresh.Initial.Version == "")
                {
                    yield return new WatchBatch { WatchId = q.WatchId, State = failure?.State ?? State.Unavailable,
                        Diagnostic = failure?.Diagnostic ?? "No collection version", RetrySeconds = failure?.RetrySeconds ?? 0 };
                    yield break;
                }
                if (lists.GetValueOrDefault(path) != baseline) yield break;
                var next = fresh.Initial;
                if (q.Group == "" && q.Resource == "pods")
                    foreach (var (key, previous) in index)
                        if (!next.Index.TryGetValue(key, out var item) || item.Uid != previous.Uid)
                            PodRemoved?.Invoke(key.Namespace, key.Name, previous.Uid);
                index = next.Index.ToBuilder();
                rv = next.Version;
                // Reset clears once, then append bounded chunks. A partial checkpoint
                // restarts the snapshot on detach without caching full resource bodies.
                int offset = 0;
                do
                {
                    ct.ThrowIfCancellationRequested();
                    var reset = new WatchBatch { WatchId = q.WatchId, State = State.Ok, Reset = offset == 0 };
                    while (offset < snapshot.Rows.Count && reset.Changes.Count < 256)
                        reset.Changes.Add(new ResourceChange { Row = snapshot.Rows[offset++] });
                    reset.Cursor = baseline.Save(next with { PartialReset = offset < snapshot.Rows.Count });
                    yield return reset;
                } while (offset < snapshot.Rows.Count);
                relist = false;
            }

            HttpResponseMessage? response = null;
            Reply? error = null;
            bool retryAuth = false;
            try
            {
                response = await http.SendAsync($"{path}?watch=true&allowWatchBookmarks=true&timeoutSeconds={(continuous ? 300 : 10)}&resourceVersion={Uri.EscapeDataString(rv)}", ct, accept: accept);
            }
            catch (KubeError ex) when (accept == WatchMetadata && ex.HttpStatus == 406)
            {
                accept = "application/json";
                continue;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested) { error = KubeError.Failure(ex); }
            using (response)
            {
                if (response != null)
                {
                    var reader = new WatchReader(await response.Content.ReadAsStreamAsync(ct));
                    while (true)
                    {
                        WatchBatch batch;
                        try
                        {
                            var frame = await reader.ReadAsync(ct);
                            if (frame == null) break;
                            batch = Apply(q, frame, index, out var version);
                            rv = version;
                        }
                        catch (Exception ex) when (!ct.IsCancellationRequested)
                        {
                            error = ex is System.Text.Json.JsonException or InvalidDataException ? new() { State = State.Expired, Diagnostic = ex.Message } : KubeError.Failure(ex);
                            if (error.State == State.Unauthorized && !refreshed)
                            {
                                refreshed = true;
                                try { await http.RefreshAsync(response, ct); retryAuth = true; error = null; }
                                catch (Exception auth) when (!ct.IsCancellationRequested) { error = KubeError.Failure(auth); }
                            }
                            break;
                        }
                        refreshed = false;
                        backoff = 200;
                        if (lists.GetValueOrDefault(path) != baseline)
                        {
                            yield return new WatchBatch { State = State.Expired, WatchId = q.WatchId };
                            yield break;
                        }
                        batch.Cursor = baseline.Save(new(rv, index.ToImmutable()));
                        yield return batch;
                    }
                }
            }

            if (retryAuth) continue;
            if (error != null && error.State != State.Unavailable)
            {
                yield return new WatchBatch { WatchId = q.WatchId, State = error.State, RetrySeconds = error.RetrySeconds, Diagnostic = error.Diagnostic };
                if (!continuous || error.State is not (State.Expired or State.Throttled)) yield break;
                if (error.State == State.Expired)
                {
                    relist = true;
                    continue;
                }
            }
            if (!continuous)
            {
                yield return new WatchBatch { WatchId = q.WatchId, State = error?.State ?? State.Unchanged,
                    Diagnostic = error?.Diagnostic ?? "", RetrySeconds = error?.RetrySeconds ?? 0 };
                yield break;
            }
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Clamp((error?.RetrySeconds ?? 0) * 1000L, backoff + Random.Shared.Next(100), int.MaxValue)), ct);
            backoff = Math.Min(backoff * 2, 15000);
        }
    }
}
