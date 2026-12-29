using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Forehold.Application;
using Forehold.Clusters;
using Forehold.Hosting;

namespace Forehold.Service;

internal sealed partial class KubeGateway
{
    sealed record Selection(long Time, Request Query, HashSet<(string Namespace, string Name, string Uid)> Rows);
    sealed record ReviewTicket(string Id, ScalePlan? Plan, Choice[]? Choices);
    sealed record Listener(string Token, Guid TaskId, CancellationTokenSource Lifetime);

    void RemoveListener(string handle)
    {
        if (!listeners.Remove(handle, out var listener)) return;
        listener.Lifetime.Cancel();
        listener.Lifetime.Dispose();
    }

    Selection? selection;
    ReviewTicket? pending;
    readonly Dictionary<string, Listener> listeners = [];
    static string Id() => Guid.NewGuid().ToString("N");

    void Remember(Request query, Reply reply)
    {
        selection = new(TimeProvider.System.GetTimestamp(), query, reply.Rows
            .Where(r => r.Revision != "" && r.Uid != "").Select(r => (r.Namespace, r.Name, r.Uid)).ToHashSet());
    }

    bool Fresh => selection != null && TimeProvider.System.GetElapsedTime(selection.Time) < TimeSpan.FromSeconds(30);

    Reference Source(JsonObject request)
    {
        pending = null;
        var ns = String(request, "namespace", 63, true);
        var name = Segment(request, "name");
        var uid = String(request, "uid");
        if (!Fresh || !selection!.Rows.Contains((ns, name, uid)))
            throw new Failure(409);
        return new() { Namespace = ns, Name = name, Uid = uid, Kind = String(request, "kind") };
    }

    async Task<JsonObject> Execute(ClusterSession owner, string action, JsonObject input, CancellationToken ct)
    {
        await CheckPin(ct);
        if (action == "aggregate-logs")
        {
            var logs = await owner.AggregateLogsAsync(Namespace(input), (string?)input["container"] ?? "",
                new((long?)input["tailLines"], (long?)input["sinceSeconds"], (bool?)input["timestamps"] ?? false,
                    (bool?)input["previous"] ?? false), (string?)input["selector"] ?? "", (string?)input["ownerUid"] ?? "", ct);
            return new() { ["state"] = "Ok", ["logs"] = new JsonArray(logs.Select(l => new JsonObject
            {
                ["pod"] = TargetInfo(l.Pod), ["state"] = l.Result.State.ToString(), ["text"] = System.Text.Encoding.UTF8.GetString(l.Result.Log.Span),
                ["diagnostic"] = l.Result.Diagnostic
            }).ToArray()) };
        }
        if (action == "evict")
        {
            if (!Required<bool>(input, "approved")) throw new Failure(403);
            if (selection?.Query is not { Group: "", Version: "v1", Resource: "pods" }) throw new Failure(409);
            var pod = Source(input);
            if (pod.Kind != "Pod") throw new Failure(400);
            if (input["revision"] != null && !FreshYaml(YamlTarget(input))) return Result(State.Expired);
            ForgetYaml();
            selection = null;
            return Result((await owner.EvictPodAsync(pod, ct)).State);
        }
        var target = YamlTarget(input);
        if (!FreshYaml(target)) return Result(State.Expired);
        ForgetYaml();
        if (action != "rollout" || !Enum.TryParse<Rollout>(String(input, "action"), true, out var operation) ||
            !Enum.IsDefined(operation)) throw new Failure(400);
        return Result((await owner.RolloutAsync(target, operation, (string?)input["template"], ct)).State);
    }

    static JsonObject TargetInfo(Reference r) => new()
    {
        ["kind"] = r.Kind, ["namespace"] = r.Namespace, ["name"] = r.Name, ["uid"] = r.Uid
    };

    async Task<JsonObject> Scale(ClusterSession owner, JsonObject request, CancellationToken ct)
    {
        var source = Source(request);
        var count = Required<int>(request, "replicas");
        if (count < 0) throw new Failure(400);
        await CheckPin(ct);
        var query = selection!.Query;
        if (request["resource"] != null && (Segment(request, "resource"), Segment(request, "group"), Segment(request, "version"))
            != (query.Resource, query.Group, query.Version)) throw new Failure(409);
        var reply = await owner.PreviewScaleAsync(new ManifestTarget
        {
            Group = query.Group, Version = query.Version, Resource = query.Resource, Kind = source.Kind,
            Namespace = source.Namespace, Name = source.Name, Uid = source.Uid
        }, count, ct);
        if (reply.State != State.Ok) return Result(reply.State);
        var plan = reply.Plan;
        if (plan?.Target == null || !plan.Target.Equals(source) || plan.Requested != count ||
            plan.Server != count || plan.Token == "") throw new Failure(409);
        pending = new(Id(), plan, null);
        return new()
        {
            ["state"] = "Ok", ["review"] = pending.Id, ["target"] = TargetInfo(plan.Target),
            ["revision"] = plan.Revision, ["before"] = plan.Before, ["requested"] = count,
            ["server"] = plan.Server, ["expires"] = plan.ExpiresUnixMs
        };
    }

