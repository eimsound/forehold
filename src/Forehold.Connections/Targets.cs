using System.Text.Json.Serialization;

namespace Forehold.Connections;

[JsonConverter(typeof(JsonStringEnumConverter<SocketKind>))]
public enum SocketKind { Docker = 1, Podman, Node, Containerd }

[JsonDerivedType(typeof(SocketTarget), "socket")]
[JsonDerivedType(typeof(PipeTarget), "pipe")]
[JsonDerivedType(typeof(TlsTarget), "tls")]
[JsonDerivedType(typeof(DockerSshTarget), "ssh")]
[JsonDerivedType(typeof(PodmanSshTarget), "podman-ssh")]
[JsonDerivedType(typeof(DiscoveredTarget), "discovered")]
[JsonDerivedType(typeof(KubeconfigTarget), "kubeconfig")]
public abstract record ProfileTarget
{
    private protected ProfileTarget() { }

    internal static bool Local(string? path) => !string.IsNullOrWhiteSpace(path)
        && Path.IsPathFullyQualified(path) && path is not ['/' or '\\', '/' or '\\', ..]
        && !path.Any(char.IsControl);

    internal static bool Text(string? value) => !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);

    private static bool Name(string? value) => value is { Length: > 0 and <= 253 }
        && char.IsAsciiLetterOrDigit(value[0])
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');

    private static bool Ssh(string host, string? user, int? port) =>
        host is { Length: > 0 and <= 253 } && host[0] != '-' &&
        !host.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) &&
        (user == null || Name(user)) && port is null or > 0 and <= 65535;

    internal static bool HttpsOrigin(string? origin)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || !uri.IsWellFormedOriginalString()
            || !origin.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || uri.Port <= 0 || origin.IndexOfAny(['@', '?', '#', '%']) >= 0) return false;
        var slash = origin.IndexOf('/', "https://".Length);
        return slash < 0 || slash == origin.Length - 1;
    }

    internal bool Valid(string path, string? context) => this switch
    {
        KubeconfigTarget => Local(path) && Text(context),
        SocketTarget s => Local(path) && context is null && Enum.IsDefined(s.Kind),
        PipeTarget p => path == "" && context is null && Name(p.Name) && p.Name.Length <= 200
            && p.Kind is SocketKind.Docker or SocketKind.Podman,
        DiscoveredTarget d => path == "" && context is null && d.ValidReference(),
        PodmanSshTarget s => path == "" && context is null && Ssh(s.Host, s.UserOverride, s.Port) && s.RemoteSocket is { Length: > 1 and <= 103 }
            && s.RemoteSocket.StartsWith('/') && s.RemoteSocket[1..].Split('/').All(Name)
            && (s.IdentityFile is null || Local(s.IdentityFile) && s.IdentityFile.IndexOfAny(['%', '$']) < 0
                && (OperatingSystem.IsWindows() || !s.IdentityFile.Contains('\\'))),
        DockerSshTarget s => path == "" && context is null && Ssh(s.Host, s.UserOverride, s.Port),
        TlsTarget t => path == "" && context is null && Local(t.CaFile)
            && t.Kind is null or SocketKind.Docker or SocketKind.Podman
            && Local(t.CertificateFile) && Local(t.KeyFile)
            && HttpsOrigin(t.Origin),
        _ => false
    };
}

public sealed record SocketTarget(SocketKind Kind) : ProfileTarget;
public sealed record PipeTarget(string Name) : ProfileTarget
{
    public SocketKind Kind { get; init; } = SocketKind.Docker;
}
[method: JsonConstructor]
public sealed record PodmanSshTarget(string Host, [property: JsonPropertyName("User")] string? UserOverride,
    int? Port, string RemoteSocket,
    string? IdentityFile = null) : ProfileTarget
{
    [JsonIgnore]
    public string User { get => UserOverride ?? ""; init => UserOverride = value; }

    public PodmanSshTarget(string Host, string? User, int Port, string RemoteSocket, string? IdentityFile = null)
        : this(Host, User, (int?)Port, RemoteSocket, IdentityFile) { }
    public PodmanSshTarget(string host, string remoteSocket) : this(host, null, null, remoteSocket) { }
}
[method: JsonConstructor]
public sealed record DockerSshTarget(string Host, [property: JsonPropertyName("User")] string? UserOverride = null,
    int? Port = null) : ProfileTarget
{
    [JsonIgnore]
    public string User { get => UserOverride ?? ""; init => UserOverride = value; }

    public DockerSshTarget(string Host, string? User, int Port) : this(Host, User, (int?)Port) { }
}
public sealed record TlsTarget(string Origin, string CaFile, string CertificateFile, string KeyFile) : ProfileTarget
{
    // Older records supplied the engine separately at open.
    public SocketKind? Kind { get; init; }
}
public sealed record KubeconfigTarget : ProfileTarget;

// Preserve provider-aware formatting for editors that previously displayed
// a required integer port. An omitted override is displayed as a blank field.
public static class OptionalPortFormatting
{
    public static string ToString(this int? port, IFormatProvider provider) => port?.ToString(provider) ?? "";
}
