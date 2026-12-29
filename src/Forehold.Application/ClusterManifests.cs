using Forehold.Clusters;

namespace Forehold.Application;

/// <summary>A baseline for one editor. Never log or serialize this document.</summary>
public sealed class ClusterManifest
{
    readonly ManifestTarget target;
    readonly ClusterSession owner;
    readonly bool editable;
    int busy;

    internal ClusterManifest(ClusterSession owner, ManifestTarget target, Reply reply)
    {
        this.owner = owner;
        editable = reply.ManifestEditable;
        this.target = target.Clone();
        this.target.Revision = reply.Revision;
        Yaml = reply.Yaml;
    }

    public ManifestTarget Target => target.Clone();
    public string Yaml { get; }
    /// <summary>Local grant and server capability only. Kubernetes still checks RBAC on each request.</summary>
    public bool CanUpdate => editable && owner.CanUpdateManifest && Volatile.Read(ref busy) == 0;

    internal void Begin(ClusterSession session)
    {
        if (session != owner) throw new InvalidOperationException("Manifest belongs to another session.");
        if (!editable) throw new UnauthorizedAccessException();
        if (Interlocked.CompareExchange(ref busy, 1, 0) != 0)
            throw new InvalidOperationException("Manifest is busy or no longer current.");
    }

    internal void Release() => Volatile.Write(ref busy, 0);
}

public sealed partial class ClusterSession
{
    public bool CanReadManifest => Active && (direct || readManifest);
    public bool CanUpdateManifest => CanReadManifest && (direct || updateManifest) && !Lease.ReadOnly;

    public async Task<(State State, ClusterManifest? Document)> ReadManifestAsync(ManifestTarget target,
        CancellationToken token = default)
    {
        Require(CanReadManifest);
        var selected = target.Clone();
        var reply = await Call(new() { Operation = Operation.ReadManifest, Manifest = selected }, token);
        Lease.ThrowIfExpired();
        return (reply.State, reply.State == State.Ok ? new(this, selected, reply) : null);
    }

    public async Task<(State State, string? Yaml)> DryRunManifestAsync(ClusterManifest document, string yaml,
        CancellationToken token = default)
    {
        var reply = await EditManifestAsync(Operation.DryRunManifest, document, yaml, token);
        Lease.ThrowIfExpired();
        return (reply.State, reply.State == State.Ok ? reply.Yaml : null);
    }

    public async Task<(State State, ClusterManifest? Document)> SaveManifestAsync(ClusterManifest document, string yaml,
        CancellationToken token = default)
    {
        var reply = await EditManifestAsync(Operation.SaveManifest, document, yaml, token);
        // Report dispatch even if the lease expired, but fence publication of the new YAML.
        return (reply.State, reply.State == State.Submitted && Active ? new(this, document.Target, reply) : null);
    }

    async Task<Reply> EditManifestAsync(Operation operation, ClusterManifest document, string yaml, CancellationToken token)
    {
        Require(CanUpdateManifest);
        ArgumentNullException.ThrowIfNull(yaml);
        document.Begin(this);
        bool release = false;
        try
        {
            var reply = await Call(new() { Operation = operation, Manifest = document.Target, Yaml = yaml }, token);
            // A submitted or ambiguous write consumes this baseline even if the RV didn't advance.
            release = reply.State is not (State.Submitted or State.Uncertain or State.Conflict or State.Changed or State.Missing or State.Expired or State.Unauthorized);
            return reply;
        }
        finally
        {
            if (release) document.Release();
        }
    }
}
