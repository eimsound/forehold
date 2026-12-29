using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using static Forehold.Clusters.Fields;

namespace Forehold.Clusters;

public enum Propagation { Background, Foreground, Orphan }
public enum Rollout { Restart, Pause, Resume, Rollback }

public sealed partial class ClusterClient
{
    public Task<Reply> UpdateManifestAsync(ManifestTarget target, string yaml, CancellationToken ct = default) =>
        SaveManifestAsync(target, yaml, ct);

    public Task<Reply> CreateAsync(string yaml, bool dryRun = false, CancellationToken ct = default) =>
        RunAsync((s, token) => s.Writes.MutateAsync(WorkloadAction.Create, null, yaml, dryRun, default, token), ct);

    public Task<Reply> ApplyAsync(string yaml, bool dryRun = false, CancellationToken ct = default) =>
        RunAsync((s, token) => s.Writes.MutateAsync(WorkloadAction.Apply, null, yaml, dryRun, default, token), ct);

    public Task<Reply> DeleteAsync(ManifestTarget target, Propagation policy = Propagation.Background, bool dryRun = false, CancellationToken ct = default) =>
        RunAsync((s, token) => s.Writes.MutateAsync(WorkloadAction.Delete, target.Clone(), "", dryRun, policy, token), ct);

    public Task<Reply> EvictAsync(Reference pod, CancellationToken ct = default) =>
        RunAsync((s, token) => s.Writes.EvictAsync(pod.Clone(), token), ct);

    /// <summary>For rollback, supply the PodTemplateSpec from the selected controller revision.</summary>
    public Task<Reply> RolloutAsync(ManifestTarget target, Rollout action, string? template = null, CancellationToken ct = default) =>
        RunAsync((s, token) => s.Writes.RolloutAsync(target.Clone(), action, template, token), ct);
}

internal sealed class KubeWrites(KubeTransport http, KubeDiscovery discovery, string defaultNs)
{
    sealed record Pending(ManifestTarget Target, Request Request, long Until);
    readonly ConcurrentDictionary<string, Pending> pending = new();
    static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    string Remember(ManifestTarget t, Request q, long deadline)
    {
        foreach (var pair in pending)
            if (pair.Value.Until <= Now) pending.TryRemove(pair.Key, out _);
        if (pending.Count >= 256) throw new KubeError(State.Limit, "Too many pending confirmations");
        var id = Guid.NewGuid().ToString("N");
        pending[id] = new(t.Clone(), q.Clone(), deadline);
        return id;
    }

    internal async Task<Reply> RunAsync(Request q, CancellationToken ct)
    {
        switch (q.Operation)
        {
            case Operation.ReadManifest:
            case Operation.DryRunManifest:
            case Operation.SaveManifest:
                return await ManifestAsync(q, ct);
            case Operation.PreviewScale:
                return await ScaleAsync(q, null, ct);
            case Operation.ConfirmScale:
            case Operation.ConfirmWorkload:
                if (!pending.TryGetValue(q.Token, out var plan) || plan.Until <= Now ||
                    (plan.Request.Operation == Operation.PreviewScale) != (q.Operation == Operation.ConfirmScale))
                    return new() { State = State.Expired };
                if (q.Operation == Operation.ConfirmScale && plan.Request.Replicas == 0 && !q.ConfirmZero)
                    return new() { State = State.ZeroConfirmationRequired };
                if (!pending.TryRemove(q.Token, out _)) return new() { State = State.Expired };
                if (q.Operation == Operation.ConfirmScale) return await ScaleAsync(plan.Request, plan.Target, ct);
                return await MutateAsync(plan.Request.WorkloadAction, plan.Target, plan.Request.Yaml, false, default, ct);
            case Operation.PrepareWorkload:
            case Operation.PreviewWorkload:
                var t = q.Manifest ?? await TargetAsync(KubeYaml.Parse(q.Yaml), ct);
                WorkloadPreview preview = new() { Action = q.WorkloadAction, Target = t, ExpiresUnixMs = Now + 60000 };
                if (q.Operation == Operation.PreviewWorkload)
                {
                    if (q.WorkloadAction != WorkloadAction.Create)
                    {
                        var before = await http.JsonAsync(t.PathFor(), ct);
                        before.Verify(t.Uid, t.Revision);
                        preview.BeforeYaml = KubeYaml.Manifest(before);
                    }
                    var dry = await MutateAsync(q.WorkloadAction, t, q.Yaml, true, default, ct);
                    if (q.WorkloadAction != WorkloadAction.Delete) preview.AfterYaml = dry.Yaml;
                }
                preview.Token = Remember(t, q, preview.ExpiresUnixMs);
                return new() { State = State.Ok, WorkloadPreview = preview };
            default: return new() { State = State.Invalid };
        }
    }

