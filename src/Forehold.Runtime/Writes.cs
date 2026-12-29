using Forehold.Connections;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Forehold.Runtime;

public enum RuntimeAction { Start, Stop, Restart, DeleteExited, Pull, Create, RemoveImage, DeleteForce }
public enum WriteState { Rejected, Failed, Unknown, Partial, Succeeded }
public sealed record WriteResult(WriteState State, string? Id = null, Container? Observed = null, int? HttpStatus = null)
{
    public string? Warning { get; init; }
}
public sealed record CreateOptions(string Name, string ImageId, string[] Command,
    IReadOnlyDictionary<string, string> Environment, IReadOnlyDictionary<int, int> HostToContainerPorts,
    IReadOnlyDictionary<string, string> VolumeTargets, string Restart = "no", long? NanoCpus = null,
    long? MemoryBytes = null, bool Start = false)
{
    public IReadOnlyList<BindMount> Binds { get; init; } = [];
    public IReadOnlyList<PublishedPort> Ports { get; init; } = [];
    public IReadOnlyList<string> Networks { get; init; } = [];
    public ContainerHealthcheck? Healthcheck { get; init; }
}

public sealed record BindMount(string Source, string Target, bool ReadOnly = false);
public sealed record PublishedPort(int Host, int Container, string Protocol = "tcp", string? HostIp = null);
public sealed record ContainerHealthcheck(string[] Test, TimeSpan? Interval = null, TimeSpan? Timeout = null,
    int? Retries = null, TimeSpan? StartPeriod = null, TimeSpan? StartInterval = null);

internal sealed record Creation(string Image, JsonElement Json, PublishedPort[] Ports, bool Start);

// Both plan types claim once before preflight and recheck this same generation
// and both clocks immediately before dispatch (including create-then-start).
internal sealed class RuntimeTicket(SessionLease lease, string payload, TimeProvider clock)
{
    private readonly long created = clock.GetTimestamp();
    public Guid Generation => lease.Generation;
    public string Payload => payload;
    public DateTimeOffset ExpiresAt { get; } = clock.GetUtcNow().AddMinutes(1);

    internal void Confirm(SessionLease current)
    {
        if (lease != current) throw new UnauthorizedAccessException();
        current.ThrowIfExpired();
        if (clock.GetUtcNow() >= ExpiresAt || clock.GetElapsedTime(created) >= TimeSpan.FromMinutes(1))
            throw new TimeoutException();
    }
}

public sealed class RuntimePlan
{
    internal readonly RuntimeClient.Writer Owner;
    private int claimed;
    internal bool Claim() => Interlocked.Exchange(ref claimed, 1) == 0;
    internal readonly RuntimeTicket Ticket;
    internal readonly Creation? Body;
    internal readonly string? Expected;
    internal readonly string? Platform;
    public RuntimeAction Action { get; }
    public string Target { get; }
    public string Preview => Ticket.Payload;
    public DateTimeOffset ExpiresAt => Ticket.ExpiresAt;
    public Guid Generation => Ticket.Generation;

    internal RuntimePlan(RuntimeClient.Writer owner, RuntimeTicket ticket, RuntimeAction action, string target,
        string? expected = null, Creation? body = null, string? platform = null)
    {
        Owner = owner;
        Ticket = ticket;
        Action = action;
        Target = target;
        Expected = expected;
        Body = body;
        Platform = platform;
    }
}

public sealed partial class RuntimeClient
{
    public async Task<string> EngineIdentityAsync(CancellationToken token = default)
    {
        var info = await Read("info", Wire.Default.JsonElement, token);
        static string Required(JsonElement item, string key) =>
            item.GetProperty(key).GetString() is string s && !string.IsNullOrWhiteSpace(s)
                ? Uri.EscapeDataString(s) : throw new InvalidDataException();
        if (!Native)
        {
            if (compatibilityEndpoint || info.TryGetProperty("LibpodRoot", out _) || info.TryGetProperty("host", out _))
                throw new NotSupportedException();
            return "docker/" + Required(info, "ID");
        }
        var host = info.GetProperty("host");
        return "podman/" + Required(host, "hostname") + "/" + Required(info.GetProperty("store"), "graphRoot")
            + "/" + host.GetProperty("security").GetProperty("rootless").GetBoolean();
    }

