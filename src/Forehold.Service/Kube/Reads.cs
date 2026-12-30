using System.Text.Json;
using System.Text.Json.Nodes;
using Forehold.Application;
using Forehold.Clusters;
using Forehold.Diagnostics;
using Scope = Forehold.Clusters.Scope;

namespace Forehold.Service;

internal sealed partial class KubeGateway
{
    static bool ValidNamespace(string ns) => ns.Length is > 0 and <= 63 && ns[0] != '-' && ns[^1] != '-' &&
        ns.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-');

    string Namespace(JsonObject request)
    {
        var ns = String(request, "namespace", 63);
        if (!ValidNamespace(ns)) throw new Failure(403);
        return ns;
    }

    static string Segment(JsonObject request, string key)
    {
        var value = String(request, key, empty: key == "group");
        if (value.Length != 0 && (!char.IsAsciiLetterOrDigit(value[0]) ||
            !value.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '-' or '.')))
            throw new Failure(400);
        return value;
    }

    WatchQuery? watch, namespaceWatch;

    async Task<JsonObject> CheckChanges(ClusterSession owner, Request query, JsonObject request, bool namespaces,
        CancellationToken ct)
    {
        if (request.Any(pair => pair.Key is not ("lease" or "group" or "version" or "resource" or "scope" or
            "namespace" or "watchId")) || String(request, "namespace", 63, true) != query.Namespace)
            throw new Failure(400);
        if (query.Group == "metrics.k8s.io") return Result(State.Unsupported);
        query.WatchId = String(request, "watchId", 64);
        var saved = namespaces ? namespaceWatch : watch;
        if (saved == null || !saved.Matches(query)) return Result(State.Expired);

        var state = TimeProvider.System.GetElapsedTime(saved.Loaded) >= TimeSpan.FromSeconds(30)
            ? State.Expired : (await owner.ReadAsync(query, ct)).State;
        if (!owner.Active) return Result(State.Unauthorized);
        if (state is State.Changed or State.Expired or State.Missing)
        {
            StopWatch(saved);
            if (namespaces) { namespaceWatch = null; namespaceObservation = null; }
            else
            {
                watch = null;
                selection = null;
                pending = null;
                ForgetYaml();
                ForgetStreams();
            }
        }
        return Result(state);
    }

    async Task<JsonObject> Read(ClusterSession owner, string action, JsonObject request, CancellationToken ct)
    {
        var query = new Request { Operation = action switch
        {
            "groups" or "discover" => Operation.Discover, "metrics" => Operation.Metrics,
            "check-changes" or "subscribe" => Operation.CheckChanges, "detail" => Operation.Detail, "lookup" => Operation.Lookup, _ => Operation.List
        }};
        if (action != "groups")
        {
            query.Group = Segment(request, "group");
            query.Version = Segment(request, "version");
        }
        if (query.Operation != Operation.Discover)
        {
            query.Resource = Segment(request, "resource");
            query.Scope = String(request, "scope") switch
            {
                "Namespace" => Scope.Namespace,
                "All" when action is "related" or "list" or "metrics" or "check-changes" or "subscribe" => Scope.All,
                "Cluster" => Scope.Cluster,
                _ => throw new Failure(400)
            };
            if (query.Scope == Scope.Namespace) query.Namespace = Namespace(request);
            if (action is "detail" or "lookup") query.Name = String(request, "name");
            if (action == "detail") query.Uid = String(request, "uid");
            if (action == "metrics" && (query.Group != "metrics.k8s.io" || query.Version != "v1beta1" ||
                query.Resource is not ("pods" or "nodes"))) throw new Failure(400);
        }

        // Namespace picker reads are independent of the active list and action review.
        bool namespaces = (query.Group, query.Version, query.Resource) == ("", "v1", "namespaces");
        if (action == "subscribe") return await Subscribe(owner, query, request, namespaces, ct);
        if (action == "check-changes") return await CheckChanges(owner, query, request, namespaces, ct);
        bool replace = (action is "list" or "metrics") && !namespaces;
        if (action == "list" && namespaces)
        {
            StopWatch(namespaceWatch);
            namespaceWatch = null;
            namespaceObservation = null;
        }
        if (replace || action == "lookup") { StopWatch(watch); watch = null; selection = null; pending = null; }
        bool observeResource = replace || action is "lookup" or "detail";
        if (observeResource)
        {
            ForgetWorkload();
            ForgetStreams(action == "detail");
            if (action == "detail" && (query.Group, query.Version, query.Resource) == ("", "v1", "pods"))
                podPage?.Pods.Remove((query.Namespace, query.Name));
            if (action == "detail") { detailObservation = null; baseline = null; handle = null; }
            else ForgetYaml();
        }
        var reply = action == "related" && request["parent"] is JsonObject parent
            ? await owner.RelatedAsync(query, new Reference { Name = String(parent, "name"), Kind = String(parent, "kind"),
                Uid = String(parent, "uid"), Namespace = String(parent, "namespace", 63, true) }, ct)
            : await owner.ReadAsync(query, ct);
        var result = Result(reply.State);
        if (reply.State != State.Ok) return result;
        if (action == "groups")
            result["versions"] = new JsonArray(reply.GroupVersions.Select(s => (JsonNode)s).ToArray());
        else if (action == "discover")
            result["resources"] = new JsonArray(reply.Resources.Select(r => new JsonObject
            {
                ["name"] = r.Name, ["kind"] = r.Kind, ["namespaced"] = r.Namespaced,
                ["verbs"] = new JsonArray(r.Verbs.Select(s => (JsonNode)s).ToArray())
            }).ToArray());
        else
        {
            result["rows"] = JsonSerializer.SerializeToNode(reply.Rows.ToArray(), KubeWire.Rows);
            if (replace || action is "lookup" or "detail")
                RememberStreams(query, reply);
            if (action == "list" && reply.WatchId.Length is > 0 and <= 64)
            {
                var check = query.Clone();
                check.Operation = Operation.CheckChanges;
                check.WatchId = reply.WatchId;
                var saved = new WatchQuery(check, TimeProvider.System.GetTimestamp());
                if (namespaces) namespaceWatch = saved;
                else watch = saved;
                result["watchId"] = check.WatchId;
            }
            if (observeResource || namespaces && action == "list") RememberYaml(query, reply);
            if (replace) Remember(query, reply);
        }
        return result;
    }

    async Task<JsonObject> Logs(ClusterSession owner, JsonObject request, CancellationToken ct)
    {
        var ns = Namespace(request);
        var container = Segment(request, "container");
        var count = Required<long>(request, "restarts");
        var previous = Required<bool>(request, "previous");
        if (count < 0 || previous && count == 0) throw new Failure(400);
        var runtime = String(request, "runtime", 2048, true);
        var last = String(request, "last", 2048, true);
        var lease = owner.Lease;
        var source = new Instance(lease.ProfileId.ToString(), lease.Generation, String(request, "uid"),
            runtime.Length == 0 ? $"{container}/{count}" : runtime);
        // Application rechecks name, UID, container, init flag, restart count and
        // runtime IDs around the bounded tail. Never list Pods to read a single log.
        var pod = new PodSnapshot(ns, Segment(request, "name"),
            new(new(source, null, null, null, null, null), "", null, count), container, Required<bool>(request, "init"))
        {
            RuntimeId = runtime.Length == 0 ? null : runtime,
            LastRuntimeId = last.Length == 0 ? null : last
        };
        var (state, entry) = await owner.LogsAsync(pod, previous, ct);
        var result = Result(state);
        if (state == State.Ok && entry?.Text is { } text)
        {
            result["received"] = entry.Received.ToUnixTimeMilliseconds();
            result["characters"] = text.Length;
            result["text"] = text;
        }
        return result;
    }
}