    async Task<Reply> ScaleAsync(Request q, ManifestTarget? pin, CancellationToken ct)
    {
        var o = q.Source;
        if (q.Replicas < 0 || o == null || o.Uid == "") throw new InvalidDataException("Expected target UID and replica count");
        var target = pin ?? new ManifestTarget { Group = q.Resource == "" ? "apps" : q.Group,
            Version = q.Version == "" ? "v1" : q.Version, Namespace = o.Namespace, Name = o.Name, Uid = o.Uid, Kind = o.Kind,
            Resource = q.Resource != "" ? q.Resource : o.Kind switch
            {
                "StatefulSet" => "statefulsets", "ReplicaSet" => "replicasets", "Deployment" => "deployments",
                _ => throw new InvalidDataException("Specify a scale resource")
            } };
        var path = target.PathFor() + "/scale";
        var scale = await http.JsonAsync(path, ct);
        string rv = scale["metadata"].S("resourceVersion");
        if (rv == "" || scale["metadata"].S("uid") != o.Uid || pin != null && rv != pin.Revision)
            return new() { State = State.Conflict };
        target.Revision = rv;
        var before = checked((int)(scale["spec"].Number("replicas") ?? 0));
        (scale["spec"] ??= new JsonObject())["replicas"] = q.Replicas;
        var result = await http.JsonAsync(path + "?fieldManager=forehold" + (pin == null ? "&dryRun=All" : ""), ct, HttpMethod.Put, scale);
        result.Verify(o.Uid);
        int server = checked((int)(result["spec"].Number("replicas") ?? 0));
        if (pin != null) return new() { State = State.Submitted, Replicas = server, Revision = result["metadata"].S("resourceVersion") };
        long until = Now + 60000;
        return new() { State = State.Ok, Plan = new() { Target = o, Before = before, Requested = q.Replicas, Server = server,
            Revision = rv, Token = Remember(target, q, until), ExpiresUnixMs = until } };
    }

    async Task<ManifestTarget> TargetAsync(JsonNode obj, CancellationToken ct)
    {
        var gv = obj.S("apiVersion").Split('/');
        var kind = obj.S("kind");
        var type = await discovery.ResolveAsync(gv.Length == 1 ? "" : gv[0], gv[^1], kind, ct);
        var ns = obj["metadata"].S("namespace");
        return new() { Group = type.Group, Version = type.Version, Kind = kind, Resource = type.Resource,
            Namespace = type.Namespaced && ns == "" ? defaultNs == "" ? "default" : defaultNs : ns, Name = obj["metadata"].S("name") };
    }

    static void Bind(JsonNode obj, ManifestTarget t, bool update)
    {
        KubeYaml.StripServerFields(obj);
        var m = obj["metadata"] ?? throw new InvalidDataException("Missing metadata");
        if (m.S("name") != t.Name || m.S("namespace") != "" && m.S("namespace") != t.Namespace ||
            t.Kind != "" && obj.S("kind") != t.Kind || obj.S("apiVersion") != (t.Group == "" ? t.Version : t.Group + "/" + t.Version))
            throw new KubeError(State.Conflict, "Manifest identity mismatch");
        if (update && (t.Uid == "" || t.Revision == "")) throw new InvalidDataException("Expected UID and resourceVersion");
        if (t.Namespace != "") m["namespace"] = t.Namespace;
        foreach (var (key, pin) in new[] { ("uid", t.Uid), ("resourceVersion", t.Revision) })
        {
            if (pin == "") continue;
            if (m.S(key) != "" && m.S(key) != pin) throw new KubeError(State.Conflict, $"Changed {key}");
            m[key] = pin;
        }
    }

    async Task<Reply> ManifestAsync(Request q, CancellationToken ct)
    {
        var t = q.Manifest ?? throw new InvalidDataException("Missing manifest target");
        var path = t.PathFor();
        if (q.Operation == Operation.ReadManifest)
        {
            var obj = await http.JsonAsync(path, ct);
            obj.Verify(t.Uid, t.Revision);
            return Result(t, obj, true);
        }
        var body = KubeYaml.Parse(q.Yaml);
        Bind(body, t, true);
        bool dry = q.Operation == Operation.DryRunManifest;
        var result = await http.JsonAsync(path + (dry ? "?dryRun=All" : ""), ct, HttpMethod.Put, body);
        result.Verify(t.Uid);
        return Result(t, result, dry);
    }

