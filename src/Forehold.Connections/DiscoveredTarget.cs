using System.Text.Json.Serialization;

namespace Forehold.Connections;

[JsonConverter(typeof(JsonStringEnumConverter<EngineSource>))]
public enum EngineSource { LocalDocker = 1, LocalPodman, DockerContext, PodmanConnection }

[JsonConverter(typeof(JsonStringEnumConverter<EngineProvider>))]
public enum EngineProvider { Unknown, Kiri, Colima, Lima, OrbStack, RancherDesktop, Wsl, DockerDesktop, PodmanMachine }

[JsonConverter(typeof(JsonStringEnumConverter<EnginePrivilege>))]
public enum EnginePrivilege { Unknown, Rootless, Rootful }

// A snapshot of one selected entry. Names and provider hints never resolve a destination.
public sealed record DiscoveredTarget(EngineSource Source, string Name, string Endpoint,
    EngineProvider Provider, EnginePrivilege Privilege, uint? Uid = null,
    string? IdentityFile = null, string? TlsDirectory = null, bool? SkipTlsVerify = null,
    TlsTarget? Tls = null) : ProfileTarget
{
    internal bool ValidReference()
    {
        if (!Enum.IsDefined(Source) || !Enum.IsDefined(Provider) || !Enum.IsDefined(Privilege)
            || !Text(Name) || !Text(Endpoint) || Endpoint.Contains('\\')
            || IdentityFile != null && (Source != EngineSource.PodmanConnection || !Local(IdentityFile))
            || TlsDirectory != null && (Source != EngineSource.DockerContext || !Local(TlsDirectory))
            || SkipTlsVerify != null && Source != EngineSource.DockerContext)
            return false;
        var (target, path) = Resolve();
        return target?.Valid(path, null) ?? Tls is null;
    }

    // TCP/HTTPS metadata alone is passive until the caller supplies matching, verified TLS settings.
    public (ProfileTarget? Target, string LocalPath) Resolve()
    {
        var kind = Source is EngineSource.LocalDocker or EngineSource.DockerContext ? SocketKind.Docker : SocketKind.Podman;
        const string pipe = "npipe:////./pipe/";
        if (Tls is null && IdentityFile is null)
        {
            if (Endpoint.StartsWith(pipe, StringComparison.Ordinal))
                return (new PipeTarget(Endpoint[pipe.Length..]) { Kind = kind }, "");
            if (Endpoint.StartsWith("unix:///", StringComparison.Ordinal) && Endpoint.IndexOfAny(['?', '#', '@']) < 0)
            {
                var path = Uri.UnescapeDataString(Endpoint[7..]);
                if (!path.Contains('\\') && !path.Split('/').Any(segment => segment is "." or ".."))
                    return (new SocketTarget(kind), path);
            }
        }

        if (Source is EngineSource.LocalDocker or EngineSource.LocalPodman ||
            !Uri.TryCreate(Endpoint, UriKind.Absolute, out var uri) || !uri.IsWellFormedOriginalString()
            || Endpoint.IndexOfAny(['?', '#', '%']) >= 0 || uri.Host.Length == 0)
            throw new ArgumentException("Invalid discovered endpoint.");

        if (uri.Scheme == "ssh" && Tls is null)
        {
            var user = uri.UserInfo.Length == 0 ? null : uri.UserInfo;
            int? port = uri.Port == -1 ? null : uri.Port;
            // Inspect the raw path too. Uri normalizes dot segments.
            var slash = Endpoint.IndexOf('/', 6);
            var socket = slash < 0 ? "" : Endpoint[slash..];
            if (kind == SocketKind.Podman)
                return (new PodmanSshTarget(uri.Host, user, port, socket, IdentityFile), "");
            if (socket is "" or "/")
                return (new DockerSshTarget(uri.Host, user, port), "");
        }

        if (uri.Scheme is "tcp" or "https" && IdentityFile is null && uri.Port > 0)
        {
            var origin = "https" + Endpoint[uri.Scheme.Length..];
            if (!HttpsOrigin(origin)) throw new ArgumentException("Expected an engine origin.");
            if (Tls is null) return (null, "");
            if (SkipTlsVerify != true && Tls.Kind == kind && Tls.Origin == origin) return (Tls, "");
        }
        throw new ArgumentException("Unsupported or mismatched engine reference.");
    }
}
