using System.Text.Json;
using System.Text.Json.Nodes;
using Forehold.Application;
using Forehold.Connections;
using Forehold.Hosting;
using Forehold.Nodes;

namespace Forehold.Service;

// The workspace serializes this owner per authenticated tab.
internal sealed class NodeGateway(ServerProfiles profiles) : IWebGateway
{
    readonly DesktopSlot slot = new(new TaskRegistry(0));
    Selection? selected;
    bool disposed;

    sealed record Selection(Profile Target, NodeSocket Socket, NodeSession Reader)
    {
        public string Session => Reader.Lease.Generation.ToString();
        public readonly HashSet<string> Observed = new(StringComparer.Ordinal);

        public void Observe(NodeSnapshot snapshot)
        {
            if (snapshot.Cri?.Containers is not { State: ReadState.Available, Value: { } rows }) return;
            HashSet<string> duplicates = [];
            foreach (var row in rows)
                if (!Observed.Add(row.Id)) duplicates.Add(row.Id);
            Observed.ExceptWith(duplicates);
        }
    }

    static string Field(JsonObject body, string key) =>
        body[key] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length <= 2048 ? s : throw new Failure(400);

    void Check(Selection s, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var lease = s.Reader.Lease;
        lease.ThrowIfExpired();
        if (slot.Current != lease || !lease.ReadOnly || lease.Endpoint != s.Socket.Endpoint) throw new Failure(409);
        profiles.Check(s.Target);
        s.Socket.Check(s.Target);
    }

    async Task<JsonObject> Open(JsonObject body, CancellationToken ct)
    {
        if (body["approved"] is not JsonValue v || !v.TryGetValue<bool>(out var yes) || !yes) throw new Failure(403);
        if (body.Count != 5) throw new Failure(400);
        var kindName = Field(body, "kind");
        if (!OperatingSystem.IsLinux() || kindName is not ("node" or "containerd")) throw new Failure(403);
        var t = profiles.Resolve(body, kindName);
        if (Field(body, "namespace") != (t.PreferredNamespace ?? "")) throw new Failure(409);
        await Close();
        ct.ThrowIfCancellationRequested();
        var socket = new NodeSocket(t);
        try
        {
            var kind = kindName == "node" ? SocketKind.Node : SocketKind.Containerd;
            var profile = Profile.ForTarget(new SocketTarget(kind), socket.Endpoint,
                preferredNamespace: string.IsNullOrEmpty(t.PreferredNamespace) ? null : t.PreferredNamespace);
            var reader = await slot.NodeAsync(profile, NodeAuthorization.ReadDiagnostics, ct);
            var s = new Selection(t, socket, reader);
            Check(s, ct);
            selected = s;
            return new() { ["session"] = s.Session };
        }
        catch
        {
            try { if (slot.Current is { } lease) await slot.DisconnectAsync(lease); }
            finally { socket.Dispose(); }
            throw;
        }
    }

    public async Task<JsonObject> Handle(string action, JsonObject request, CancellationToken ct)
    {
        if (disposed) throw new Failure(409);
        ct.ThrowIfCancellationRequested();
        if (action == "open") return await Open(request, ct);
        if (action is not ("snapshot" or "status" or "close")) throw new Failure(404);
        if (request.Count != (action == "status" ? 2 : 1)) throw new Failure(400);
        if (selected is not { } s || Field(request, "session") != s.Session) throw new Failure(409);
        if (action == "close") { await Close(); return new(); }

        string? id = action == "status" ? Field(request, "id") : null;
        if (id != null && (ServerProfiles.Kind(s.Target) != "node" || !s.Observed.Contains(id))) throw new Failure(403);
        try
        {
            Check(s, ct);
            if (id != null)
            {
                var status = await s.Reader.ContainerAsync(id, ct);
                Check(s, ct);
                return new() { ["data"] = JsonSerializer.SerializeToNode(status, NodeJson.Default.ReadDetail) };
            }

            s.Observed.Clear();
            var snapshot = await new NodeProjection(ct).Snapshot(s.Target, s.Reader);
            var data = JsonSerializer.SerializeToNode(snapshot, NodeJson.Default.NodeSnapshot);
            Check(s, ct);
            s.Observe(snapshot);
            return new() { ["data"] = data };
        }
        catch (Failure e) when (e.Status == 403) { await Close(); throw; }
    }

    async Task Close()
    {
        if (selected is not { } s) return;
        selected = null;
        try { await slot.DisconnectAsync(s.Reader.Lease); }
        finally { s.Socket.Dispose(); }
    }

    public async ValueTask DisposeAsync()
    {
        disposed = true;
        try { await slot.DisposeAsync(); }
        finally { selected?.Socket.Dispose(); selected = null; }
    }
}
