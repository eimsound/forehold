using System.Text.Json;
using System.Text.Json.Nodes;
using Forehold.Application;
using Forehold.Connections;
using Forehold.Transports;

namespace Forehold.Service;

// Publish immutable snapshots only after the atomic store replacement succeeds.
internal sealed class ServerProfiles
{
    readonly Lock gate = new();
    readonly ProfileStore? store;
    volatile Profile[] current;
    public IReadOnlyList<Profile> All => current;

    public ServerProfiles(ServiceConfig config, string? directory = null)
    {
        var file = directory == null ? null : Path.Combine(directory, "profiles.json");
        if (file != null) store = new(file);
        if (File.Exists(file))
        {
            current = store!.Load();
            Validate(current);
        }
        else
        {
            current = config.Profiles ?? Discover(new(), seed: true).ToArray();
            Validate(current);
            store?.Save(current);
        }
    }

    static IEnumerable<Profile> Discover(JsonObject request, bool seed = false)
    {
        IEnumerable<Candidate> candidates;
        if ((string?)request["path"] is { } path)
        {
            using var stream = File.OpenRead(path);
            if (stream.Length > 2 * 1024 * 1024) throw new Failure(413);
            using var json = JsonDocument.Parse(stream);
            candidates = (string?)request["kind"] switch
            {
                "docker" => Discovery.DockerContexts(json.RootElement).ToArray(),
                "podman" => Discovery.PodmanConnections(json.RootElement).ToArray(),
                _ => throw new Failure(400)
            };
        }
        else
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            candidates = Discovery.Local(Path.IsPathFullyQualified(home) ? home : "/",
                Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { } dir && Path.IsPathFullyQualified(dir) ? dir : null,
                OperatingSystem.IsWindows()).Where(c => c.Presence != Presence.MissingOrInaccessible);
        }
        foreach (var candidate in candidates)
        {
            var entry = EngineReview.Reference(candidate);
            if (seed && entry.Resolve() is (SocketTarget socket, var socketPath))
                yield return Profile.ForTarget(socket, socketPath, label: candidate.Name);
            else yield return Profile.ForTarget(entry, label: candidate.Name);
        }
    }

    public static string Kind(Profile profile) => profile.Target switch
    {
        KubeconfigTarget => "cluster",
        SocketTarget socket => socket.Kind.ToString().ToLowerInvariant(),
        DiscoveredTarget d => d.Source is EngineSource.LocalDocker or EngineSource.DockerContext ? "docker" : "podman",
        _ => new EngineReview(profile).Kind.ToString().ToLowerInvariant()
    };

    public Profile Resolve(JsonObject request, string kind)
    {
        var key = (string?)request["key"];
        var path = (string?)request["path"];
        var matches = current.Where(p => (string.IsNullOrEmpty(key) || p.Id.ToString() == key) &&
            (path == null || p.LocalPath == path || p.Target is DiscoveredTarget d && d.Endpoint == path) &&
            (kind != "cluster" || p.Context == (string?)request["context"]) && Kind(p) == kind).Take(2).ToArray();
        return matches is [var match] ? match : throw new Failure(409);
    }

    public void Check(Profile profile)
    {
        if (!current.Any(p => p.Id == profile.Id && p.Target == profile.Target && p.LocalPath == profile.LocalPath &&
            p.Context == profile.Context)) throw new Failure(409);
    }

    static JsonObject Rows(IEnumerable<Profile> profiles) => new()
    {
        ["profiles"] = new JsonArray(profiles.Select(p => new JsonObject
        {
            ["key"] = p.Id.ToString(), ["kind"] = Kind(p), ["path"] = p.LocalPath, ["context"] = p.Context ?? "",
            ["namespace"] = p.PreferredNamespace ?? "", ["profile"] = JsonSerializer.SerializeToNode(p, WorkspaceJson.Default.Profile)
        }).ToArray())
    };

    static void Validate(Profile[] profiles)
    {
        if (profiles.Any(p => p?.Target == null) || profiles.DistinctBy(p => p.Id).Count() != profiles.Length)
            throw new InvalidDataException("Use unique, typed connection profiles.");
    }

    JsonObject Commit(Profile[] next)
    {
        Validate(next);
        var result = Rows(next);
        store?.Save(next);
        current = next;
        return result;
    }

    public JsonObject Import(string path, string[] names)
    {
        lock (gate)
        {
            var fullPath = Path.GetFullPath(path);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var known = current.Where(p => p.Target is KubeconfigTarget &&
                    Path.GetFullPath(p.LocalPath).Equals(fullPath, comparison))
                .Select(p => p.Context).ToHashSet(StringComparer.Ordinal);
            return Commit([.. current, .. names.Where(known.Add).Select(n => Profile.ForTarget(new KubeconfigTarget(), fullPath, n))]);
        }
    }

    public JsonObject Handle(string route, JsonObject body)
    {
        try
        {
            if (route == "profiles") return body.Count == 0 ? Rows(current) : throw new Failure(400);
            if (route == "profiles/discover") return Rows(Discover(body));
            lock (gate)
            {
                if (route == "profiles/save")
                {
                    var profile = (body["profile"] ?? body).Deserialize(WorkspaceJson.Default.Profile) ?? throw new Failure(400);
                    if (profile.Target == null) throw new Failure(400);
                    var index = Array.FindIndex(current, p => p.Id == profile.Id);
                    if (index < 0) return Commit([.. current, profile]);
                    var updated = current.ToArray();
                    updated[index] = profile;
                    return Commit(updated);
                }
                if (route == "profiles/remove")
                {
                    if (!Guid.TryParse((string?)(body["key"] ?? body["id"]), out var id)) throw new Failure(400);
                    if (!current.Any(p => p.Id == id)) throw new Failure(404);
                    return Commit(current.Where(p => p.Id != id).ToArray());
                }
            }
            throw new Failure(404);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or JsonException) { throw new Failure(400); }
    }
}
