using Forehold.Clusters.Discovery;
using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using static Forehold.Clusters.Fields;

namespace Forehold.Clusters;


internal sealed class KubeDiscovery(KubeTransport http)
{
    readonly ConcurrentDictionary<(string, string), ApiGroup> known = new();

    internal async Task<Reply> DiscoverAsync(Request q, CancellationToken ct)
    {
        Reply reply = new() { State = State.Ok };
        if (q.Version != "")
        {
            var api = await VersionAsync(q.Group, q.Version, ct);
            reply.ApiGroups.Add(api);
            foreach (var t in api.Resources)
            {
                var resource = new Resource { Name = t.Resource, Kind = t.Kind, Namespaced = t.Namespaced };
                resource.Verbs.AddRange(t.Verbs);
                reply.Resources.Add(resource);
            }
            return reply;
        }
        List<(string Group, string Version)> versions = [];
        foreach (string root in new[] { "/api", "/apis" })
        {
            try
            {
                var data = await http.JsonAsync(root, ct);
                if (root == "/api")
                    foreach (var v in data.Items("versions")) versions.Add(("", v!.ToString()));
                else foreach (var g in data.Items("groups"))
                {
                    foreach (var version in g.Items("versions").Prepend(g?["preferredVersion"]))
                        if (version.S("version") != "") versions.Add((g.S("name"), version.S("version")));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { reply.ApiGroups.Add(Failed(root, "", ex)); }
        }
        using var slots = new SemaphoreSlim(6);
        var groups = await Task.WhenAll(versions.Distinct().Select(async pair =>
        {
            await slots.WaitAsync(ct);
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                return await VersionAsync(pair.Group, pair.Version, timeout.Token);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested) { return Failed(pair.Group, pair.Version, ex); }
            finally { slots.Release(); }
        }));
        reply.ApiGroups.AddRange(groups);
        foreach (var g in groups) reply.GroupVersions.Add(g.Group == "" ? g.Version : $"{g.Group}/{g.Version}");
        if (!groups.Any(g => g.State == State.Ok)) reply.State = reply.ApiGroups.FirstOrDefault()?.State ?? State.Unavailable;
        return reply;
    }

    static ApiGroup Failed(string group, string version, Exception ex) => new(group, version, KubeError.Failure(ex).State, [], ex.Message);

    async Task<ApiGroup> VersionAsync(string group, string version, CancellationToken ct)
    {
        var data = await http.JsonAsync(Root(group, version), ct);
        var items = data.Items("resources");
        var names = items.Select(r => r.S("name")).ToArray();
        List<ResourceType> types = [];
        foreach (var r in items)
        {
            string name = r.S("name");
            if (name.Contains('/')) continue;
            types.Add(new(group, version, r.S("kind"), name, r.Yes("namespaced"),
                r.Items("verbs").Select(v => v!.ToString()).ToArray(),
                names.Where(n => n.StartsWith(name + "/", StringComparison.Ordinal)).Select(n => n[(name.Length + 1)..]).ToArray()));
        }
        return known[(group, version)] = new(group, version, State.Ok, types);
    }

    internal async Task<ResourceType> ResolveAsync(string group, string version, string kind, CancellationToken ct)
    {
        if (!known.TryGetValue((group, version), out var api)) api = await VersionAsync(group, version, ct);
        return api.Resources.FirstOrDefault(t => t.Kind == kind) ?? throw new KubeError(State.Unsupported, $"Unknown kind {kind}");
    }
}
