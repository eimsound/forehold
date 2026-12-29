using System.Collections.Immutable;
using Forehold.Application;
using Forehold.Clusters;
using Forehold.Connections;

namespace Forehold.Desktop.Cluster;

public sealed record ContextInfo(string Context, string Cluster, string User, string Namespace,
    string Server, bool EmbeddedCa, bool Supported);

public sealed class KubePreview
{
    readonly Func<ProfileStore, string, string[], Profile[]> import;
    readonly bool distinct;

    internal KubePreview(string file, string fingerprint, ImmutableArray<ContextInfo> contexts,
        Func<ProfileStore, string, string[], Profile[]> import, bool distinct) =>
        (File, Fingerprint, Contexts, this.import, this.distinct) = (file, fingerprint, contexts, import, distinct);

    public string File { get; }
    public string Fingerprint { get; }
    public ImmutableArray<ContextInfo> Contexts { get; }

    public Profile[] Import(ProfileStore store, IEnumerable<string> selected)
    {
        var names = selected.Take(Contexts.Length + 1).ToArray();
        var available = Contexts.Where(c => c.Supported).Select(c => c.Context).ToHashSet(StringComparer.Ordinal);
        if (names.Length == 0 || names.Length > Contexts.Length ||
            !names.All(distinct ? available.Remove : available.Contains))
            throw new ArgumentException("Select supported contexts from this preview.", nameof(selected));
        return import(store, File, names);
    }
}

public readonly record struct ClusterGrants(bool Scale = false, bool Forward = false,
    bool ReadYaml = false, bool UpdateYaml = false, WorkloadPolicy? Workloads = null);

public sealed class ClusterReview
{
    readonly IClusterIO io;
    readonly Func<CancellationToken, Task<State>> approve;
    readonly Func<string, string>? redact;
    public SessionLease Lease => io.Lease;
    public ContextInfo Context { get; }
    public string Fingerprint { get; }
    public ClusterGrants Grants { get; }
    public PodStreamPolicy? Streams { get; internal init; }

    // Advertised server capabilities are separate from the grants requested for this lease.
    internal string? RestrictedNamespace { get; init; }
    internal bool CanCreateWorkload { get; init; }
    internal bool CanApplyWorkload { get; init; }
    internal bool CanDeleteWorkload { get; init; }
    internal bool CanScale { get; init; }
    internal bool CanReadYaml { get; init; }
    internal bool CanUpdateYaml { get; init; }
    internal bool CanFollow { get; init; }
    internal bool CanExec { get; init; }
    internal bool CanForward { get; init; }
    internal Func<Task<HashSet<string>>> Running { get; init; } = () => throw new NotSupportedException();

    public bool Direct { get; private init; }

    public static ClusterReview CreateDirect(IClusterIO io, ContextInfo context, string fingerprint,
        Func<CancellationToken, Task<State>> approve) => new(io, context, fingerprint, default, null, approve)
        {
            Direct = true, CanScale = true, CanForward = true, CanReadYaml = true, CanUpdateYaml = true,
            CanCreateWorkload = true, CanApplyWorkload = true, CanDeleteWorkload = true, CanExec = true, CanFollow = true
        };

    internal ClusterReview(IClusterIO io, ContextInfo context, string fingerprint, ClusterGrants grants,
        Func<string, string>? redact, Func<CancellationToken, Task<State>> approve) =>
        (this.io, Context, Fingerprint, Grants, this.redact, this.approve) = (io, context, fingerprint, grants, redact, approve);

    public async Task<(State State, ClusterBrowser? Browser)> ApproveAsync(CancellationToken token = default)
    {
        Lease.ThrowIfExpired();
        var state = await approve(token).ConfigureAwait(false);
        if (state != State.Ok) return (state, null);
        Lease.ThrowIfExpired();
        return (state, Direct ? ClusterBrowser.CreateDirect(io) : new ClusterBrowser(io, Grants, redact, TimeProvider.System) { Streams = Streams });
    }
}
