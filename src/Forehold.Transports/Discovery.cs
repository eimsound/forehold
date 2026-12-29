using System.Text.Json;

namespace Forehold.Transports;

public enum Source { LocalDocker, LocalPodman, DockerContext, PodmanConnection }
public enum ProviderHint { Unknown, Kiri, Colima, Lima, OrbStack, RancherDesktop, Wsl, DockerDesktop, PodmanMachine }
public enum PrivilegeHint { Unknown, Rootless, Rootful }
public enum Presence { Unchecked, Present, MissingOrInaccessible }

public sealed record Candidate(Source Source, string Name, string Endpoint,
    ProviderHint Provider, PrivilegeHint Privilege, Presence Presence = Presence.Unchecked,
    uint? Uid = null, string? IdentityFile = null, string? TlsDirectory = null,
    bool? SkipTlsVerify = null);

public static class Discovery
{
    public static IEnumerable<Candidate> Local(string home, string? runtimeDirectory,
        bool windows, Func<string, bool>? exists = null)
    {
        if (windows)
        {
            yield return new(Source.LocalDocker, "docker_engine", "npipe:////./pipe/docker_engine",
                ProviderHint.Unknown, PrivilegeHint.Unknown);
            yield break;
        }

        exists ??= File.Exists;
        Candidate Socket(Source source, string path, PrivilegeHint level, ProviderHint provider = ProviderHint.Unknown)
        {
            if (!path.StartsWith('/') || path.StartsWith("//", StringComparison.Ordinal) || OperatingSystem.IsWindows())
                throw new ArgumentException("Expected a local Unix path.");
            var endpoint = "unix://" + new Uri(path).AbsolutePath;
            Level(path, out var uid);
            return new(source, path, endpoint, provider, level,
                exists(path) ? Presence.Present : Presence.MissingOrInaccessible, uid);
        }

        yield return Socket(Source.LocalDocker, "/var/run/docker.sock", PrivilegeHint.Rootful);
        yield return Socket(Source.LocalPodman, "/run/podman/podman.sock", PrivilegeHint.Rootful);
        yield return Socket(Source.LocalDocker, Path.Combine(home, ".docker/desktop/docker.sock"),
            PrivilegeHint.Unknown, ProviderHint.DockerDesktop);
        if (runtimeDirectory is not null)
        {
            yield return Socket(Source.LocalDocker, Path.Combine(runtimeDirectory, "docker.sock"), PrivilegeHint.Rootless);
            yield return Socket(Source.LocalPodman, Path.Combine(runtimeDirectory, "podman/podman.sock"), PrivilegeHint.Rootless);
        }
    }

    public static IEnumerable<Candidate> DockerContexts(JsonElement metadata)
    {
        foreach (var item in Entries(metadata))
        {
            var docker = item.GetProperty("Endpoints").GetProperty("docker");
            var name = Required(item, "Name");
            var endpoint = Required(docker, "Host");
            var uri = Validate(endpoint);
            var directory = item.TryGetProperty("Storage", out var storage) ? Optional(storage, "TLSPath") : null;
            yield return new(Source.DockerContext, name, endpoint, Identify(name, uri.AbsolutePath),
                Level(uri.AbsolutePath, out var uid), Uid: uid, TlsDirectory: directory,
                SkipTlsVerify: docker.TryGetProperty("SkipTLSVerify", out var skip) ? skip.GetBoolean() : null);
        }
    }

    public static IEnumerable<Candidate> PodmanConnections(JsonElement metadata)
    {
        var destinations = metadata.ValueKind == JsonValueKind.Object && metadata.TryGetProperty("Connection", out var config)
            ? config.GetProperty("Connections") : metadata;
        if (destinations.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in destinations.EnumerateArray())
                yield return Connection(Required(item, "Name"), item);
        }
        else
        {
            foreach (var pair in destinations.EnumerateObject())
                yield return Connection(pair.Name, pair.Value);
        }
    }

    private static Candidate Connection(string name, JsonElement item)
    {
        var endpoint = Required(item, "URI");
        var uri = Validate(endpoint);
        var machine = item.TryGetProperty("IsMachine", out var flag) || item.TryGetProperty("Machine", out flag)
            ? flag.GetBoolean()
            : name.StartsWith("podman-machine-", StringComparison.OrdinalIgnoreCase);
        return new(Source.PodmanConnection, name, endpoint, machine ? ProviderHint.PodmanMachine :
            Identify(name, uri.AbsolutePath), Level(uri.AbsolutePath, out var uid), Uid: uid,
            IdentityFile: Optional(item, "Identity"));
    }

    private static IEnumerable<JsonElement> Entries(JsonElement metadata) =>
        metadata.ValueKind == JsonValueKind.Array ? metadata.EnumerateArray() : [metadata];

    private static string? Optional(JsonElement item, string key) =>
        item.TryGetProperty(key, out var value) ? value.GetString() : null;

    private static string Required(JsonElement item, string key) =>
        Optional(item, key) is { Length: > 0 } value ? value : throw new JsonException($"Missing {key}.");

    private static Uri Validate(string endpoint)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("ssh" or "tcp" or "https" or "unix" or "npipe") ||
            uri.Query != "" || uri.Fragment != "" || endpoint.Any(char.IsControl) ||
            (uri.UserInfo != "" && (uri.Scheme != "ssh" || uri.UserInfo.Contains(':') || uri.UserInfo.Contains('%'))) ||
            (uri.Scheme is "unix" or "npipe" ? uri.Host != "" || endpoint.Contains('@') : uri.Host == ""))
            throw new JsonException("Unsupported endpoint or embedded credentials.");
        return uri;
    }

    private static PrivilegeHint Level(string path, out uint? uid)
    {
        uid = null;
        if (path.Split('/') is ["", "run", "user", var id, ..] && uint.TryParse(id, out var number))
        {
            uid = number;
            return number == 0 ? PrivilegeHint.Rootful : PrivilegeHint.Rootless;
        }
        return path is "/run/podman/podman.sock" or "/var/run/docker.sock" or "/run/docker.sock"
            ? PrivilegeHint.Rootful : PrivilegeHint.Unknown;
    }

    private static ProviderHint Identify(string name, string path)
    {
        var parts = path.ToLowerInvariant().Split('/');
        var label = name.ToLowerInvariant();
        bool Matches(string token) => label == token || label.StartsWith(token + "-", StringComparison.Ordinal)
            || parts.Contains(token) || parts.Contains("." + token);
        if (Matches("kiri")) return ProviderHint.Kiri;
        if (Matches("colima")) return ProviderHint.Colima;
        if (Matches("lima")) return ProviderHint.Lima;
        if (Matches("orbstack")) return ProviderHint.OrbStack;
        if (Matches("rancher-desktop") || parts.Contains(".rd")) return ProviderHint.RancherDesktop;
        if (Matches("wsl")) return ProviderHint.Wsl;
        if (label is "desktop-linux" or "desktop-windows" || path.Contains("/.docker/desktop/"))
            return ProviderHint.DockerDesktop;
        return ProviderHint.Unknown;
    }
}
