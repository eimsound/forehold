using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Forehold.Clusters;

internal static class Fields
{
    internal static string S(this JsonNode? node, string key) => node?[key]?.ToString() ?? "";
    internal static JsonArray Items(this JsonNode? node, string key) => node?[key] as JsonArray ?? [];
    internal static bool Yes(this JsonNode? node, string key) => bool.TryParse(node.S(key), out var value) && value;
    internal static long? Number(this JsonNode? node, string key) =>
        long.TryParse(node.S(key), CultureInfo.InvariantCulture, out var value) ? value : null;

    internal static string Segment(string value) =>
        value is "" or "." or ".." || value.IndexOfAny(['/', '\\', '%']) >= 0
            ? throw new KubeError(State.Invalid, $"Invalid path segment '{value}'")
            : Uri.EscapeDataString(value);
    internal static string Root(string group, string version) =>
        (group.Length == 0 ? "/api/" : "/apis/" + Segment(group) + "/") + Segment(version);
    internal static string Collection(string group, string version, string resource, string ns) =>
        Root(group, version) + (ns == "" ? "" : "/namespaces/" + Segment(ns)) + "/" + Segment(resource);
    internal static string PathFor(this ManifestTarget t) => Collection(t.Group, t.Version, t.Resource, t.Namespace) + "/" + Segment(t.Name);
    internal static void Verify(this JsonNode node, string uid, string revision = "")
    {
        if (uid != "" && node["metadata"].S("uid") != uid) throw new KubeError(State.Changed, "UID changed");
        if (revision != "" && node["metadata"].S("resourceVersion") != revision) throw new KubeError(State.Conflict, "Resource version changed");
    }
}

internal sealed record KubeConfig(Candidate Candidate, JsonNode Cluster, JsonNode User)
{
    internal static (Reply Reply, KubeConfig? Selected) Load(Request request)
    {
        const int limit = 1024 * 1024;
        var maps = new Dictionary<(string, string), JsonNode>();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var files = request.File != "" ? request.File : Environment.GetEnvironmentVariable("KUBECONFIG");
        if (string.IsNullOrEmpty(files)) files = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".kube", "config");
        var paths = files.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Select(Path.GetFullPath).Distinct().ToArray();
        int remaining = limit;
        foreach (var path in paths)
        {
            if (paths.Length > 1 && !File.Exists(path)) continue;
            using var file = File.OpenRead(path);
            if (file.Length > remaining) throw new KubeError(State.Limit, "kubeconfig exceeds 1 MiB");
            var data = new byte[(int)file.Length];
            file.ReadExactly(data);
            remaining -= data.Length;
            hash.AppendData(Encoding.UTF8.GetBytes(path + "\0"));
            hash.AppendData(data);
            hash.AppendData([0]);
            var root = KubeYaml.Parse(new UTF8Encoding(false, true).GetString(data).TrimStart('\uFEFF'), true);
            if (root.S("kind") != "Config" || root.S("apiVersion") != "v1") throw new InvalidDataException("Expected v1 Config");
            foreach (var key in new[] { "cluster", "user", "context" })
            foreach (var entry in root.Items(key + "s"))
            {
                var name = entry.S("name");
                if (name == "") throw new InvalidDataException("Missing kubeconfig name");
                var value = entry![key] ?? new JsonObject();
                if (!maps.TryAdd((key, name), value)) continue;
                var directory = Path.GetDirectoryName(path)!;
                if (key == "user" && value["exec"] is { } plugin &&
                    plugin.S("command") is { Length: > 0 } command && command.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]) >= 0)
                    plugin["command"] = Path.GetFullPath(command, directory);
                foreach (var field in new[] { "certificate-authority", "client-certificate", "client-key", "tokenFile" })
                    if (value.S(field) is { Length: > 0 } relative)
                        value[field] = Path.GetFullPath(relative, directory);
            }
        }
        if (remaining == limit) throw new FileNotFoundException(files);
        Reply reply = new() { State = State.Ok, Fingerprint = hash.GetHashAndReset() };
        KubeConfig? selected = null;
        foreach (var ((kind, name), ctx) in maps)
        {
            if (kind != "context") continue;
            var cluster = maps.GetValueOrDefault(("cluster", ctx.S("cluster")));
            var user = maps.GetValueOrDefault(("user", ctx.S("user")));
            var server = cluster.S("server");
            bool valid = Uri.TryCreate(server, UriKind.Absolute, out var url) && url.Scheme is "https" or "http" &&
                url.UserInfo == "" && url.Query == "" && url.Fragment == "";
            var candidate = new Candidate
            {
                Context = name, Cluster = ctx.S("cluster"), User = ctx.S("user"), Namespace = ctx.S("namespace"),
                Server = valid ? server : "", EmbeddedCa = cluster.S("certificate-authority-data") != "",
                Supported = valid && (user != null || ctx.S("user") == "") && user?["auth-provider"] == null &&
                    user.S("username") == "" && user.S("password") == "" && user.S("as") == "" &&
                    user.S("as-uid") == "" && user.Items("as-groups").Count == 0
            };
            reply.Candidates.Add(candidate);
            if (name == request.Context && candidate.Supported) selected = new(candidate, cluster!, user ?? new JsonObject());
        }
        return (reply, selected);
    }
}
