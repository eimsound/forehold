using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using Forehold.Clusters;
using Forehold.Connections;
using Forehold.Diagnostics;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Forehold.Application.Tests")]

namespace Forehold.Application;

public sealed record PodSnapshot(string Namespace, string Name, Overview Overview, string Container, bool Init)
{
    public string? RuntimeId { get; init; }
    public string? LastRuntimeId { get; init; }
    public string? ImageId { get; init; }
    public long? LastExitCode { get; init; }
    public string? LastReason { get; init; }
}

public sealed partial class ClusterSession
{
    readonly Connection connection;
    readonly ClusterClient client;
    readonly Reply choices;
    readonly ReadOnlyMemory<byte> activationFingerprint;
    int activation;
    readonly bool direct, scale, forward, readManifest, updateManifest;
    internal ClusterSession(Connection connection, ClusterClient client, Reply choices, bool scale, bool forward,
        bool readManifest, bool updateManifest, WorkloadPolicy? workloads, bool direct, string? pin)
    {
        (this.connection, this.client, this.choices) = (connection, client, choices);
        (this.scale, this.forward, this.readManifest, this.updateManifest) = (scale, forward, readManifest, updateManifest);
        (this.workloads, this.direct) = (workloads, direct);
        activationFingerprint = choices.Fingerprint;
        if (pin == null) return;
        var expected = Convert.FromHexString(pin);
        if (activationFingerprint.Span.SequenceEqual(expected)) return;
        if (direct || !MatchesLegacyPin(Lease.Profile.LocalPath, expected, activationFingerprint.Span))
            throw new UnauthorizedAccessException("Kubeconfig changed");
        choices.Fingerprint = expected;
    }

