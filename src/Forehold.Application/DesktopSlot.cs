using Forehold.Connections;
using Forehold.Hosting;
using Forehold.Runtime;
using Forehold.Nodes;
using Forehold.Clusters;

namespace Forehold.Application;

public sealed partial class DesktopSlot(TaskRegistry tasks) : IAsyncDisposable
{
    readonly Session selection = new();
    readonly Lock gate = new();
    Task cleanup = Task.CompletedTask;
    public SessionLease? Current => selection.Current;

    public Task<EngineSession> SocketAsync(Profile profile, EngineKind kind, CancellationToken token = default,
        Func<HttpMessageHandler>? fixture = null) =>
        Open(profile, profile.LocalPath, kind.ToString(), async context =>
        {
            if (profile.Target != null && profile.Target != new SocketTarget(kind == EngineKind.Docker ? SocketKind.Docker : SocketKind.Podman))
                throw new ArgumentException("Socket kind mismatch");
            var client = fixture is null
                ? await RuntimeClient.OpenAsync(profile.LocalPath, kind, context.Lease.Lifetime)
                : await RuntimeClient.OpenAsync(fixture(), new("http://localhost/"), kind, context.Lease.Lifetime);
            context.Reader = client;
            return new EngineSession(context, client, true);
        }, token);

    public Task<EngineSession> WritableSocketAsync(Profile profile, EngineKind kind, string identity,
        string fingerprint, bool compose = false, CancellationToken token = default) =>
        OpenWriter(profile, profile.LocalPath, kind, identity, fingerprint, compose, token, null);

    // The caller owns a separate slot for the approved operation. The original
    // reader stays read-only and retiring its selection also retires this writer.
    public async Task<EngineSession> WritableEngineAsync(EngineSession reader, string identity,
        string fingerprint, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var lease = reader.Lease;
        lease.ThrowIfExpired();
        if (!reader.CanOperate || Current == lease) throw new UnauthorizedAccessException();
        return await OpenWriter(lease.Profile, lease.Endpoint, reader.Kind, identity, fingerprint, false, token, reader);
    }

    Task<EngineSession> OpenWriter(Profile profile, string endpoint, EngineKind kind, string identity,
        string fingerprint, bool compose, CancellationToken token, EngineSession? source) =>
        Open(profile, endpoint, kind.ToString(), async c =>
        {
            if (source == null)
            {
                if (!Enum.IsDefined(kind) || profile.Target != new SocketTarget(kind == EngineKind.Docker ? SocketKind.Docker : SocketKind.Podman)
                    || compose && kind != EngineKind.Docker)
                    throw new ArgumentException("Socket kind mismatch");
            }
            else
            {
                c.SourceRegistration = source.Lease.Lifetime.Register(c.End);
                source.Lease.ThrowIfExpired();
            }
            var path = c.Lease.Endpoint;
            if (string.IsNullOrWhiteSpace(identity) || source == null && RuntimeClient.SocketFingerprint(path) != fingerprint)
                throw new UnauthorizedAccessException();
            c.Writer = source != null
                ? await source.OpenOperationWriterAsync(c.Lease)
                : await RuntimeClient.OpenSocketWriterAsync(c.Lease, kind, path, fingerprint);
            var reader = await c.Writer.OpenOperationReaderAsync();
            c.Reader = reader;
            if (await reader.EngineIdentityAsync(c.Lease.Lifetime) != identity ||
                reader.OperationFingerprint(c.Lease) != fingerprint ||
                source != null && reader.ApiVersion != source.ApiVersion) throw new UnauthorizedAccessException();
            source?.Lease.ThrowIfExpired();
            return new EngineSession(c, reader, profile.Target is SocketTarget, compose);
        }, token, identity, fingerprint, true);

    // Submit the host-held review once, only on explicit approval. Keep the original profile
    // on the lease even when the selected context resolves to a forwarded Unix socket.
    public Task<EngineSession> OpenEngineAsync(Profile profile, EngineReview approved,
        CancellationToken token = default, Func<HttpMessageHandler>? fixture = null)
    {
        var matches = approved.TryConsume(profile);
        return Open(profile, approved.Endpoint, approved.Kind.ToString(), async context =>
        {
            if (!matches) throw new UnauthorizedAccessException("Review the current profile again.");
            var lifetime = context.Lease.Lifetime;
            RuntimeClient client;
            if (fixture != null)
            {
                var origin = approved.Target is TlsTarget tls ? tls.Origin : "http://localhost/";
                client = await RuntimeClient.OpenAsync(fixture(), new Uri(origin), approved.Kind, lifetime);
            }
            else if (approved.Target is SocketTarget)
                client = await RuntimeClient.OpenAsync(approved.Endpoint, approved.Kind, lifetime);
            else
                client = await Task.Run(() => approved.ConnectRemote(context.Lease), lifetime);
            context.Reader = client;
            return new EngineSession(context, client, profile.Target is SocketTarget);
        }, token);
    }

