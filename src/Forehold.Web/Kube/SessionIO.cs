using System.Text.Json.Nodes;
using Forehold.Application;
using Forehold.Clusters;
using Forehold.Connections;
using Forehold.Hosting;
using System.Text.Json;

namespace Forehold.Desktop.Cluster;

internal sealed partial class SessionIO(SessionLease lease, string remote, TaskRegistry tasks, Session selection) : IClusterIO
{
    internal WebChannel Channel { get; } = WebChannel.For(tasks);
    public SessionLease Lease => lease;
    string? review;
    Choice[] choices = [];

    async Task<JsonObject> Post(string action, JsonObject request, CancellationToken token = default)
    {
        Lease.ThrowIfExpired();
        request["lease"] = remote;
        var route = "kube/" + action;
        using var operation = tasks.Start(Lease, route);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(operation.Token, token);
        try
        {
            var result = await Channel.Post(route, request, cancel.Token);
            operation.Complete(Status(result) switch
            {
                State.Ok or State.Stopped => Outcome.Confirmed,
                State.Changed or State.Unchanged when action == "check-changes" => Outcome.Confirmed,
                State.Submitted => Outcome.Unconfirmed,
                State.Uncertain or State.Interrupted => Outcome.Unknown,
                _ => Outcome.Rejected
            });
            return result;
        }
        catch
        {
            // A lost start response can leave an unobserved listener. Revocation
            // makes the shell disconnect the matching server lease.
            if (action == "start") selection.Invalidate(Lease);
            if ((cancel.IsCancellationRequested || Channel.Lifetime.IsCancellationRequested) &&
                action is not ("confirm" or "start" or "stop" or "save-yaml" or "workload-confirm"))
                operation.Complete(Outcome.Canceled);
            throw;
        }
    }

    static State Status(JsonObject response) => Enum.Parse<State>((string)response["state"]!);
    internal async Task<State> Approve(CancellationToken token)
    {
        var state = Status(await Post("approve", new(), token));
        Lease.ThrowIfExpired();
        return state;
    }

    public Task<Reply> ReadAsync(Request request) => Read(request, false);
    public Task<Reply> ReadRelatedAsync(Request request) => Read(request, true);

    public Task<Reply> RelatedAsync(Request collection, Reference parent)
    {
        var query = collection.Clone();
        query.Source = parent;
        return Read(query, true);
    }

    async Task<Reply> Read(Request request, bool related)
    {
        var action = related ? "related" : request.Operation switch
        {
            Operation.Discover => request.Version == "" ? "groups" : "discover",
            Operation.List => "list", Operation.Detail => "detail", Operation.Lookup => "lookup",
            Operation.CheckChanges => "check-changes", Operation.Metrics => "metrics", _ => throw new NotSupportedException()
        };
        var body = new JsonObject
        {
            ["group"] = request.Group, ["version"] = request.Version, ["resource"] = request.Resource,
            ["scope"] = request.Scope.ToString(), ["namespace"] = request.Namespace
        };
        if (request.Operation == Operation.CheckChanges)
        {
            body["watchId"] = request.WatchId;
            try { return new Reply { State = Status(await Post(action, body)) }; }
            catch (HttpRequestException e) when (e.StatusCode is System.Net.HttpStatusCode.Conflict or
                System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.Unauthorized)
            {
                selection.Invalidate(Lease);
                return new Reply { State = State.Unauthorized };
            }
        }
        body["name"] = request.Name;
        body["uid"] = request.Uid;
        if (related && request.Source != null) body["parent"] = Target(request.Source);
        var result = await Post(action, body);
        var reply = new Reply { State = Status(result), WatchId = (string?)result["watchId"] ?? "" };
        if (reply.State != State.Ok) return reply;
        if (action == "groups")
            reply.GroupVersions.AddRange(result["versions"]!.AsArray().Select(v => (string)v!));
        else if (action == "discover")
            foreach (var item in result["resources"]!.AsArray())
            {
                var resource = new Clusters.Resource { Name = (string)item!["name"]!, Kind = (string)item["kind"]!,
                    Namespaced = (bool)item["namespaced"]! };
                resource.Verbs.AddRange(item["verbs"]!.AsArray().Select(v => (string)v!));
                reply.Resources.Add(resource);
            }
        else
        {
            reply.Rows.AddRange(result["rows"].Deserialize(KubeWire.Rows) ?? throw new InvalidDataException());
        }
        return reply;
    }