    // The legacy single-file pin omits the final file separator. Verify both
    // digests over the same bytes so a replacement cannot authorize a different parse.
    static bool MatchesLegacyPin(string path, ReadOnlySpan<byte> expected, ReadOnlySpan<byte> native)
    {
        if (expected.Length != SHA256.HashSizeInBytes || string.IsNullOrEmpty(path) || path.Contains(Path.PathSeparator) ||
            path != Path.GetFullPath(path)) return false;
        using var file = File.OpenRead(path);
        if (file.Length > 1 << 20) return false;
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes(path + "\0"));
        hash.AppendData(bytes);
        if (!expected.SequenceEqual(hash.GetCurrentHash())) return false;
        hash.AppendData([0]);
        return native.SequenceEqual(hash.GetHashAndReset());
    }

    public SessionLease Lease => connection.Lease;
    public Reply Candidates => choices.CopyFull();
    public string[] Contexts => choices.Candidates.Select(c => c.Context).ToArray();
    public bool Active => Volatile.Read(ref activation) == 2 && !Lease.Lifetime.IsCancellationRequested;

    public async Task<State> ApproveAsync(CancellationToken token = default)
    {
        var profile = Lease.Profile;
        ArgumentException.ThrowIfNullOrWhiteSpace(profile.Context);
        if (Interlocked.CompareExchange(ref activation, 1, 0) != 0) throw new InvalidOperationException();
        try
        {
            var reply = await Call(new()
            {
                Operation = Operation.Activate,
                File = profile.LocalPath,
                Context = profile.Context,
                Fingerprint = activationFingerprint
            }, token);
            if (reply.State == State.Ok) Volatile.Write(ref activation, 2);
            else connection.End();
            return reply.State;
        }
        catch { connection.End(); throw; }
    }

    internal async Task<bool> ConfigurationCurrentAsync(CancellationToken token)
    {
        var current = await client.CallAsync(new() { Operation = Operation.Candidates, File = Lease.Profile.LocalPath }, token);
        return current.State == State.Ok && current.Fingerprint.Span.SequenceEqual(activationFingerprint.Span);
    }

    Task<Reply> Call(Request request, CancellationToken token) =>
        connection.Run($"{request.Operation} {request.Group}/{request.Version}/{request.Resource} {request.Scope} {request.Namespace} {request.Uid}", async ct =>
        {
            if (!direct && request.Operation is (Operation.PrepareWorkload or Operation.PreviewWorkload or Operation.ConfirmWorkload)
                && !await ConfigurationCurrentAsync(ct)) return new Reply { State = State.Changed };
            return await client.CallAsync(request, ct);
        }, token, request.Operation == Operation.CheckChanges
            ? result => result.State is State.Changed or State.Unchanged ? Hosting.Outcome.Confirmed : Hosting.Outcome.Rejected
            : null);

    public Task<Reply> ReadAsync(Request query, CancellationToken token = default)
    {
        Lease.ThrowIfExpired();
        if (!Active) throw new InvalidOperationException("Approval required");
        var request = query.Clone();
        if (request.Operation is not (Operation.Discover or Operation.List or Operation.Detail or Operation.Lookup or Operation.Metrics or Operation.Watch or Operation.CheckChanges))
            throw new ArgumentException("Expected a resource read");
        return Call(request, token);
    }

    /// <summary>Observe an activated collection, including re-list snapshots after cursor expiry.</summary>
    public async IAsyncEnumerable<WatchBatch> SubscribeAsync(Request query,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token = default)
    {
        Lease.ThrowIfExpired();
        if (!Active || query.Operation != Operation.Subscribe) throw new InvalidOperationException();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Lease.Lifetime, token);
        await using var subscription = client.SubscribeAsync(query, stop.Token).GetAsyncEnumerator();
        var next = subscription.MoveNextAsync().AsTask();
        WatchBatch? expired = null;
        try
        {
            // Legacy consumers expect a subscription acknowledgement even on a quiet
            // collection. Coalesce it with an immediate response (including rejection).
            if (!direct && await Task.WhenAny(next, Task.Delay(50, stop.Token)) != next)
            {
                stop.Token.ThrowIfCancellationRequested();
                yield return new() { State = State.Ok, WatchId = query.WatchId };
            }
            while (await next.ConfigureAwait(false))
            {
                stop.Token.ThrowIfCancellationRequested();
                var batch = subscription.Current;
                if (batch.State == State.Unauthorized) connection.End();
                // Native watches follow a 410 with a reset. Legacy adapters cannot
                // serialize the reset marker, so the consumer owns recovery.
                if (direct && batch.State == State.Expired) expired = batch;
                else
                {
                    expired = null;
                    yield return batch;
                    if (!direct && batch.State != State.Ok) yield break;
                }
                next = subscription.MoveNextAsync().AsTask();
            }
            if (expired != null) yield return expired;
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await ((Task)next).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    public async Task<(State State, ImmutableArray<PodSnapshot> Items)> PodsAsync(string ns, CancellationToken token = default)
    {
        var reply = await ReadAsync(new() { Operation = Operation.List, Version = "v1", Resource = "pods", Scope = Scope.Namespace, Namespace = ns }, token);
        var items = ProjectPods(reply, Lease);
        Lease.ThrowIfExpired();
        return (reply.State, items);
    }

    internal static ImmutableArray<PodSnapshot> ProjectPods(Reply reply, SessionLease lease) =>
        reply.Rows.SelectMany(row => row.Containers.Select(c => ProjectPod(row, c, lease))).ToImmutableArray();

    /// <summary>Project one container from an already authorized Pod row without reading the cluster.</summary>
    public static PodSnapshot ProjectPod(Row row, Container container, SessionLease lease)
    {
        lease.ThrowIfExpired();
        long? restarts = container.HasRestarts ? container.Restarts : null;
        var profile = lease.ProfileId.ToString();
        var runtime = container.RuntimeId.Length > 0 ? container.RuntimeId : null;
        var source = new Instance(profile, lease.Generation, row.Uid,
            runtime ?? (restarts is null ? container.Name : $"{container.Name}/{restarts}"));
        var values = container.EnvironmentValues;
        bool complete = container.EnvironmentKnown && container.Environment.All(values.ContainsKey);
        var evidence = new Evidence(source, null, container.Image.Length == 0 ? null : container.Image,
            container.EnvironmentKnown ? container.Environment.Concat(values.Keys).ToImmutableHashSet() : null,
            container.MountsKnown ? container.Mounts.Select(m => new Mount($"{profile}/pod/{row.Uid}", "volume",
                m.Name, m.Target, m.ReadOnly)).ToImmutableHashSet() : null,
            container.PortsKnown && (row.Node.Length > 0 || container.HostPorts.Count == 0)
                ? container.HostPorts.Select(p => new Port($"{profile}/node/{row.Node}", p.Address,
                    checked((int)p.Published), checked((int)p.Target), p.Protocol)).ToImmutableHashSet() : null)
        {
            Environment = complete || values.Count > 0 ? values.ToImmutableDictionary() : null,
            EnvironmentState = complete ? EvidenceState.Known : EvidenceState.Unread,
            RawJson = row.RawJson.Length == 0 ? null : row.RawJson,
            RawJsonState = row.RawJson.Length == 0 ? EvidenceState.Unread : EvidenceState.Known
        };
        return new PodSnapshot(row.Namespace, row.Name, new(evidence, row.Phase,
            container.HasReady ? container.Ready ? "Ready" : "NotReady" : null, restarts), container.Name, container.Init)
        {
            LastRuntimeId = container.LastRuntimeId.Length > 0 ? container.LastRuntimeId : null,
            RuntimeId = runtime, ImageId = container.ImageId.Length > 0 ? container.ImageId : null,
            LastExitCode = container.HasLastExitCode ? container.LastExitCode : null,
            LastReason = container.LastReason.Length > 0 ? container.LastReason : null
        };
    }

    public async Task<(State State, LogEntry? Entry)> LogsAsync(PodSnapshot pod, bool previous = false, CancellationToken token = default)
    {
        Lease.ThrowIfExpired();
        if (!Active) throw new InvalidOperationException("Approval required");
        return await ReadLogsAsync(pod, previous, Lease, Call, token);
    }

    internal static async Task<(State State, LogEntry? Entry)> ReadLogsAsync(PodSnapshot pod, bool previous,
        SessionLease lease, Func<Request, CancellationToken, Task<Reply>> call, CancellationToken token = default)
    {
        var source = pod.Overview.Evidence.Source;
        var restart = pod.Overview.Restarts;
        if (source.Generation != lease.Generation || source.Profile != lease.ProfileId.ToString() ||
            restart is null or < 0 || source.ContainerInstanceId != (pod.RuntimeId ?? $"{pod.Container}/{restart}") || previous && restart == 0)
            throw new ArgumentException("Invalid log selection");
        var query = new Request
        {
            Operation = Operation.CheckedLogs,
            Version = "v1",
            Resource = "pods",
            Scope = Scope.Namespace,
            Namespace = pod.Namespace,
            Name = pod.Name,
            Uid = source.WorkloadId,
            Container = pod.Container,
            Previous = previous,
            Attempt = new()
            {
                Init = pod.Init,
                Restarts = restart.Value,
                RuntimeId = pod.RuntimeId ?? "",
                LastRuntimeId = previous ? pod.LastRuntimeId ?? "" : ""
            }
        };
        var reply = await call(query, token);
        if (reply.State != State.Ok) return (reply.State, null);
        if (previous) source = new(source.Profile, source.Generation, source.WorkloadId, pod.LastRuntimeId ?? $"{pod.Container}/{restart - 1}");
        lease.ThrowIfExpired();
        return (State.Ok, new(source, DateTimeOffset.UtcNow, null, Channel.Combined, System.Text.Encoding.UTF8.GetString(reply.Log.Span), null));
    }

    void Require(bool granted)
    {
        Lease.ThrowIfExpired();
        if (!Active || !granted) throw new UnauthorizedAccessException();
    }

    public Task<Reply> PreviewScaleAsync(Reference deployment, int replicas, CancellationToken token = default)
    {
        Require(direct || scale);
        return Call(new() { Operation = Operation.PreviewScale, Source = deployment.Clone(), Replicas = replicas }, token);
    }

    public Task<Reply> PreviewScaleAsync(ManifestTarget target, int replicas, CancellationToken token = default)
    {
        Require(direct);
        return Call(new()
        {
            Operation = Operation.PreviewScale, Group = target.Group, Version = target.Version,
            Resource = target.Resource, Replicas = replicas,
            Source = new() { Kind = target.Kind, Namespace = target.Namespace, Name = target.Name, Uid = target.Uid }
        }, token);
    }

    public Task<Reply> RelatedAsync(Request collection, Reference parent, CancellationToken token = default)
    {
        Require(direct);
        return connection.Run("Related", ct => client.RelatedAsync(collection, parent.Clone(), ct), token);
    }

    public Task<Reply> EvictPodAsync(Reference pod, CancellationToken token = default)
    {
        Require(direct);
        return connection.Run("EvictPod", ct => client.EvictAsync(pod, ct), token);
    }

    public Task<Reply> RolloutAsync(ManifestTarget target, Rollout action, string? template = null,
        CancellationToken token = default)
    {
        Require(direct);
        return connection.Run($"Rollout {action}", ct => client.RolloutAsync(target, action, template, ct), token);
    }

    public Task<IReadOnlyList<PodLog>> AggregateLogsAsync(string ns, string container, LogOptions options,
        string labelSelector = "", string ownerUid = "", CancellationToken token = default)
    {
        Require(direct);
        return connection.Run("AggregateLogs", ct => client.AggregateLogsAsync(ns, container, options,
            labelSelector, ownerUid, ct), token);
    }

    public Task<Reply> ConfirmScaleAsync(string ticket, bool confirmZero = false, CancellationToken token = default)
    {
        Require(direct || scale);
        return Call(new() { Operation = Operation.ConfirmScale, Token = ticket, ConfirmZero = confirmZero }, token);
    }

    public Task<Reply> ResolveAsync(Reference source, uint port, CancellationToken token = default)
    {
        Require(direct || forward);
        return Call(new() { Operation = Operation.Resolve, Source = source.Clone(), Port = port }, token);
    }

    public Task<Reply> StartForwardAsync(Choice choice, uint localPort = 0, CancellationToken token = default) =>
        StartForwardAsync(choice, "127.0.0.1", localPort, token);

    public async Task<Reply> StartForwardAsync(Choice choice, string address, uint localPort = 0, CancellationToken token = default)
    {
        Require(direct || forward && address == "127.0.0.1");
        Reply reply;
        try
        {
            reply = await Call(new() { Operation = Operation.StartForward, Choice = choice.Clone(),
                Address = address, LocalPort = localPort }, token);
        }
        catch { connection.End(); throw; }
        if (reply.State == State.Ok)
        {
            var op = connection.Tasks.Start(Lease, $"forward {reply.Address}:{reply.LocalPort}");
            _ = TrackAsync(op, reply.Token);
        }
        return reply;
    }

    async Task TrackAsync(Hosting.TaskRegistry.Operation op, string id)
    {
        using (op)
        try
        {
            while (!op.Token.IsCancellationRequested)
            {
                await Task.Delay(1000, op.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                if (op.Token.IsCancellationRequested) break;
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(Lease.Lifetime);
                limit.CancelAfter(TimeSpan.FromSeconds(60));
                var status = await client.MonitorForwardAsync(id, limit.Token).ConfigureAwait(false);
                if (status.State == State.Ok) continue;
                op.Complete(status.State == State.Missing ? Hosting.Outcome.Confirmed : Hosting.Outcome.Unknown);
                return;
            }
            if (Active) await StopForwardAsync(id).ConfigureAwait(false);
            op.Complete(Hosting.Outcome.Canceled);
        }
        catch
        {
            if (!Active) op.Complete(Hosting.Outcome.Canceled);
            connection.End();
        }
    }

    public Task<Reply> StopForwardAsync(string id, CancellationToken token = default)
    {
        Require(direct || forward);
        return Call(new() { Operation = Operation.StopForward, Token = id }, token);
    }
}
