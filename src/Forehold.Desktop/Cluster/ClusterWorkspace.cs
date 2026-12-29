using Forehold.Application;
using Forehold.Clusters;
using Forehold.Connections;
using Forehold.Hosting;

namespace Forehold.Desktop.Cluster;

/// <summary>One desktop owner and selection. Every open replaces the previous lease.</summary>
public sealed class ClusterWorkspace(TaskRegistry tasks) : IAsyncDisposable
{
    readonly DesktopSlot slot = new(tasks);
    public SessionLease? Current => slot.Current;

    static KubePreview Preview(string file, Reply reply) =>
        new(file, Convert.ToHexString(reply.Fingerprint.Span),
            [.. reply.Candidates.Select(c => new ContextInfo(c.Context, c.Cluster, c.User, c.Namespace,
                c.Server, c.EmbeddedCa, c.Supported))],
            static (store, path, names) => store.ImportContexts(path, names), distinct: false);

    public async Task<KubePreview> PreviewAsync(string file, CancellationToken token = default)
    {
        var previous = Current;
        Profile profile;
        try { profile = Profile.Create(file); }
        catch
        {
            if (previous != null) await DisconnectAsync(previous).ConfigureAwait(false);
            throw;
        }
        var session = await slot.CandidatesAsync(profile, token)
            .ConfigureAwait(false);
        try
        {
            var preview = Preview(file, session.Candidates);
            session.Lease.ThrowIfExpired();
            return preview;
        }
        finally { await slot.DisconnectAsync(session.Lease).ConfigureAwait(false); }
    }

    public async Task<ClusterReview> ReviewAsync(Profile profile, string? approvedFingerprint = null,
        CancellationToken token = default)
    {
        var previous = Current;
        if (profile?.Target is not KubeconfigTarget || string.IsNullOrWhiteSpace(profile.Context))
        {
            if (previous != null) await DisconnectAsync(previous).ConfigureAwait(false);
            throw new ArgumentException("Select a typed kubeconfig profile.", nameof(profile));
        }
        if (approvedFingerprint == null)
        {
            var candidate = await slot.CandidatesAsync(profile, token).ConfigureAwait(false);
            approvedFingerprint = Convert.ToHexString(candidate.Candidates.Fingerprint.Span);
        }
        var session = await slot.OpenClusterAsync(profile, approvedFingerprint, token).ConfigureAwait(false);
        try
        {
            var preview = Preview(profile.LocalPath, session.Candidates);
            var exact = preview.Contexts.SingleOrDefault(c => c.Context == profile.Context)
                ?? throw new InvalidDataException("Selected context is absent.");
            session.Lease.ThrowIfExpired();
            return ClusterReview.CreateDirect(new DirectClusterIO(session), exact, preview.Fingerprint, session.ApproveAsync);
        }
        catch
        {
            await slot.DisconnectAsync(session.Lease).ConfigureAwait(false);
            throw;
        }
    }

    public Task DisconnectAsync(SessionLease expected) => slot.DisconnectAsync(expected);
    public ValueTask DisposeAsync() => slot.DisposeAsync();
}