    static Reply Result(ManifestTarget target, JsonNode obj, bool dry)
    {
        var t = target.Clone();
        var m = obj["metadata"];
        if (m.S("uid") != "") t.Uid = m.S("uid");
        if (m.S("resourceVersion") != "") t.Revision = m.S("resourceVersion");
        if (m.S("name") != "") t.Name = m.S("name");
        return new() { State = dry ? State.Ok : State.Submitted, Revision = t.Revision, Yaml = KubeYaml.Manifest(obj),
            ManifestEditable = true, SubmittedTarget = dry ? null : t };
    }

    internal async Task<Reply> MutateAsync(WorkloadAction action, ManifestTarget? target, string yaml, bool dry, Propagation policy, CancellationToken ct)
    {
        var body = action == WorkloadAction.Delete ? null : KubeYaml.Parse(yaml);
        var t = target ?? await TargetAsync(body!, ct);
        var path = Collection(t.Group, t.Version, t.Resource, t.Namespace);
        var query = "?fieldManager=forehold" + (dry ? "&dryRun=All" : "");
        if (action == WorkloadAction.Delete)
        {
            if (t.Uid == "") throw new InvalidDataException("Missing delete UID");
            var preconditions = new JsonObject { ["uid"] = t.Uid };
            if (t.Revision != "") preconditions["resourceVersion"] = t.Revision;
            var options = new JsonObject { ["apiVersion"] = "v1", ["kind"] = "DeleteOptions", ["preconditions"] = preconditions };
            if (policy != default) options["propagationPolicy"] = policy.ToString();
            if (dry) options["dryRun"] = new JsonArray("All");
            await http.JsonAsync(t.PathFor() + (dry ? "?dryRun=All" : ""), ct, HttpMethod.Delete, options);
            // The finalizing object can already have a newer revision than the reviewed target.
            return new() { State = dry ? State.Ok : State.Submitted, Revision = t.Revision, SubmittedTarget = dry ? null : t.Clone() };
        }

        Bind(body!, t, false);
        var result = action switch
        {
            WorkloadAction.Create => await http.JsonAsync(path + query, ct, HttpMethod.Post, body),
            WorkloadAction.Apply => await http.JsonAsync(t.PathFor() + query + "&force=false", ct, HttpMethod.Patch, body, "application/apply-patch+yaml"),
            _ => throw new InvalidDataException("Expected create, apply or delete")
        };
        return Result(t, result, dry);
    }

    internal async Task<Reply> EvictAsync(Reference pod, CancellationToken ct)
    {
        if (pod.Uid == "") throw new InvalidDataException("Missing eviction UID");
        var body = new JsonObject { ["kind"] = "Eviction", ["apiVersion"] = "policy/v1",
            ["metadata"] = new JsonObject { ["name"] = pod.Name, ["namespace"] = pod.Namespace },
            ["deleteOptions"] = new JsonObject { ["preconditions"] = new JsonObject { ["uid"] = pod.Uid } } };
        await http.JsonAsync(Collection("", "v1", "pods", pod.Namespace) + "/" + Segment(pod.Name) + "/eviction", ct, HttpMethod.Post, body);
        return new() { State = State.Submitted };
    }

    internal async Task<Reply> RolloutAsync(ManifestTarget target, Rollout action, string? template, CancellationToken ct)
    {
        if (target.Uid == "" || target.Revision == "") throw new InvalidDataException("Missing rollout UID or revision");
        var obj = await http.JsonAsync(target.PathFor(), ct);
        obj.Verify(target.Uid, target.Revision);
        var spec = obj["spec"]!;
        switch (action)
        {
            case Rollout.Restart:
                var metadata = spec["template"]!["metadata"] ??= new JsonObject();
                var annotations = metadata["annotations"] ??= new JsonObject();
                annotations["kubectl.kubernetes.io/restartedAt"] = DateTimeOffset.UtcNow.ToString("O");
                break;
            case Rollout.Pause: case Rollout.Resume: spec["paused"] = action == Rollout.Pause; break;
            case Rollout.Rollback: spec["template"] = KubeYaml.Parse(template ?? throw new InvalidDataException("Missing revision template")); break;
            default: throw new ArgumentOutOfRangeException(nameof(action));
        }
        return Result(target, await http.JsonAsync(target.PathFor(), ct, HttpMethod.Put, obj), false);
    }
}
