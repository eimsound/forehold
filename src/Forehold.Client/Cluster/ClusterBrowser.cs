using System.Collections.Immutable;
using Forehold.Clusters;
using Forehold.Connections;
using Scope = Forehold.Clusters.Scope;

namespace Forehold.Desktop.Cluster;

/// <summary>Value can be the previous successful snapshot when State is an error.</summary>
public sealed class Observation<T> where T : class
{
    readonly Func<bool> current;
    readonly TimeProvider clock;
    readonly long observed;
    public State State { get; }
    public T? Value { get; }
    public DateTimeOffset AttemptedAt { get; }
    public DateTimeOffset? ObservedAt { get; }
    public bool IsCurrent => current();
    public bool IsStale => State != State.Ok || !IsCurrent || clock.GetElapsedTime(observed) >= MaxAge;
    public TimeSpan MaxAge { get; }

    internal Observation(Observation<T> snapshot, ResourceView view)
    {
        (State, Value, AttemptedAt, ObservedAt) = (snapshot.State, snapshot.Value, snapshot.AttemptedAt, snapshot.ObservedAt);
        (clock, observed, MaxAge) = (snapshot.clock, snapshot.observed, snapshot.MaxAge);
        current = () => view.IsCurrent && snapshot.IsCurrent;
    }

    // A watch can replace projected rows. It cannot renew a privileged
    // observation or extend the original time window for action reviews.
    internal Observation(Observation<T> snapshot, T value, Func<bool> current)
    {
        (State, Value, AttemptedAt, ObservedAt) = (snapshot.State, value, snapshot.AttemptedAt, snapshot.ObservedAt);
        (clock, observed, MaxAge) = (snapshot.clock, snapshot.observed, snapshot.MaxAge);
        this.current = current;
    }

    internal Observation(State state, T? value, Observation<T>? prior, TimeProvider clock,
        TimeSpan maxAge, Func<bool> current)
    {
        (State, this.clock, MaxAge, this.current) = (state, clock, maxAge, current);
        observed = clock.GetTimestamp();
        AttemptedAt = clock.GetUtcNow();
        ObservedAt = state == State.Ok ? AttemptedAt : prior?.ObservedAt;
        Value = state == State.Ok ? value ?? throw new InvalidDataException() : prior?.Value;
    }
}

internal sealed class ReadSlot<T> where T : class
{
    internal Task<Observation<T>>? Pending;
    internal Observation<T>? Latest;
    internal bool Invalid;
}

public sealed partial class ClusterBrowser
{
    internal readonly Lock Gate = new();
    readonly SemaphoreSlim wire = new(1);
    readonly IClusterIO io;
    readonly TimeProvider clock;
    readonly Func<string, string>? redact;
    internal readonly ReadSlot<ResourcePage> NamespacePage = new();
    readonly ReadSlot<ImmutableList<ApiGroup>> groups = new();
    readonly Dictionary<(string, string), ReadSlot<ImmutableList<ResourceType>>> discovery = [];
    ResourceView? active;
    int outstanding;
    bool unauthorized;

    public ClusterGrants Grants { get; }
    public SessionLease Lease => io.Lease;
    public bool Direct { get; private init; }
    public bool CanReadLogs => Direct || redact != null;

    public static ClusterBrowser CreateDirect(IClusterIO io, TimeProvider? clock = null) =>
        new(io, default, null, clock ?? TimeProvider.System) { Direct = true };
    public bool RequiresApproval { get { lock (Gate) return unauthorized || Lease.Lifetime.IsCancellationRequested; } }

    internal ClusterBrowser(IClusterIO io, ClusterGrants grants, Func<string, string>? redact, TimeProvider clock) =>
        (this.io, Grants, this.redact, this.clock) = (io, grants, redact, clock);

    internal void Check()
    {
        Lease.ThrowIfExpired();
        if (unauthorized) throw new UnauthorizedAccessException("Review and approve again.");
    }

    internal bool Current(ResourceView view)
    {
        lock (Gate) return active == view && !RequiresApproval;
    }

    public ResourceView Select(ResourceType type, string scope)
    {
        ArgumentNullException.ThrowIfNull(type);
        if (type.Namespaced ? scope != ResourceView.All && !ValidNamespace(scope) : scope != "")
            throw new ArgumentException("Use an explicit namespace or * for namespaced resources and empty scope for cluster resources.");
        lock (Gate)
        {
            Check();
            if (type.Generation is Guid generation && generation != Lease.Generation)
                throw new InvalidOperationException("Discover this resource in the current session.");
            if (active?.Namespace == scope && active.Type.Gvr == type.Gvr && active.Type.Kind == type.Kind) return active;
            active?.Retire();
            return active = new(this, type, scope);
        }
    }

    public void ClearSelection()
    {
        lock (Gate)
        {
            active?.Retire();
            active = null;
        }
    }

    static bool ValidNamespace(string ns) => ns is { Length: > 0 and <= 63 } && ns[0] != '-' && ns[^1] != '-'
        && ns.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-');