    // Only a fresh transport opened for this lease can gain a writer.
    internal static async Task<Writer> OpenWithTransportAsync(SessionLease lease, EngineKind kind,
        HttpMessageHandler transport, Uri address, string verifiedFingerprint, TimeProvider? clock = null)
    {
        CheckLease(lease, address.AbsoluteUri, verifiedFingerprint);
        if (lease.Profile.Target != null || address.Scheme != Uri.UriSchemeHttps)
            throw new UnauthorizedAccessException();
        return await Writer.Bind(await OpenAsync(transport, address, kind, lease.Lifetime), lease, clock);
    }

    public static async Task<Writer> OpenSocketWriterAsync(SessionLease lease, EngineKind kind,
        string socketPath, string verifiedFingerprint, TimeProvider? clock = null)
    {
        CheckLease(lease, socketPath, verifiedFingerprint);
        // Legacy low-level callers may have an untyped profile and an explicit
        // endpoint pin. A typed profile must always agree with that endpoint.
        if (lease.Profile.Target != null && !MatchesTarget(lease, kind))
            throw new UnauthorizedAccessException();
        return await Writer.Bind(await OpenUnix(socketPath, kind, lease.Lifetime, verifiedFingerprint), lease, clock);
    }

    private static void CheckLease(SessionLease lease, string endpoint, string fingerprint)
    {
        lease.ThrowIfExpired();
        if (lease.ReadOnly || lease.Endpoint != endpoint || lease.Fingerprint != fingerprint)
            throw new UnauthorizedAccessException();
    }

    public sealed partial class Writer : IDisposable
    {
        private readonly RuntimeClient client;
        private readonly SessionLease lease;
        private readonly TimeProvider clock;
        private readonly EnginePin Pin;
        private Writer(RuntimeClient client, SessionLease lease, TimeProvider clock, EnginePin? pin)
        {
            (this.client, this.lease, this.clock) = (client, lease, clock);
            Pin = pin ?? new(lease.Identity, lease.Fingerprint);
        }

        internal static async Task<Writer> Bind(RuntimeClient client, SessionLease lease, TimeProvider? clock, EnginePin? pin = null)
        {
            var writer = new Writer(client, lease, clock ?? TimeProvider.System, pin);
            try { await writer.Verify(lease.Lifetime); return writer; }
            catch { client.Dispose(); throw; }
        }

        public void Dispose() => client.Dispose();

        public Task<RuntimeClient> OpenSocketReaderAsync()
        {
            lease.ThrowIfExpired();
            if (!client.MatchesSocket(lease)) throw new UnauthorizedAccessException();
            return OpenUnix(lease.Endpoint, client.Kind, client.session, Pin.SocketFingerprint);
        }

        private async Task Verify(CancellationToken token)
        {
            lease.ThrowIfExpired();
            if (client.unixPath != null && SocketFingerprint(client.unixPath) != Pin.SocketFingerprint ||
                client.route != null && client.OperationFingerprint(lease) != Pin.SocketFingerprint)
                throw new UnauthorizedAccessException();
            if (await client.EngineIdentityAsync(token) != Pin.Identity) throw new UnauthorizedAccessException();
            client.session.ThrowIfCancellationRequested();
        }

        private RuntimeTicket Ticket(string preview)
        {
            lease.ThrowIfExpired();
            client.session.ThrowIfCancellationRequested();
            return new(lease, preview, clock);
        }

        private async Task<Container> Resolve(string id, RuntimeAction action, CancellationToken token)
        {
            var c = (await client.ListContainersAsync(token))[Full(id)];
            if (!(action switch
            {
                RuntimeAction.Start => c.State is "created" or "configured" or "exited" or "stopped",
                RuntimeAction.Restart or RuntimeAction.Stop => c.State == "running",
                RuntimeAction.DeleteExited => c.State is "created" or "configured" or "exited" or "stopped" or "dead",
                RuntimeAction.DeleteForce => c.State is "running" or "paused" or "restarting"
                    or "created" or "configured" or "exited" or "stopped" or "dead",
                _ => false
            })) throw new InvalidOperationException();
            return c;
        }

