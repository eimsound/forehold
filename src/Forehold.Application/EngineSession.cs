using Mount = Forehold.Diagnostics.Mount;
using Port = Forehold.Diagnostics.Port;
using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Forehold.Diagnostics;
using Forehold.Runtime;
using Forehold.Hosting;
using Forehold.Connections;

namespace Forehold.Application;

public sealed record Overview(Evidence Evidence, string? State, string? Health, long? Restarts)
{
    public string? Name { get; init; }
    public bool? Tty { get; init; }
    public ImmutableArray<ExposedPort> ExposedPorts { get; init; } = [];
}

public sealed partial record EngineRow(Instance Source, ImmutableArray<string> Names, string? Image,
    string? State, string? Status, string? Project, string? Service, ImmutableArray<Binding> Ports)
{
    public bool HasHostPort(int number, string protocol = "tcp") =>
        Ports.Any(b => b.HasHostPort(number, protocol));
}

public sealed partial class EngineSession : IEngineInventoryReads
{
    readonly Connection connection;
    readonly RuntimeClient client;
    readonly SharedContainerList containers;
    readonly SemaphoreSlim initialize = new(1, 1);
    RuntimeClient.Writer? directWriter;
    EnginePin? pin;

    internal EngineSession(Connection connection, RuntimeClient client, bool local, bool compose = false)
    {
        (this.connection, this.client) = (connection, client);
        containers = new(Lease);
    }
    public SessionLease Lease => connection.Lease;
    public Version ApiVersion => client.ApiVersion;

    internal Task<RuntimeClient.Writer> OpenOperationWriterAsync(SessionLease lease) =>
        client.OpenOperationWriterAsync(Lease, lease);

    bool OperationTarget => client.MatchesOperation(Lease);

    // Eligibility to open a legacy second slot.
    public bool CanOperate => connection.Writer == null && !Lease.Lifetime.IsCancellationRequested && OperationTarget;

    public string OperationFingerprint()
    {
        Lease.ThrowIfExpired();
        var fingerprint = client.OperationFingerprint(Lease);
        Lease.ThrowIfExpired();
        return fingerprint;
    }

    public Task<ImmutableArray<EngineRow>> ListAsync(CancellationToken token = default) =>
        containers.ListAsync(Containers, token);

    Task<ImmutableArray<EngineRow>> Containers(CancellationToken token) =>
        connection.Run("containers", async ct =>
        {
            var rows = await client.ListContainersAsync(ct);
            return rows.Values.Select(x => EngineRow.ProjectContainer(Source(x.Id), x)).ToImmutableArray();
        }, token);

    Instance Source(string id) => new(Lease.ProfileId.ToString(), Lease.Generation, id, id);
    string Check(Instance source) => source == Source(source.WorkloadId) ? source.WorkloadId
        : throw new ArgumentException("Instance belongs to another selection");

    string CheckExecution(Instance source) =>
        source.Generation == Lease.Generation && source.Profile == Lease.ProfileId.ToString()
        && source.ContainerInstanceId.StartsWith(source.WorkloadId + "/", StringComparison.Ordinal)
            ? source.WorkloadId : throw new ArgumentException("Select an execution from OverviewAsync");

    Instance Attempt(Instance source, JsonElement data)
    {
        var started = Text(Field(data, "State"), "StartedAt");
        if (string.IsNullOrWhiteSpace(started) || started.StartsWith("0001-", StringComparison.Ordinal))
            throw new InvalidDataException("No execution start time");
        return new(source.Profile, source.Generation, source.WorkloadId, $"{source.WorkloadId}/{started}");
    }

    async Task VerifyAsync(Instance attempt, CancellationToken ct)
    {
        var data = (await client.InspectAsync(attempt.WorkloadId, ct)).Data;
        if (Attempt(Source(attempt.WorkloadId), data) != attempt)
            throw new InvalidOperationException("Execution changed");
    }

    public Task<Runtime.Metrics> MetricsAsync(Instance source, CancellationToken token = default) =>
        connection.Run("metrics " + CheckExecution(source), async ct =>
        {
            await VerifyAsync(source, ct);
            var result = await client.MetricsAsync(source.WorkloadId, ct);
            await VerifyAsync(source, ct);
            return result;
        }, token);