    public Task<EngineSession> TlsAsync(Profile profile, EngineKind kind, Uri origin, string ca, string certificate,
        string key, CancellationToken token = default) =>
        Remote(profile, kind, origin.OriginalString, new TlsTarget(origin.OriginalString, ca, certificate, key)
        {
            Kind = profile.Target is TlsTarget { Kind: not null }
                ? kind == EngineKind.Docker ? SocketKind.Docker : SocketKind.Podman : null
        }, token);

    public Task<EngineSession> PipeAsync(Profile profile, string pipe, CancellationToken token = default) =>
        Remote(profile, EngineKind.Docker, pipe, new PipeTarget(pipe.StartsWith(EngineReview.PipePrefix, StringComparison.Ordinal)
            ? pipe[EngineReview.PipePrefix.Length..] : ""), token);

    public Task<EngineSession> SshAsync(Profile profile, string host, string user, int port, CancellationToken token = default) =>
        Remote(profile, EngineKind.Docker, $"ssh://{user}@{host}:{port}", new DockerSshTarget(host, user, port), token);

    Task<EngineSession> Remote(Profile profile, EngineKind kind, string endpoint, ProfileTarget expected,
        CancellationToken token) => Open(profile, endpoint, kind.ToString(), async context =>
    {
        if (!Enum.IsDefined(kind) || (profile.Target is null ? profile.Context != endpoint : profile.Target != expected))
            throw new ArgumentException("Destination mismatch");
        var client = await OpenRemote(expected, kind, context.Lease.Lifetime);
        context.Reader = client;
        return new EngineSession(context, client, false);
    }, token);

    static async Task<RuntimeClient> OpenRemote(ProfileTarget target, EngineKind kind, CancellationToken token)
    {
        // Opening PEM references can block. Keep that work off the caller's UI thread.
        var transport = await Task.Run(() => EngineReview.Transport(target), token).ConfigureAwait(false);
        return await RuntimeClient.OpenAsync(transport, transport.BaseAddress, kind, token).ConfigureAwait(false);
    }

    public Task<NodeSession> NodeAsync(Profile profile, NodeAuthorization grant, CancellationToken token = default) =>
        Open(profile, profile.LocalPath, "node", context =>
        {
            if (profile.Target is not (null or SocketTarget { Kind: SocketKind.Node or SocketKind.Containerd }))
                throw new ArgumentException("Node socket required");
            if (grant != NodeAuthorization.ReadDiagnostics) throw new UnauthorizedAccessException();
            var reader = new NodeReader(profile.LocalPath, grant);
            context.Reader = reader;
            return Task.FromResult(new NodeSession(context, reader));
        }, token);

    public Task<CliSession> CliAsync(Profile profile, Projects.Cli? fixture = null, CancellationToken token = default) =>
        Open(profile, profile.LocalPath, "cli", c => profile.Target is null or SocketTarget { Kind: SocketKind.Containerd }
            ? Task.FromResult(new CliSession(c, fixture)) : throw new ArgumentException("CLI target mismatch"), token);

    public Task<ClusterSession> CandidatesAsync(Profile profile, CancellationToken token = default) =>
        Cluster(profile, null, false, false, token);

    public Task<ClusterSession> OpenClusterAsync(Profile profile, string? fingerprintHex = null, CancellationToken token = default) =>
        Cluster(profile, fingerprintHex, false, false, token, direct: true);

    public Task<ClusterSession> CandidatesAsync(Profile profile, string binary, string sha256, CancellationToken token = default) =>
        CandidatesAsync(profile, token);

    public Task<ClusterSession> PinnedCandidatesAsync(Profile profile, string binary, string sha256,
        string fingerprintHex, bool scale = false, bool forward = false, CancellationToken token = default) =>
        Cluster(profile, fingerprintHex ?? throw new ArgumentNullException(nameof(fingerprintHex)), scale, forward, token);

    public Task<ClusterSession> PinnedManifestCandidatesAsync(Profile profile, string binary, string sha256,
        string fingerprintHex, bool readManifest, bool updateManifest = false, bool scale = false,
        bool forward = false, CancellationToken token = default) =>
        Cluster(profile, fingerprintHex ?? throw new ArgumentNullException(nameof(fingerprintHex)),
            scale, forward, token, readManifest, updateManifest);

    Task<ClusterSession> Cluster(Profile profile, string? pin, bool scale, bool forward,
        CancellationToken token, bool readManifest = false, bool updateManifest = false, PodStreamPolicy? streams = null,
        WorkloadPolicy? workloads = null, bool direct = false) =>
        Open(profile, profile.LocalPath, "cluster", async c =>
        {
            if (profile.Target is not (null or KubeconfigTarget) ||
                !direct && pin != null && (profile.Target == null || string.IsNullOrWhiteSpace(profile.Context)))
                throw new ArgumentException("Kubeconfig required");
            if (updateManifest && !readManifest) throw new UnauthorizedAccessException();
            var lifetime = c.Lease.Lifetime;
            var client = ClusterClient.CreateInProcess(lifetime);
            c.Reader = client;
            var choices = await client.CallAsync(new() { Operation = Operation.Candidates, File = profile.LocalPath }, lifetime);
            if (choices.State != State.Ok) throw new InvalidDataException($"{choices.State} {choices.Diagnostic}");
            if (direct || streams != null) c.Streams = new(client, streams);
            return new ClusterSession(c, client, choices, scale, forward, readManifest, updateManifest, workloads, direct, pin);
        }, token, profile.Context, pin, writable: direct || scale || updateManifest || streams?.Exec == true || workloads != null);

