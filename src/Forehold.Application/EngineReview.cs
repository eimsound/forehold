using Forehold.Connections;
using Forehold.Runtime;
using Forehold.Transports;

namespace Forehold.Application;

// Immutable host-side review of the exact selection. No discovery, file reads or probes.
public sealed class EngineReview
{
    internal const string PipePrefix = "npipe:////./pipe/";
    public Profile Profile { get; }
    public ProfileTarget Target { get; }
    public EngineKind Kind { get; }
    public string Endpoint { get; }
    int used;

    public static DiscoveredTarget Reference(Candidate candidate)
    {
        var source = candidate.Source switch
        {
            Source.LocalDocker => EngineSource.LocalDocker,
            Source.LocalPodman => EngineSource.LocalPodman,
            Source.DockerContext => EngineSource.DockerContext,
            Source.PodmanConnection => EngineSource.PodmanConnection,
            _ => throw new ArgumentException("Unknown engine source.")
        };
        return new(source, candidate.Name, candidate.Endpoint,
            Enum.Parse<EngineProvider>(candidate.Provider.ToString()),
            Enum.Parse<EnginePrivilege>(candidate.Privilege.ToString()), candidate.Uid,
            string.IsNullOrEmpty(candidate.IdentityFile) ? null : candidate.IdentityFile,
            string.IsNullOrEmpty(candidate.TlsDirectory) ? null : candidate.TlsDirectory, candidate.SkipTlsVerify);
    }

    public EngineReview(Profile profile)
    {
        Profile = profile;
        var (target, path) = profile.Target is DiscoveredTarget entry
            ? entry.Resolve() : (profile.Target, profile.LocalPath);
        Target = target ?? throw new ArgumentException("A fully configured engine target is required.");
        (Kind, Endpoint) = Target switch
        {
            SocketTarget s => (Engine(s.Kind), path),
            DockerSshTarget s => (EngineKind.Docker, SshEndpoint(s.Host, s.UserOverride, s.Port)),
            PodmanSshTarget s => (EngineKind.Podman, SshEndpoint(s.Host, s.UserOverride, s.Port) + s.RemoteSocket),
            PipeTarget p => (Engine(p.Kind), PipePrefix + p.Name),
            TlsTarget { Kind: { } kind } t => (Engine(kind), t.Origin),
            _ => throw new ArgumentException("A typed Docker or Podman target is required.")
        };
    }

    static string SshEndpoint(string host, string? user, int? port)
    {
        if (host.Contains(':') && !host.StartsWith('[')) host = $"[{host}]";
        return "ssh://" + (user == null ? "" : user + "@") + host +
            (port == null ? "" : FormattableString.Invariant($":{port}"));
    }

    static EngineKind Engine(SocketKind kind) => kind switch
    {
        SocketKind.Docker => EngineKind.Docker,
        SocketKind.Podman => EngineKind.Podman,
        _ => throw new ArgumentException("Engine socket required.")
    };

    internal bool TryConsume(Profile selected) => Interlocked.Exchange(ref used, 1) == 0 && Profile == selected;

    internal (string KnownHosts, string? ClientKey)? LoopbackSshFiles { get; init; }

    internal async Task<RuntimeClient> ConnectRemote(SessionLease source)
    {
        if (source.Profile != Profile || source.Endpoint != Endpoint)
            throw new UnauthorizedAccessException();
        var files = LoopbackSshFiles is { } local ? new SshFiles(local.KnownHosts, local.ClientKey) : null;
        if (files != null && Target is not (DockerSshTarget { Host: "127.0.0.1" } or PodmanSshTarget { Host: "127.0.0.1" }))
            throw new UnauthorizedAccessException();
        var destination = $"{Kind}/{Endpoint}";
        var proof = Target switch
        {
            TlsTarget t => new PeerProof(destination, t.CaFile, t.CertificateFile, t.KeyFile),
            PodmanSshTarget s => new PeerProof(destination, s.IdentityFile),
            _ => new PeerProof(destination)
        };

        EngineTransport Create(SessionLease lease, bool dedicated)
        {
            void Authorize()
            {
                source.ThrowIfExpired();
                lease.ThrowIfExpired();
                proof.CheckFiles();
            }
            Authorize();
            return Transport(Target, proof, files).Restrict(Authorize, dedicated);
        }

        var address = Target is TlsTarget tls ? new Uri(tls.Origin) : new Uri("http://localhost/");
        var route = new RuntimeClient.ReviewedRoute(source, Kind, address, proof.Fingerprint, Create);
        return await route.Connect().ConfigureAwait(false);
    }

    internal static EngineTransport Transport(ProfileTarget target, PeerProof? proof = null, SshFiles? files = null) => target switch
    {
        DockerSshTarget s => EngineTransport.DockerSsh(s.Host, s.UserOverride, s.Port, proof, files),
        PodmanSshTarget s => EngineTransport.PodmanSsh(s.Host, s.UserOverride, s.Port, s.RemoteSocket, s.IdentityFile, proof, files),
        PipeTarget p => EngineTransport.NamedPipe(PipePrefix + p.Name, proof),
        TlsTarget t => EngineTransport.MutualTls(new Uri(t.Origin), t.CaFile, t.CertificateFile, t.KeyFile, proof),
        _ => throw new ArgumentException("Remote transport required.")
    };
}
