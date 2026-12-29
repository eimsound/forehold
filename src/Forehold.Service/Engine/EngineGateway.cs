using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Forehold.Application;
using Forehold.Connections;
using Forehold.Diagnostics;
using Forehold.Hosting;
using Forehold.Runtime;

namespace Forehold.Service;

internal sealed partial class EngineGateway(ServerProfiles profiles, TimeProvider? clock = null,
    IWebStreamIssuer? issuer = null) : IAsyncDisposable
{
    readonly DesktopSlot slot = new(new TaskRegistry(0));
    sealed record Selection(EngineSession Reader, string Socket)
    {
        public string Session => Reader.Lease.Generation.ToString();
        public Dictionary<string, SelectionRow> Rows = [];
        public HashSet<string> Images = [];
        public Instance? Attempt;
        public string? ObservedIdentity;
        public readonly System.Collections.Concurrent.ConcurrentDictionary<StreamPermit, byte> Streams = new();
    }
    // Retain only what is needed to bind a detail read or compare a later
    // lifecycle preview. In particular, do not keep port arrays per tab.
    sealed record SelectionRow(Instance Source, ImmutableArray<string> Names,
        string? State, bool Managed, string? Execution = null);
    Selection? selected;

    static string Field(JsonObject data, string name, int limit = 128) =>
        data[name] is JsonValue v && v.TryGetValue<string>(out var text) && text.Length > 0 && text.Length <= limit
            ? text : throw new Failure(400);

    void CheckSocket(Selection s)
    {
        profiles.Check(s.Reader.Lease.Profile);
        if (s.Reader.OperationFingerprint() != s.Socket) throw new Failure(403);
    }

    async Task<string> Identity(Selection s, CancellationToken ct)
    {
        CheckSocket(s);
        var identity = await s.Reader.EngineIdentityAsync(ct);
        CheckSocket(s);
        if (identity.Length > 2048 ||
            s.ObservedIdentity != null && identity != s.ObservedIdentity)
        {
            foreach (var stream in s.Streams.Keys) stream.Revoke();
            throw new Failure(403);
        }
        s.ObservedIdentity ??= identity;
        return identity;
    }

    async Task<JsonObject> Open(JsonObject request, CancellationToken ct)
    {
        await Close();
        var kind = Field(request, "kind");
        var profile = profiles.Resolve(request, kind);
        try
        {
            var reader = await slot.OpenEngineAsync(profile, new EngineReview(profile), ct);
            var s = new Selection(reader, reader.OperationFingerprint());
            CheckSocket(s);
            selected = s;
            return new()
            {
                ["session"] = s.Session, ["api"] = reader.ApiVersion.ToString(),
                ["actions"] = new JsonArray(Enum.GetNames<RuntimeAction>().Select(a => (JsonNode)a).ToArray()),
                ["scopes"] = new JsonArray("follow", "exec"), ["createOptions"] = true
            };
        }
        catch { await Close(); throw; }
    }

    public async Task<JsonObject> Handle(string action, JsonObject request, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            if (action == "open") return await Open(request, ct);
            if (selected is not { } s || Field(request, "session") != s.Session) throw new Failure(409);
            if (action == "close") { await Close(); return new(); }
            if (action == "discard")
            {
                var id = Field(request, "review");
                if (review?.Id == id || terminalReview?.Id == id) await Discard();
                return new();
            }
            if (action == "exec-confirm") return await ConfirmExec(s, request, ct);
            CheckSocket(s);
            if (action == "follow") return await Follow(s, request, ct);
            if (action == "exec-review") return await ReviewExec(s, request, ct);
            if (action == "confirm") return await Confirm(s, request, ct);
            if (action == "review") return await ReviewTarget(s, request, ct);
            if (action == "preview") return await Preview(s, request, ct);
            if (action == "identity") return new() { ["identity"] = await Identity(s, ct) };

            if (action is not ("containers" or "images" or "volumes" or "networks" or "pods" or "overview" or "logs" or "metrics"))
                throw new Failure(404);
            var result = await Read(s, action, request, ct);
            CheckSocket(s);
            return result;
        }
        catch (ContainerIOException e)
        {
            throw new Failure(e.Reason switch
            {
                ContainerIOFailure.Denied => 403,
                ContainerIOFailure.AttemptChanged or ContainerIOFailure.Expired => 409,
                _ => 502
            });
        }
        catch (Failure) { throw; }
        catch (EngineDataLimitException) { throw new Failure(413); }
        catch (OperationCanceledException) { throw new Failure(408); }
        catch (UnauthorizedAccessException) { throw new Failure(403); }
        catch (NotSupportedException) { throw new Failure(501); }
        catch (System.Text.Json.JsonException) { throw new Failure(400); }
        catch (ArgumentException) { throw new Failure(400); }
        catch (InvalidOperationException) { throw new Failure(409); }
        catch (KeyNotFoundException) { throw new Failure(409); }
        catch (Exception) { throw new Failure(502); }
    }

    void Retire()
    {
        var previous = selected;
        selected = null;
        if (previous != null)
            foreach (var stream in previous.Streams.Keys) stream.Revoke();
    }

    async Task Close()
    {
        Retire();
        try { await Discard(); }
        finally { if (slot.Current is { } lease) await slot.DisconnectAsync(lease); }
    }

    public async ValueTask DisposeAsync()
    {
        Retire();
        try { await Discard(); }
        finally { await slot.DisposeAsync(); }
    }
}
