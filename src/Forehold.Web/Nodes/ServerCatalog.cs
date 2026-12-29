using System.Text.Json;
using System.Text.Json.Nodes;
using Forehold.Application;
using Forehold.Connections;
using Forehold.Desktop.Cluster;

namespace Forehold.Desktop;

internal sealed partial class DesktopFiles
{
    internal const int MaxProfiles = 1024;
    readonly Dictionary<Guid, string> nodeKeys = [];
    internal Profile[] Catalog { get; private set; }
    Profile[] selected;

    internal DesktopFiles(JsonObject response)
    {
        var profiles = response["profiles"]!.AsArray();
        var catalog = new List<Profile>();
        foreach (var item in profiles)
        {
            var key = item!["key"]!.GetValue<string>();
            var profile = item["profile"].Deserialize(WorkspaceJson.Default.Profile) ?? throw new InvalidDataException();
            if (profile.Id.ToString() != key) throw new InvalidDataException();
            if (profile.Target is SocketTarget { Kind: SocketKind.Node or SocketKind.Containerd })
                nodeKeys.Add(profile.Id, key);
            catalog.Add(profile);
        }
        selected = Catalog = [.. catalog];
    }

    internal NativeBinding ReviewNode(Profile profile)
    {
        if (!nodeKeys.TryGetValue(profile.Id, out var key) || !selected.Contains(profile))
            throw new UnauthorizedAccessException();
        return new(profile, key);
    }

    public Profile[] Load() => [.. selected];

    internal HashSet<string> KnownContexts(string path) => selected
        .Where(p => p.Target is KubeconfigTarget && p.LocalPath == path)
        .Select(p => p.Context!).ToHashSet(StringComparer.Ordinal);

    static JsonObject SaveRequest(Profile profile) =>
        new() { ["profile"] = JsonSerializer.SerializeToNode(profile, Application.WorkspaceJson.Default.Profile) };

    static JsonObject RemoveRequest(Guid id) => new() { ["key"] = id.ToString() };

    static JsonObject ImportRequest(KubePreview preview, string[] names) => new()
    {
        ["path"] = preview.File, ["fingerprint"] = preview.Fingerprint,
        ["contexts"] = new JsonArray(names.Select(n => (JsonNode)n).ToArray())
    };

    internal static Task<JsonObject> SaveAsync(Profile profile, CancellationToken token) =>
        WebApi.Post("profiles/save", SaveRequest(profile), token);

    internal static Task<JsonObject> RemoveAsync(Guid id, CancellationToken token) =>
        WebApi.Post("profiles/remove", RemoveRequest(id), token);

    internal static Task<JsonObject> DiscoverAsync(JsonObject request, CancellationToken token) =>
        WebApi.Post("profiles/discover", request, token);

    internal static Task<JsonObject> ImportAsync(KubePreview preview, string[] names, CancellationToken token) =>
        WebApi.Post("kube/import", ImportRequest(preview, names), token);

    internal async Task<(Profile[] All, Profile[] Added)> ImportAsync(KubePreview preview, string[] names)
    {
        var known = KnownContexts(preview.File);
        var response = await ImportAsync(preview, names, WebApi.PageLifetime);
        var added = new DesktopFiles(response).Catalog.Where(p => p.Target is KubeconfigTarget &&
            p.LocalPath == preview.File && names.Contains(p.Context) && known.Add(p.Context!)).ToArray();
        if (added.Length == 0) throw new InvalidOperationException();
        selected = Catalog = [.. selected, .. added];
        return (Load(), added);
    }

    public async Task<Profile[]> ChangeAsync(Profile? previous, Profile? replacement)
    {
        var all = selected.ToList();
        var index = previous == null ? all.Count : all.IndexOf(previous);
        if (index < 0) throw new InvalidOperationException();
        if (previous != null) all.RemoveAt(index);
        if (replacement != null)
        {
            if (replacement.Target == null || (previous != null && previous.Id != replacement.Id) ||
                all.Any(p => p.Id == replacement.Id)) throw new InvalidOperationException();
            all.Insert(index, replacement);
        }
        if (replacement != null) await SaveAsync(replacement, WebApi.PageLifetime);
        else await RemoveAsync(previous!.Id, WebApi.PageLifetime);
        if (previous != null) nodeKeys.Remove(previous.Id);
        if (replacement?.Target is SocketTarget { Kind: SocketKind.Node or SocketKind.Containerd })
            nodeKeys[replacement.Id] = replacement.Id.ToString();
        selected = Catalog = [.. all];
        return Load();
    }
}