        public async Task<RuntimePlan> PlanContainerAsync(RuntimeAction action, string id, CancellationToken token = default)
        {
            Full(id);
            var c = await Resolve(id, action, token);
            var detail = action switch
            {
                RuntimeAction.Stop or RuntimeAction.Restart => " grace=10s",
                RuntimeAction.DeleteExited => " remove writable layer, retain volumes",
                RuntimeAction.DeleteForce => " force termination, unsaved data may be lost, remove writable layer, retain volumes",
                _ => ""
            };
            return new(this, Ticket($"{action} {id} ({c.State}){detail}"), action, id, c.State);
        }

        static string ImageHash(string id) => ImageKey(id).Replace("sha256:", "");

        private async Task<ImageInfo> Image(string id, bool unused, CancellationToken token)
        {
            if (!client.Native && !ImageKey(id).StartsWith("sha256:", StringComparison.Ordinal)) throw new InvalidDataException();
            var hash = ImageHash(id);
            var images = await client.ListImagesAsync(token);
            var image = images.GetValueOrDefault(id) ?? (client.Native
                ? images.Values.Single(i => ImageHash(i.Id) == hash) : throw new KeyNotFoundException());
            if (unused && (await client.ListContainersAsync(token)).Values.Any(c =>
                c.ImageId == null || ImageHash(c.ImageId) == hash))
                throw new InvalidOperationException();
            return image;
        }

        public async Task<RuntimePlan> PlanRemoveImageAsync(string id, CancellationToken token = default)
        {
            var tags = string.Join(", ", (await Image(id, true, token)).Tags.Order(StringComparer.Ordinal));
            return new(this, Ticket($"Remove image {id} [{tags}]"), RuntimeAction.RemoveImage, id, tags);
        }

        public RuntimePlan PlanPull(string repository, string tag) => PlanPull(repository, tag, null);

        public RuntimePlan PlanPull(string repository, string? tag = null, string? platform = null)
        {
            if (tag == null)
            {
                int split = repository.LastIndexOf('@');
                if (split < 0) split = repository.LastIndexOf(':');
                if (split > repository.LastIndexOf('/'))
                {
                    tag = repository[(split + 1)..];
                    repository = repository[..split];
                }
                else tag = "latest";
            }
            int colon = repository.IndexOf(':');
            if (repository.Length > 255 || repository.Split('/').Any(part => part is "" or "." or "..") ||
                !Regex.IsMatch(repository, @"\A(?:[A-Za-z0-9._-]+(?::[0-9]{1,5})?/)?[a-z0-9][a-z0-9._/-]*\z") ||
                colon >= 0 &&
                    (!ushort.TryParse(repository.AsSpan(colon + 1, repository.IndexOf('/') - colon - 1), out var port) || port == 0) ||
                platform != null && !Regex.IsMatch(platform, @"\A[a-zA-Z0-9_.-]+/[a-zA-Z0-9_.-]+(?:/[a-zA-Z0-9_.-]+)?\z"))
                throw new ArgumentException();
            if (tag.StartsWith("@sha256:", StringComparison.Ordinal)) tag = tag[1..];
            bool digest = Regex.IsMatch(tag, @"\Asha256:[0-9a-fA-F]{64}\z");
            if (!digest && !Regex.IsMatch(tag, @"\A[A-Za-z0-9_][A-Za-z0-9_.-]{0,127}\z"))
                throw new ArgumentException(nameof(tag));
            if (digest) tag = tag.ToLowerInvariant();
            string reference = repository + (digest ? "@" : ":") + tag;
            var preview = "Pull " + reference + (platform == null ? "" : " platform=" + platform);
            return new(this, Ticket(preview), RuntimeAction.Pull, repository, tag, platform: platform);
        }

        public async Task<RuntimePlan> PlanCreateAsync(CreateOptions options, CancellationToken token = default)
        {
            var body = PrepareCreate(options, client.Native);
            await Image(body.Image, false, token);
            return new(this, Ticket($"Create {options.Name} start={body.Start} {body.Json}"),
                RuntimeAction.Create, options.Name, body: body);
        }
    }
}