    public async Task<(State State, Diagnostics.LogEntry? Entry)> LogsAsync(PodSnapshot snapshot, bool previous)
    {
        var source = snapshot.Overview.Evidence.Source;
        if (source.Generation != lease.Generation || source.Profile != lease.ProfileId.ToString())
            throw new InvalidOperationException();
        var count = snapshot.Overview.Restarts!.Value;
        var result = await Post("logs", new()
        {
            ["name"] = snapshot.Name, ["uid"] = source.WorkloadId, ["namespace"] = snapshot.Namespace,
            ["container"] = snapshot.Container, ["init"] = snapshot.Init, ["previous"] = previous,
            ["restarts"] = count, ["runtime"] = snapshot.RuntimeId ?? "", ["last"] = snapshot.LastRuntimeId ?? ""
        });
        var state = Status(result);
        if (state != State.Ok) return (state, null);
        if (previous) source = new(source.Profile, source.Generation, source.WorkloadId,
            snapshot.LastRuntimeId ?? $"{snapshot.Container}/{count - 1}");
        return (state, new(source, DateTimeOffset.FromUnixTimeMilliseconds((long)result["received"]!), null,
            Diagnostics.Channel.Combined, (string)result["text"]!, null));
    }

    static JsonObject Target(Reference r) => new()
    {
        ["kind"] = r.Kind, ["namespace"] = r.Namespace, ["name"] = r.Name, ["uid"] = r.Uid
    };

    static Reference Parse(JsonNode? item) => new()
    {
        Kind = (string)item!["kind"]!, Namespace = (string)item["namespace"]!,
        Name = (string)item["name"]!, Uid = (string)item["uid"]!
    };

    public Task<Reply> PreviewAsync(Reference source, int replicas) => PreviewScale(source, replicas, null);

    public Task<Reply> PreviewScaleAsync(ManifestTarget target, int replicas) =>
        PreviewScale(new() { Name = target.Name, Namespace = target.Namespace, Uid = target.Uid, Kind = target.Kind }, replicas, target);

    async Task<Reply> PreviewScale(Reference source, int replicas, ManifestTarget? target)
    {
        var request = Target(source);
        if (target != null)
        {
            request["resource"] = target.Resource;
            request["group"] = target.Group;
            request["version"] = target.Version;
        }
        request["replicas"] = replicas;
        var result = await Post("scale", request);
        var reply = new Reply { State = Status(result) };
        if (reply.State == State.Ok) reply.Plan = new()
        {
            Target = Parse(result["target"]), Token = (string)result["review"]!, Before = (int)result["before"]!,
            Server = (int)result["server"]!, Requested = (int)result["requested"]!,
            Revision = (string)result["revision"]!, ExpiresUnixMs = (long)result["expires"]!
        };
        return reply;
    }

    public async Task<Reply> ConfirmAsync(string ticket, bool zero)
    {
        var result = await Post("confirm", new() { ["review"] = ticket, ["zero"] = zero });
        var reply = new Reply { State = Status(result), Revision = (string?)result["revision"] ?? "" };
        if ((int?)result["replicas"] is int count) reply.Replicas = count;
        return reply;
    }

    public async Task<Reply> ResolveAsync(Reference source, uint port)
    {
        var request = Target(source);
        request["port"] = port;
        var result = await Post("resolve", request);
        var reply = new Reply { State = Status(result) };
        if (reply.State != State.Ok) return reply;
        foreach (var item in result["choices"]!.AsArray())
            reply.Choices.Add(new Choice
            {
                Source = Parse(item!["source"]), Port = (uint)item["port"]!, Pod = Parse(item["pod"]),
                Remote = (uint)item["remote"]!, Evidence = item["evidence"] is { } e ? Parse(e) : null
            });
        choices = [.. reply.Choices];
        review = (string)result["review"]!;
        return reply;
    }

    readonly Dictionary<string, string> forwardUrls = [];
    internal string ForwardUrl(string handle) =>
        forwardUrls.GetValueOrDefault(handle) ?? $"/workspace/forward/{Channel.Tab:D}/{handle}/";

    public async Task<Reply> StartAsync(Choice choice, uint local)
    {
        var index = Array.FindIndex(choices, c => ReferenceEquals(c, choice));
        if (index < 0 || local != 0) throw new ArgumentException();
        choices = [];
        var result = await Post("start", new() { ["review"] = review, ["index"] = index, ["serverLoopback"] = true });
        if ((string?)result["url"] is { } url) forwardUrls[(string)result["handle"]!] = url;
        return new() { State = Status(result), Address = "127.0.0.1",
            LocalPort = (uint?)result["port"] ?? 0, Token = (string?)result["handle"] ?? "" };
    }

    public async Task<Reply> StopAsync(string ticket)
    {
        var state = Status(await Post("stop", new() { ["handle"] = ticket }));
        if (state is State.Stopped or State.Missing) forwardUrls.Remove(ticket);
        return new() { State = state };
    }

    internal async Task<HashSet<string>> Running()
    {
        var result = await Post("status", new());
        var state = Status(result);
        if (state == State.Unauthorized)
        {
            // Live observes the expired lease and disconnects just this workspace.
            selection.Invalidate(Lease);
            throw new OperationCanceledException(Lease.Lifetime);
        }
        if (state != State.Ok || result["handles"] is not JsonArray handles) throw new InvalidDataException();
        return handles.Select(h => (string)h!).ToHashSet();
    }
}
