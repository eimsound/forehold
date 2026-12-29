using System.Collections.Immutable;
using Forehold.Clusters;

namespace Forehold.Desktop.Cluster;

public sealed record ObjectIdentity(string Kind, string Namespace, string Name, string Uid)
{
    internal static ObjectIdentity From(Reference r) => new(r.Kind, r.Namespace, r.Name, r.Uid);
}

public sealed record ScaleReview(ObjectIdentity Target, string Revision, int Before, int Requested,
    int Server, DateTimeOffset ExpiresAt);
public sealed record ScaleOutcome(State State, string Revision, int? Replicas);
public sealed record ForwardTarget(ObjectIdentity Source, uint Port, ObjectIdentity Pod,
    uint Remote, ObjectIdentity? Evidence);

public sealed class ForwardHandle
{
    public ForwardTarget Target { get; }
    public string Address { get; }
    public uint LocalPort { get; }
    public Guid Generation { get; }
    internal readonly string Token;
    internal Task<State>? Stop;

    internal ForwardHandle(ForwardTarget target, Reply reply, Guid generation) =>
        (Target, Address, LocalPort, Generation, Token) = (target, reply.Address, reply.LocalPort, generation, reply.Token);
}

public sealed partial class ClusterBrowser
{
    sealed class Pending<T>(ResourceItem row, int parameter) where T : class
    {
        internal readonly ResourceItem Row = row;
        internal readonly int Parameter = parameter;
        internal readonly ReadSlot<T> Slot = new();
        internal string? Ticket;
        internal Choice[]? Choices;
    }

    static Reference Source(ResourceItem item) => new()
    {
        Kind = item.Type.Kind, Namespace = item.Namespace, Name = item.Name, Uid = item.Uid
    };

    Pending<T> Prepare<T>(ResourceItem item, int parameter) where T : class
    {
        Check();
        var view = active ?? throw new InvalidOperationException();
        view.RequireCurrent(item, action: true);
        if (item.Revision.Length == 0) throw new InvalidOperationException("Missing resource version.");
        if (view.PendingAction is Pending<T> p && p.Row == item && p.Parameter == parameter && p.Slot.Pending != null)
            return p;
        var next = new Pending<T>(item, parameter);
        view.PendingAction = next;
        return next;
    }

    public Task<Observation<ScaleReview>> PreviewScaleAsync(ResourceItem deployment, int replicas)
    {
        if (!Direct && !Grants.Scale) throw new UnauthorizedAccessException();
        ArgumentOutOfRangeException.ThrowIfNegative(replicas);
        if (!Direct && deployment.Type is not { Projection: Projection.Replicas, Resource: "deployments", Kind: "Deployment" })
            throw new ArgumentException("Select an apps/v1 Deployment.");
        lock (Gate)
        {
            var p = Prepare<ScaleReview>(deployment, replicas);
            var view = active!;
            return Read<ScaleReview>(p.Slot, true, default, async () =>
            {
                var reply = await (Direct ? io.PreviewScaleAsync(TargetFor(deployment), replicas)
                    : io.PreviewAsync(Source(deployment), replicas)).ConfigureAwait(false);
                if (reply.State != State.Ok) return (reply.State, null);
                var plan = reply.Plan;
                if (plan?.Target == null || !plan.Target.Equals(Source(deployment)) || plan.Requested != replicas
                    || plan.Token.Length == 0) throw new InvalidDataException("Invalid scale plan.");
                p.Ticket = plan.Token;
                return (State.Ok, new ScaleReview(ObjectIdentity.From(plan.Target), plan.Revision, plan.Before,
                    replicas, plan.Server, DateTimeOffset.FromUnixTimeMilliseconds(plan.ExpiresUnixMs)));
            }, view, () => view.PendingAction == p, completed: view.ActionReviewed);
        }
    }