    public Task<Observation<ResourcePage>> NamespacesAsync(bool refresh = false, CancellationToken token = default)
    {
        lock (Gate)
        {
            var result = Read(NamespacePage, refresh, token, () => Query(new Request { Operation = Operation.List,
                Resource = "namespaces", Version = "v1", Scope = Scope.Cluster }, r => new ResourcePage(ResourceType.Namespaces, r)));
            if (NamespacePage.Pending != null && active is { UsesNamespacePage: true })
                active.ClearDetail();
            return result;
        }
    }

    public Task<Observation<ImmutableList<ApiGroup>>> GroupsAsync(bool refresh = false, CancellationToken token = default) =>
        Read(groups, refresh, token, () => Query(new Request { Operation = Operation.Discover }, r =>
            r.GroupVersions.Distinct(StringComparer.Ordinal).Select(gv => gv.Split('/', 2))
                .GroupBy(parts => parts.Length == 1 ? "" : parts[0], parts => parts[^1])
                .Select(g => new ApiGroup(g.Key, [.. g])).ToImmutableList()), discoveryRead: true);

    public Task<Observation<ImmutableList<ResourceType>>> DiscoverAsync(string group, string version,
        bool refresh = false, CancellationToken token = default)
    {
        lock (Gate)
        {
            Check();
            var key = (group, version);
            if (!discovery.TryGetValue(key, out var slot))
            {
                bool known = ResourceType.BuiltIns.Any(t => t.Group == group && t.Version == version)
                    || groups.Latest?.Value?.Any(g => g.Group == group && g.Versions.Contains(version)) == true;
                if (!known) throw new ArgumentException("Select an advertised API version.");
                if (discovery.Count >= 64)
                {
                    var victim = discovery.First(x => x.Value.Pending == null);
                    victim.Value.Invalid = true;
                    discovery.Remove(victim.Key);
                }
                discovery.Add(key, slot = new());
            }
            return Read(slot, refresh, token, () => Query(new Request
            {
                Operation = Operation.Discover, Group = group, Version = version
            }, r => r.Resources.Select(res => ResourceType.Discovered(Lease.Generation, group, version, res)).ToImmutableList()),
                discoveryRead: true);
        }
    }

    internal async Task<State> CheckList(Request request)
    {
        var result = await io.ReadAsync(request).ConfigureAwait(false);
        return result.State == State.Ok ? State.Unavailable : result.State;
    }

    internal async Task<(State, T?)> Query<T>(Request request, Func<Reply, T> project, bool related = false) where T : class
    {
        var reply = await (related ? io.ReadRelatedAsync(request) : io.ReadAsync(request)).ConfigureAwait(false);
        return (reply.State, reply.State == State.Ok ? project(reply) : null);
    }

    // Hold at most one exchange and a small number of distinct queued reads. Only cancel the
    // queue or a caller's wait. Other readers may still need the result.
    internal Task<Observation<T>> Read<T>(ReadSlot<T> slot, bool refresh, CancellationToken token,
        Func<Task<(State, T?)>> fetch, ResourceView? view = null, Func<bool>? valid = null,
        bool discoveryRead = false, Action<State>? completed = null) where T : class
    {
        lock (Gate)
        {
            Check();
            token.ThrowIfCancellationRequested();
            view?.Check();
            if (slot.Pending != null) return slot.Pending.WaitAsync(token);
            if (!refresh && slot.Latest != null) return Task.FromResult(slot.Latest);
            if (outstanding >= 8) throw new InvalidOperationException("Too many pending cluster requests.");
            outstanding++;
            slot.Invalid = true;
            var queue = view?.Queue ?? Lease.Lifetime;
            bool Valid() => (view == null || Current(view)) && (valid?.Invoke() ?? true);
            slot.Pending = Task.Run(async () =>
            {
                bool entered = false;
                try
                {
                    await wire.WaitAsync(queue).ConfigureAwait(false);
                    entered = true;
                    lock (Gate)
                    {
                        Check();
                        if (!Valid()) throw new OperationCanceledException();
                    }
                    var (state, value) = await fetch().ConfigureAwait(false);
                    lock (Gate)
                    {
                        Lease.ThrowIfExpired();
                        var publish = Valid();
                        if (state == State.Unauthorized) unauthorized = true;
                        if (!publish) throw new OperationCanceledException();
                        completed?.Invoke(state);
                        Observation<T>? result = null;
                        bool CurrentResult()
                        {
                            lock (Gate) return !RequiresApproval && Valid() && !slot.Invalid && slot.Latest == result;
                        }
                        result = new(state, value, slot.Latest, clock,
                            discoveryRead ? TimeSpan.FromMinutes(5) : TimeSpan.FromSeconds(30), CurrentResult);
                        slot.Invalid = false;
                        return slot.Latest = result;
                    }
                }
                finally
                {
                    lock (Gate)
                    {
                        slot.Pending = null;
                        outstanding--;
                    }
                    if (entered) wire.Release();
                }
            });
            return slot.Pending.WaitAsync(token);
        }
    }
}