    public Task<ImmutableArray<LogEntry>> LogsAsync(Instance source, CancellationToken token = default) =>
        connection.Run("logs " + CheckExecution(source), async ct =>
        {
            await VerifyAsync(source, ct);
            var tail = await client.LogsAsync(source.WorkloadId, token: ct);
            await VerifyAsync(source, ct);
            // Retention spans restarts. Only the container identity is known.
            var container = Source(source.WorkloadId);
            var now = DateTimeOffset.UtcNow;
            var lines = ImmutableArray.CreateBuilder<LogEntry>();
            if (tail.Truncated) lines.Add(new(container, now, null, Channel.Combined, null, LogGap.Dropped));
            if (tail.Output.Length > 0) lines.Add(new(container, now, null, tail.Merged ? Channel.Combined : Channel.Stdout, tail.Output, null));
            if (tail.Error.Length > 0) lines.Add(new(container, now, null, Channel.Stderr, tail.Error, null));
            return lines.ToImmutable();
        }, token);

    static JsonElement Field(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value) ? value : default;
    // Inspect is already bounded by the runtime's document budget.
    static string? Text(JsonElement obj, string key) =>
        Field(obj, key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    static (ImmutableDictionary<string, string>? Values, EvidenceState State) EnvironmentValues(JsonElement env)
    {
        if (env.ValueKind != JsonValueKind.Array) return (null, EvidenceState.Unread);
        var values = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
        var state = EvidenceState.Known;
        foreach (var entry in env.EnumerateArray())
        {
            var pair = entry.ValueKind == JsonValueKind.String ? entry.GetString() : null;
            var separator = pair?.IndexOf('=') ?? -1;
            // A dictionary cannot represent malformed or repeated entries. RawJson retains both.
            if (pair == null || separator <= 0 || !values.TryAdd(pair[..separator], pair[(separator + 1)..]))
                state = EvidenceState.Truncated;
        }
        return (values.ToImmutable(), state);
    }

    ImageDigest? Digest(JsonElement data)
    {
        static bool Valid(string? id) => id is { Length: 71 } && id.StartsWith("sha256:", StringComparison.Ordinal)
            && id.AsSpan(7).IndexOfAnyExcept("0123456789abcdef") < 0;
        var descriptor = Field(data, "ImageManifestDescriptor");
        var digest = Text(descriptor, "digest");
        if (Valid(digest) && Text(descriptor, "mediaType") is
            "application/vnd.oci.image.manifest.v1+json" or "application/vnd.docker.distribution.manifest.v2+json")
        {
            var platform = Field(descriptor, "platform");
            var os = Text(platform, "os");
            var arch = Text(platform, "architecture");
            var variant = Text(platform, "variant");
            static bool Token(string? s) => s is { Length: > 0 and <= 32 } &&
                s.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
            return new(DigestKind.Manifest, digest!, Token(os) && Token(arch) && (variant == null || Token(variant))
                ? $"{os}/{arch}" + (variant == null ? "" : "/" + variant) : null);
        }
        // Libpod's Image is the configuration ID. ImageDigest has no platform descriptor
        // and must not replace the configuration, even when the two values differ.
        var image = Text(data, "Image");
        if (Kind == EngineKind.Podman && image is { Length: 64 }) image = "sha256:" + image;
        return Valid(image) ? new(DigestKind.Configuration, image!, null) : null;
    }

    static ImmutableHashSet<Mount>? Mounts(JsonElement mounts, string scope)
    {
        if (mounts.ValueKind != JsonValueKind.Array) return null;
        var result = ImmutableHashSet.CreateBuilder<Mount>();
        foreach (var m in mounts.EnumerateArray())
        {
            var kind = Text(m, "Type");
            var target = Text(m, "Destination");
            var rw = Field(m, "RW");
            if (string.IsNullOrEmpty(kind) || string.IsNullOrEmpty(target) ||
                rw.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return null;
            var source = kind == "volume" ? Text(m, "Name") : null;
            if (string.IsNullOrEmpty(source)) source = Text(m, "Source");
            var sourceState = !string.IsNullOrEmpty(source) ? EvidenceState.Known :
                Field(m, "Source").ValueKind is not (JsonValueKind.String or JsonValueKind.Null or JsonValueKind.Undefined)
                    ? EvidenceState.Truncated : kind == "tmpfs" ? EvidenceState.Known : EvidenceState.Unread;
            result.Add(new(scope, kind, source ?? "", target, !rw.GetBoolean()) { SourceState = sourceState });
        }
        return result.ToImmutable();
    }

    static ExposedPort? Target(string key)
    {
        int slash = key.IndexOf('/');
        if (slash is < 1 or > 5 || key.Length > 10 ||
            !ushort.TryParse(key.AsSpan(0, slash), NumberStyles.None, CultureInfo.InvariantCulture, out var target)
            || target == 0) return null;
        var protocol = key[(slash + 1)..];
        return protocol is "tcp" or "udp" or "sctp" ? new(target, protocol, 1) : null;
    }

    static ImmutableHashSet<Port>? Ports(JsonElement ports, string scope, HashSet<ExposedPort> exposed)
    {
        if (ports.ValueKind != JsonValueKind.Object) return null;
        var result = ImmutableHashSet.CreateBuilder<Port>();
        int remaining = 256;
        foreach (var entry in ports.EnumerateObject())
        {
            if (--remaining < 0) return null;
            var target = Target(entry.Name);
            if (entry.Value.ValueKind == JsonValueKind.Null ||
                entry.Value.ValueKind == JsonValueKind.Array && entry.Value.GetArrayLength() == 0)
            {
                if (target != null) exposed.Add(target);
                continue;
            }
            if (entry.Value.ValueKind != JsonValueKind.Array || target == null) return null;
            foreach (var binding in entry.Value.EnumerateArray())
            {
                var ip = Text(binding, "HostIp");
                if (--remaining < 0 || ip is null || ip.Length > 64 || ip != "" && !System.Net.IPAddress.TryParse(ip, out _) ||
                    !ushort.TryParse(Text(binding, "HostPort"), out var host) || host == 0) return null;
                result.Add(new(scope, ip, host, (int)target.Target, target.Protocol));
            }
        }
        return result.ToImmutable();
    }

    static ImmutableArray<ExposedPort> Exposures(JsonElement declared, HashSet<ExposedPort> exposed,
        ImmutableHashSet<Port>? published)
    {
        if (declared.ValueKind == JsonValueKind.Object)
        {
            int remaining = 256;
            foreach (var field in declared.EnumerateObject())
            {
                if (--remaining < 0) return [];
                if (Target(field.Name) is { } target) exposed.Add(target);
            }
        }
        if (published != null)
            foreach (var port in published) exposed.Remove(new(port.Target, port.Protocol, 1));
        return exposed.Count <= 256 ? [.. exposed] : [];
    }

    public Task<Overview> OverviewAsync(Instance source, CancellationToken token = default) =>
        connection.Run("overview " + Check(source), async ct =>
        {
            var inspect = await client.InspectAsync(source.WorkloadId, ct);
            var data = inspect.Data;
            var config = Field(data, "Config");
            var (environment, environmentState) = EnvironmentValues(Field(config, "Env"));
            var state = Field(data, "State");
            var count = Field(data, "RestartCount");
            var started = Text(state, "StartedAt");
            var execution = string.IsNullOrWhiteSpace(started) || started.StartsWith("0001-", StringComparison.Ordinal)
                ? source : Attempt(source, data);
            var exposed = new HashSet<ExposedPort>();
            var published = Ports(Field(Field(data, "NetworkSettings"), "Ports"), execution.Profile, exposed);
            if (published == null) exposed.Clear();
            var evidence = new Evidence(execution, Digest(data),
                Text(config, "Image"), environment?.Keys.ToImmutableHashSet(),
                Mounts(Field(data, "Mounts"), execution.Profile), published)
            {
                Environment = environment, EnvironmentState = environmentState,
                RawJson = data.GetRawText(), RawJsonState = EvidenceState.Known
            };
            return new Overview(evidence, Text(state, "Status"), Text(Field(state, "Health"), "Status"),
                count.ValueKind == JsonValueKind.Number && count.TryGetInt64(out var n) ? n : null)
            {
                Name = inspect.Name,
                Tty = inspect.Tty,
                ExposedPorts = Exposures(Field(config, "ExposedPorts"), exposed, published)
            };
        }, token);

    public EngineKind Kind => client.Kind;
    public Task<string> EngineIdentityAsync(CancellationToken token = default) =>
        connection.Run("identity", client.EngineIdentityAsync, token);
    public Task<ImmutableDictionary<string, ImageInfo>> ImagesAsync(CancellationToken token = default) =>
        connection.Run("images", client.ListImagesAsync, token);
    public Task<ImmutableDictionary<string, PodInfo>> PodsAsync(CancellationToken token = default) =>
        connection.Run("pods", client.ListPodsAsync, token);
    public Task<ImmutableDictionary<string, NetworkInfo>> NetworksAsync(CancellationToken token = default) =>
        connection.Run("networks", client.ListNetworksAsync, token);
    public Task<ImmutableDictionary<string, VolumeInfo>> VolumesAsync(CancellationToken token = default) =>
        connection.Run("volumes", client.ListVolumesAsync, token);

    // Called under initialize. Direct leases initially carry only driver names.
    // Share one verified target across the API writer and the Compose CLI.
    async Task<EnginePin> PinAsync(CancellationToken token)
    {
        if (pin != null) return pin;
        if (connection.Writer != null) return pin = new(Lease.Identity, Lease.Fingerprint);
        var fingerprint = OperationFingerprint();
        var identity = await client.EngineIdentityAsync(token);
        if (OperationFingerprint() != fingerprint) throw new UnauthorizedAccessException();
        return pin = new(identity, fingerprint);
    }

    async Task<RuntimeClient.Writer> WriterAsync(CancellationToken token)
    {
        if (connection.Writer != null) return connection.Writer;
        await initialize.WaitAsync(token);
        try
        {
            if (directWriter == null)
            {
                directWriter = await client.OpenDirectWriterAsync(Lease, await PinAsync(token));
                Lease.Lifetime.Register(directWriter.Dispose);
            }
            token.ThrowIfCancellationRequested();
            return directWriter;
        }
        finally { initialize.Release(); }
    }

    Task<T> RunWriter<T>(string label, Func<RuntimeClient.Writer, CancellationToken, Task<T>> work,
        CancellationToken token, Func<T, Outcome>? classify = null) =>
        connection.Run(label, async ct => await work(await WriterAsync(ct), ct), token, classify);

    public Task<RuntimePlan> PreviewContainerAsync(RuntimeAction action, Instance source, CancellationToken token = default) =>
        RunWriter($"preview {action} {Check(source)}",
            (writer, ct) => writer.PlanContainerAsync(action, source.WorkloadId, ct), token);
    public Task<RuntimePlan> PreviewRemoveImageAsync(string id, CancellationToken token = default) =>
        RunWriter("preview remove image", (writer, ct) => writer.PlanRemoveImageAsync(id, ct), token);
    public Task<RuntimePlan> PreviewPullAsync(string repository, string tag, CancellationToken token = default) =>
        PreviewPullAsync(repository, tag, null, token);
    public Task<RuntimePlan> PreviewPullAsync(string repository, string tag, string? platform, CancellationToken token = default) =>
        RunWriter("preview pull", (writer, _) => Task.FromResult(writer.PlanPull(repository, tag, platform)), token);
    public Task<RuntimePlan> PreviewCreateAsync(CreateOptions options, CancellationToken token = default) =>
        RunWriter("preview create", (writer, ct) => writer.PlanCreateAsync(options, ct), token);
    public Task<WriteResult> ConfirmAsync(RuntimePlan plan, CancellationToken token = default) =>
        RunWriter($"confirm {plan.Action}", (writer, ct) => writer.ConfirmAsync(plan, Lease, ct), token, result => result.State switch
        {
            WriteState.Succeeded => Outcome.Confirmed,
            WriteState.Partial => Outcome.Partial,
            WriteState.Unknown => Outcome.Unknown,
            _ => Outcome.Rejected
        });

    sealed record ComposeSession(EnginePin Target, Projects.Projects Projects);
    volatile ComposeSession? composeSession;

    async Task<ComposeSession> GetComposeSessionAsync(CancellationToken token)
    {
        await initialize.WaitAsync(token);
        try
        {
            var target = await PinAsync(token);
            bool Current() => OperationFingerprint() == target.SocketFingerprint;
            if (!Current()) throw new UnauthorizedAccessException();
            return composeSession ??= new(target,
                new(Lease.Generation, Lease.Lifetime, writable: true, socketCurrent: Current));
        }
        finally { initialize.Release(); }
    }

    bool MatchesBinding(Projects.Binding binding, EnginePin target)
    {
        if (binding.Socket != Lease.Endpoint || !binding.MatchesIdentity(target.Identity) ||
            !binding.Provider.Equals(Kind.ToString(), StringComparison.OrdinalIgnoreCase)) return false;
        var profileTarget = Lease.Profile.Target is DiscoveredTarget entry ? entry.Resolve().Target : Lease.Profile.Target;
        return profileTarget is not TlsTarget tls ||
            binding.TlsCaFile == tls.CaFile && binding.TlsCertFile == tls.CertificateFile && binding.TlsKeyFile == tls.KeyFile;
    }

    async Task<Projects.Projects> BoundProjectsAsync(Projects.Binding binding, CancellationToken token,
        Projects.Cli? fixture = null)
    {
        var session = await GetComposeSessionAsync(token);
        if (!MatchesBinding(binding, session.Target)) throw new ArgumentException("Compose target mismatch");
        return fixture == null ? session.Projects : new(Lease.Generation, Lease.Lifetime, cli: fixture,
            socketCurrent: () => OperationFingerprint() == session.Target.SocketFingerprint);
    }

    public Task<Projects.Result<Projects.Snapshot>> ComposeAsync(Projects.Binding binding, bool trusted,
        CancellationToken token = default, Projects.Cli? fixture = null) =>
        connection.Run("compose", async ct =>
        {
            var projects = await BoundProjectsAsync(binding, ct, fixture);
            return await projects.ReadAsync(binding, trusted, ct);
        }, token);

    public Task<Projects.Result<Projects.Preview>> PreviewComposeAsync(Projects.Binding binding,
        Projects.Operation operation, IEnumerable<string> services, bool trusted, CancellationToken token = default,
        bool wholeProject = false)
        => connection.Run("preview compose", async ct =>
        {
            var projects = await BoundProjectsAsync(binding, ct);
            return await projects.PreviewAsync(binding, operation, services, trusted, ct, wholeProject);
        }, token, r => r.State == Projects.State.Ready ? Outcome.Confirmed : Outcome.Rejected);

    static readonly HashSet<string> ActiveCompose = [];

    public Task<Projects.Result<Projects.Outcome>> ConfirmComposeAsync(Guid ticket, CancellationToken token = default) =>
        connection.Run("confirm compose", async ct =>
        {
            if (composeSession is not { } session)
                return new Projects.Result<Projects.Outcome>(Lease.Generation, Projects.State.Stale);
            lock (ActiveCompose)
                if (!ActiveCompose.Add(session.Target.Identity)) throw new InvalidOperationException("Compose action in progress");
            try { return await session.Projects.ConfirmAsync(ticket, ct); }
            finally { lock (ActiveCompose) ActiveCompose.Remove(session.Target.Identity); }
        }, token, r => r switch
        {
            { State: Projects.State.Ready, Value: { ExitCode: 0, Reconciliation.State: Projects.State.Ready } } => Outcome.Confirmed,
            { Value.ExitCode: not null } => Outcome.Partial,
            { State: Projects.State.Unknown } => Outcome.Unknown,
            _ => Outcome.Rejected
        });
}