    public async Task<ScaleOutcome> ConfirmScaleAsync(ScaleReview reviewed, bool confirmZero = false)
    {
        Task<Reply> reply;
        lock (Gate)
        {
            Check();
            if (active?.PendingAction is not Pending<ScaleReview> p || p.Ticket == null ||
                p.Slot.Latest is not { IsStale: false } latest || !ReferenceEquals(reviewed, latest.Value)
                || reviewed.ExpiresAt <= clock.GetUtcNow()) throw new InvalidOperationException("Review a new plan.");
            active.RequireCurrent(p.Row, action: true);
            if (reviewed.Requested == 0 && !confirmZero) return new(State.ZeroConfirmationRequired, "", null);
            AcquireCommand();
            active.Invalidate();
            reply = Dispatch(() => io.ConfirmAsync(p.Ticket, confirmZero));
        }
        // Application preserves Submitted/Uncertain even across a simultaneous lease loss.
        var result = await reply.ConfigureAwait(false);
        return new(result.State, result.Revision, result.HasReplicas ? result.Replicas : null);
    }

    public Task<Observation<ImmutableList<ForwardTarget>>> ResolveAsync(ResourceItem source, uint port)
    {
        if (!Direct && !Grants.Forward) throw new UnauthorizedAccessException();
        if (port is 0 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        if (!(Direct && source.Type.Kind is "StatefulSet" or "ReplicaSet") && source.Type is not ({ Projection: Projection.Pod, Kind: "Pod" }
            or { Projection: Projection.Service, Kind: "Service" }
            or { Projection: Projection.Replicas, Resource: "deployments", Kind: "Deployment" }))
            throw new ArgumentException("Select a Pod, Service or Deployment.");
        lock (Gate)
        {
            var p = Prepare<ImmutableList<ForwardTarget>>(source, (int)port);
            var view = active!;
            return Read<ImmutableList<ForwardTarget>>(p.Slot, true, default, async () =>
            {
                var reply = await io.ResolveAsync(Source(source), port).ConfigureAwait(false);
                if (reply.State != State.Ok) return (reply.State, null);
                p.Choices = [.. reply.Choices];
                return (State.Ok, p.Choices.Select(c => new ForwardTarget(ObjectIdentity.From(c.Source), c.Port,
                    ObjectIdentity.From(c.Pod), c.Remote, c.Evidence?.Uid.Length > 0 ? ObjectIdentity.From(c.Evidence) : null))
                    .ToImmutableList());
            }, view, () => view.PendingAction == p, completed: view.ActionReviewed);
        }
    }

    public Task<(State State, ForwardHandle? Handle)> StartForwardAsync(ForwardTarget target, uint localPort = 0) =>
        StartForwardAsync(target, "127.0.0.1", localPort);

    public async Task<(State State, ForwardHandle? Handle)> StartForwardAsync(ForwardTarget target, string address, uint localPort = 0)
    {
        if (!Direct && address != "127.0.0.1") throw new UnauthorizedAccessException();
        if (localPort > 65535) throw new ArgumentOutOfRangeException(nameof(localPort));
        Task<Reply> reply;
        lock (Gate)
        {
            Check();
            if (active?.PendingAction is not Pending<ImmutableList<ForwardTarget>> p ||
                p.Slot.Latest is not { IsStale: false } latest ||
                latest.Value!.FindIndex(t => ReferenceEquals(t, target)) is not (>= 0 and var index))
                throw new InvalidOperationException("Resolve and review the target.");
            active.RequireCurrent(p.Row, action: true);
            AcquireCommand();
            active.PendingAction = null;
            reply = Dispatch(() => io.StartAsync(p.Choices![index], address, localPort), active);
        }
        var result = await reply.ConfigureAwait(false);
        Lease.ThrowIfExpired();
        return result.State == State.Ok ? (result.State, new(target, result, Lease.Generation)) : (result.State, null);
    }

    public Task<State> StopForwardAsync(ForwardHandle handle)
    {
        lock (Gate)
        {
            Lease.ThrowIfExpired();
            if (handle.Generation != Lease.Generation) throw new InvalidOperationException();
            if (handle.Stop is { IsCompleted: false } pending) return pending;
            if (handle.Stop is { IsCompletedSuccessfully: true } prior &&
                prior.Result is State.Stopped or State.Missing or State.Interrupted)
                throw new InvalidOperationException("Forward already ended.");
            return handle.Stop = Stop(handle.Token);
        }
    }

    async Task<State> Stop(string token)
    {
        await wire.WaitAsync(Lease.Lifetime).ConfigureAwait(false);
        var reply = await Dispatch(() => io.StopAsync(token)).ConfigureAwait(false);
        return reply.State;
    }

    public Task<Reply> EvictPodAsync(ResourceItem pod)
    {
        if (pod.Type.Gvr != ResourceType.Pods.Gvr) throw new ArgumentException("Select a Pod.");
        return Mutate(pod, () => io.EvictPodAsync(Source(pod)));
    }

    public Task<Reply> RolloutAsync(ResourceItem item, Rollout action, string? template = null) =>
        Mutate(item, () => io.RolloutAsync(TargetFor(item), action, template));

    Task<Reply> Mutate(ResourceItem item, Func<Task<Reply>> submit)
    {
        lock (Gate)
        {
            Check();
            if (!Direct) throw new UnauthorizedAccessException();
            var view = active ?? throw new InvalidOperationException();
            view.RequireCurrent(item, action: true);
            AcquireCommand();
            view.Invalidate();
            return Dispatch(submit);
        }
    }

    public async Task<Reply> RelatedAsync(Request collection, ResourceItem parent)
    {
        ArgumentNullException.ThrowIfNull(collection);
        ArgumentNullException.ThrowIfNull(parent);
        Request request;
        Reference source;
        lock (Gate)
        {
            Check();
            if (!Direct) throw new UnauthorizedAccessException();
            (active ?? throw new InvalidOperationException()).RequireCurrent(parent);
            request = collection.Clone();
            source = Source(parent);
        }
        var reply = await io.RelatedAsync(request, source).ConfigureAwait(false);
        CompleteRead(reply.State == State.Unauthorized);
        return reply;
    }

    public async Task<IReadOnlyList<Clusters.PodLog>> AggregateLogsAsync(string ns, string container,
        LogOptions options, string labelSelector = "", string ownerUid = "")
    {
        ArgumentNullException.ThrowIfNull(ns);
        ArgumentNullException.ThrowIfNull(container);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(labelSelector);
        ArgumentNullException.ThrowIfNull(ownerUid);
        lock (Gate)
        {
            Check();
            if (!Direct) throw new UnauthorizedAccessException();
        }
        var logs = await io.AggregateLogsAsync(ns, container, options, labelSelector, ownerUid).ConfigureAwait(false);
        CompleteRead(logs.Any(log => log.Result.State == State.Unauthorized));
        return logs;
    }

    void CompleteRead(bool requiresApproval)
    {
        lock (Gate)
        {
            Lease.ThrowIfExpired();
            if (requiresApproval) unauthorized = true;
        }
    }

    // Commands never queue behind an unbounded sequence of navigations or replay automatically.
    void AcquireCommand()
    {
        if (wire.WaitAsync(0) is not { IsCompletedSuccessfully: true, Result: true })
            throw new InvalidOperationException("Cluster session busy.");
    }

    // The caller has already reserved the wire and consumed any review under Gate.
    // Cross that lock on the pool before entering the potentially synchronous call.
    Task<Reply> Dispatch(Func<Task<Reply>> send, ResourceView? forwardSource = null) => Task.Run(async () =>
    {
        try
        {
            lock (Gate) Lease.ThrowIfExpired();
            var result = await send().ConfigureAwait(false);
            lock (Gate)
            {
                if (result.State == State.Unauthorized) unauthorized = true;
                if (result.State is State.Changed or State.Missing) forwardSource?.Invalidate();
            }
            return result;
        }
        finally { wire.Release(); }
    });
}