    async Task<T> Open<T>(Profile profile, string endpoint, string driver, Func<Connection, Task<T>> start, CancellationToken token,
        string? identity = null, string? fingerprint = null, bool writable = false)
    {
        Connection context;
        lock (gate)
        {
            var lease = selection.Activate(profile, string.IsNullOrWhiteSpace(endpoint) ? driver : endpoint, identity ?? profile.Context ?? driver, fingerprint ?? driver, !writable);
            context = new(lease, tasks, () => selection.Invalidate(lease));
            var next = context.CleanupAsync();
            cleanup = cleanup.IsCompletedSuccessfully ? next : Task.WhenAll(cleanup, next);
        }
        try
        {
            return await context.Run("open " + driver, async ct =>
            {
                using var stop = ct.Register(context.End);
                return await start(context);
            }, token);
        }
        catch
        {
            context.End();
            throw;
        }
        finally { context.Opened.TrySetResult(); }
    }

    public Task DisconnectAsync(SessionLease expected)
    {
        lock (gate) return selection.Invalidate(expected) ? cleanup.WaitAsync(TimeSpan.FromSeconds(6)) : Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        lock (gate)
        {
            selection.Dispose();
            return new(cleanup.WaitAsync(TimeSpan.FromSeconds(6)));
        }
    }
}

internal sealed class Connection(SessionLease lease, TaskRegistry registry, Action end)
{
    internal SessionLease Lease => lease;
    internal Action End => end;
    internal RuntimeClient.Writer? Writer;
    internal CancellationTokenRegistration SourceRegistration;
    internal TaskRegistry Tasks => registry;
    internal IDisposable? Reader;
    internal PodStreamOwner? Streams;
    internal readonly TaskCompletionSource Opened = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal async Task CleanupAsync()
    {
        await Task.Delay(Timeout.Infinite, lease.Lifetime).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await Opened.Task.ConfigureAwait(false);
        SourceRegistration.Dispose();
        try { Writer?.Dispose(); Reader?.Dispose(); }
        finally
        {
            if (Streams != null) await Streams.DrainAsync().ConfigureAwait(false);
        }
    }

    internal Task<Read<T>> ReadNode<T>(string label, Func<CancellationToken, Task<Read<T>>> work,
        CancellationToken token) where T : class =>
        Run(label, work, token, read => NodeOutcome(read.State));

    static Outcome NodeOutcome(ReadState state) => state switch
    {
        ReadState.Available => Outcome.Confirmed,
        ReadState.Denied or ReadState.Unsupported or ReadState.Missing => Outcome.Rejected,
        ReadState.TimedOut or ReadState.Unavailable or ReadState.InvalidResponse or ReadState.Failed => Outcome.Unknown,
        _ => Outcome.Unknown
    };

    static Outcome InventoryOutcome(Nodes.Inventory inventory)
    {
        var states = new[] { inventory.Containers.State, inventory.Tasks.State, inventory.Images.State };
        if (states.All(s => s == ReadState.Available)) return Outcome.Confirmed;
        if (states.Contains(ReadState.Available)) return Outcome.Partial;
        return states.All(s => NodeOutcome(s) == Outcome.Rejected) ? Outcome.Rejected : Outcome.Unknown;
    }

    internal async Task<T> Run<T>(string label, Func<CancellationToken, Task<T>> work, CancellationToken token, Func<T, Outcome>? classify = null)
    {
        using var op = registry.Start(lease, label);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, op.Token);
        stop.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            stop.Token.ThrowIfCancellationRequested();
            var result = await work(stop.Token).ConfigureAwait(false);
            // Preserve command outcomes even when cancellation races a completed dispatch.
            if (result is not (WriteResult or Projects.Result<Projects.Outcome> or Reply { State: State.Submitted or State.Uncertain }))
            {
                stop.Token.ThrowIfCancellationRequested();
                lease.ThrowIfExpired();
            }
            var outcome = classify?.Invoke(result) ?? result switch
            {
                Nodes.Inventory inventory => InventoryOutcome(inventory),
                Reply { State: State.Submitted } => Outcome.Unconfirmed,
                Reply { State: State.Uncertain or State.Interrupted } => Outcome.Unknown,
                Reply { State: State.Stopped } => Outcome.Confirmed,
                Reply r when r.State is not (State.Ok or State.Unchanged) => Outcome.Rejected,
                Projects.Result<Projects.Snapshot> p when p.State != Projects.State.Ready => Outcome.Rejected,
                _ => Outcome.Confirmed
            };
            op.Complete(outcome);
            return result;
        }
        catch (UnauthorizedAccessException)
        {
            op.Complete(Outcome.Rejected);
            throw;
        }
        catch when (stop.IsCancellationRequested || lease.Lifetime.IsCancellationRequested)
        {
            op.Complete(Outcome.Canceled);
            throw new OperationCanceledException(stop.Token);
        }
    }
}