    ReviewTicket Consume(JsonObject request)
    {
        if (pending == null || pending.Id != String(request, "review", 32) || !Fresh) throw new Failure(409);
        var review = pending;
        pending = null;
        return review;
    }

    async Task<JsonObject> Confirm(ClusterSession owner, JsonObject request, CancellationToken ct)
    {
        var plan = Consume(request).Plan ?? throw new Failure(409);
        bool zero = Required<bool>(request, "zero");
        if (plan.Requested == 0 && !zero) return Result(State.ZeroConfirmationRequired);
        if (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= plan.ExpiresUnixMs) return Result(State.Expired);
        selection = null;
        ForgetYaml();
        await CheckPin(ct);
        var reply = await owner.ConfirmScaleAsync(plan.Token, zero, ct);
        return new() { ["state"] = reply.State.ToString(), ["revision"] = reply.Revision,
            ["replicas"] = reply.HasReplicas ? reply.Replicas : null };
    }

    async Task<JsonObject> Resolve(ClusterSession owner, JsonObject request, CancellationToken ct)
    {
        var source = Source(request);
        var port = Required<uint>(request, "port");
        if (port is 0 or > 65535) throw new Failure(400);
        await CheckPin(ct);
        var reply = await owner.ResolveAsync(source, port, ct);
        if (reply.State != State.Ok) return Result(reply.State);
        var choices = new JsonArray();
        foreach (var c in reply.Choices)
        {
            if (!source.Equals(c.Source) || c.Port != port || c.Pod.Namespace != source.Namespace ||
                c.Evidence is { Uid.Length: > 0 } evidence && evidence.Namespace != source.Namespace) throw new Failure(409);
            choices.Add(new JsonObject
            {
                ["source"] = TargetInfo(c.Source), ["port"] = c.Port, ["pod"] = TargetInfo(c.Pod),
                ["remote"] = c.Remote, ["evidence"] = c.Evidence?.Uid.Length > 0 ? TargetInfo(c.Evidence) : null
            });
        }
        pending = new(Id(), null, [.. reply.Choices]);
        return new() { ["state"] = "Ok", ["review"] = pending.Id, ["choices"] = choices };
    }

    async Task<JsonObject> Start(ClusterSession owner, JsonObject request, CancellationToken ct)
    {
        var choices = Consume(request).Choices ?? throw new Failure(409);
        int index = Required<int>(request, "index");
        if ((uint)index >= choices.Length) throw new Failure(400);
        await CheckPin(ct);
        // A recently stopped port may be reused before its prior monitor retires.
        var prior = Running(owner).Select(t => t.Id).ToHashSet();
        var reply = await owner.StartForwardAsync(choices[index], 0, ct);
        if (reply.State != State.Ok) return Result(reply.State);
        var operation = Running(owner).SingleOrDefault(t => !prior.Contains(t.Id) &&
            t.Target == $"forward 127.0.0.1:{reply.LocalPort}");
        if (operation == null || reply.Address != "127.0.0.1" || reply.LocalPort is 0 or > 65535 || reply.Token == "")
        {
            await Close();
            throw new Failure(502);
        }
        var handle = Id();
        var lifetime = CancellationTokenSource.CreateLinkedTokenSource(owner.Lease.Lifetime);
        listeners.Add(handle, new(reply.Token, operation.Id, lifetime));
        var url = (streams as IForwardRegistry)?.Register(handle, (int)reply.LocalPort, lifetime.Token, () =>
            owner.Active && tasks.Snapshot().Any(t => t.Id == operation.Id && t.State == Outcome.Running));
        return new() { ["state"] = "Ok", ["handle"] = handle, ["port"] = reply.LocalPort, ["url"] = url };
    }

    TaskSnapshot[] Running(ClusterSession owner)
    {
        var active = tasks.Snapshot().Where(t => t.Generation == owner.Lease.Generation &&
            t.State is Outcome.Running or Outcome.CancelRequested).ToArray();
        var ids = active.Select(t => t.Id).ToHashSet();
        foreach (var pair in listeners)
            if (!ids.Contains(pair.Value.TaskId)) RemoveListener(pair.Key);
        return active;
    }

    JsonObject Status(ClusterSession owner)
    {
        Running(owner);
        return new() { ["state"] = "Ok", ["handles"] = new JsonArray(listeners.Keys.Select(s => (JsonNode)s).ToArray()) };
    }

    async Task<JsonObject> Stop(ClusterSession owner, JsonObject request, CancellationToken ct)
    {
        var handle = String(request, "handle", 32);
        if (!listeners.TryGetValue(handle, out var listener)) return Result(State.Missing);
        listener.Lifetime.Cancel();
        var reply = await owner.StopForwardAsync(listener.Token, ct);
        if (reply.State is State.Stopped or State.Missing or State.Interrupted) RemoveListener(handle);
        return Result(reply.State);
    }
}
