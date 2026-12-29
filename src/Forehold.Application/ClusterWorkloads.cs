using System.Text.Json.Serialization;
using Forehold.Clusters;
using Forehold.Connections;

namespace Forehold.Application;

public sealed record WorkloadPolicy(string Namespace, bool Create = false, bool Apply = false, bool Delete = false);

public sealed partial class DesktopSlot
{
    public Task<ClusterSession> PinnedWorkloadCandidatesAsync(Profile profile, string binary, string sha256,
        string fingerprintHex, WorkloadPolicy policy, bool readManifest = false, bool updateManifest = false,
        bool scale = false, bool forward = false, PodStreamPolicy? streams = null, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentException.ThrowIfNullOrWhiteSpace(fingerprintHex);
        if (!PodStreamOwner.ValidLabel(policy.Namespace) || streams != null && streams.Namespace != policy.Namespace)
            throw new ArgumentException("Select one namespace.", nameof(policy));
        if (!(policy.Create || policy.Apply || policy.Delete) || (policy.Apply || policy.Delete) && !readManifest)
            throw new UnauthorizedAccessException();
        return Cluster(profile, fingerprintHex, scale, forward, token,
            readManifest, updateManifest, streams, policy);
    }
}

/// <summary>Confidential, session-bound ticket. Only explicit previews include YAML. Keep in memory until approval or dismissal.</summary>
public sealed class WorkloadReview
{
    readonly WorkloadPreview preview;
    internal readonly ClusterSession Owner;
    internal readonly object Identity = new();
    internal string Ticket => preview.Token;
    internal readonly string? ApplyDraft;
    internal WorkloadReview(ClusterSession owner, WorkloadPreview preview, string? draft) =>
        (Owner, this.preview, ApplyDraft) = (owner, preview, draft);

    public ManifestTarget Target => preview.Target.Clone();
    public WorkloadAction Action => preview.Action;
    public DateTimeOffset Expires => DateTimeOffset.FromUnixTimeMilliseconds(preview.ExpiresUnixMs);
    [JsonIgnore] public string BeforeYaml => preview.BeforeYaml;
    [JsonIgnore] public string AfterYaml => preview.AfterYaml;
    public bool CanConfirm => Owner.IsCurrent(this);
    public void Discard() => Owner.Discard(this);

    /// <summary>One bounded replacement hunk. For side-by-side editors use BeforeYaml and AfterYaml.</summary>
    public string Diff()
    {
        if (BeforeYaml == AfterYaml) return "";
        var before = BeforeYaml.Split('\n');
        var after = AfterYaml.Split('\n');
        int first = 0, left = before.Length - 1, right = after.Length - 1;
        while (first < left && first < right && before[first] == after[first]) first++;
        while (left > first && right > first && before[left - 1] == after[right - 1]) { left--; right--; }
        var diff = new System.Text.StringBuilder();
        diff.Append($"@@ -{(left == first ? first : first + 1)},{left - first} +{(right == first ? first : first + 1)},{right - first} @@\n");
        for (int i = first; i < left; i++) diff.Append('-').Append(before[i]).Append('\n');
        for (int i = first; i < right; i++) diff.Append('+').Append(after[i]).Append('\n');
        return diff.ToString();
    }
}

public sealed partial class ClusterSession
{
    readonly WorkloadPolicy? workloads;
    object? currentReview; // Identity only. The session never retains confidential YAML.
    readonly SemaphoreSlim management = new(1, 1);

    public string? WorkloadNamespace => workloads?.Namespace;
    public bool CanCreateWorkload => Active && !Lease.ReadOnly && (direct || workloads?.Create == true);
    public bool CanApplyWorkload => CanReadManifest && !Lease.ReadOnly && (direct || workloads?.Apply == true);
    public bool CanDeleteWorkload => CanReadManifest && !Lease.ReadOnly && (direct || workloads?.Delete == true);

    internal bool IsCurrent(WorkloadReview review) =>
        Active && Volatile.Read(ref currentReview) == review.Identity && DateTimeOffset.UtcNow < review.Expires;

    internal bool Discard(WorkloadReview review) =>
        Interlocked.CompareExchange(ref currentReview, null, review.Identity) == review.Identity;

    public Task<(State State, WorkloadReview? Review)> PrepareCreateAsync(string yaml, CancellationToken token = default) =>
        ReviewWorkloadAsync(Operation.PrepareWorkload, WorkloadAction.Create, null, yaml, token);

    public Task<(State State, WorkloadReview? Review)> PrepareDeleteAsync(ManifestTarget target, CancellationToken token = default) =>
        ReviewWorkloadAsync(Operation.PrepareWorkload, WorkloadAction.Delete, target, "", token);

    public Task<(State State, WorkloadReview? Review)> PreviewCreateAsync(string yaml, CancellationToken token = default) =>
        ReviewWorkloadAsync(Operation.PreviewWorkload, WorkloadAction.Create, null, yaml, token);

    public Task<(State State, WorkloadReview? Review)> PreviewApplyAsync(ManifestTarget target, string yaml,
        CancellationToken token = default) => ReviewWorkloadAsync(Operation.PreviewWorkload, WorkloadAction.Apply, target, yaml, token);

    public Task<(State State, WorkloadReview? Review)> PreviewDeleteAsync(ManifestTarget target,
        CancellationToken token = default) => ReviewWorkloadAsync(Operation.PreviewWorkload, WorkloadAction.Delete, target, "", token);

    void RequireWorkload(WorkloadAction action, ManifestTarget? target)
    {
        Require(action switch
        {
            WorkloadAction.Create => CanCreateWorkload,
            WorkloadAction.Apply => CanApplyWorkload,
            WorkloadAction.Delete => CanDeleteWorkload,
            _ => false
        });
        if (!direct && target != null && target.Namespace != WorkloadNamespace) throw new UnauthorizedAccessException();
    }

    async Task<(State State, WorkloadReview? Review)> ReviewWorkloadAsync(Operation operation, WorkloadAction action,
        ManifestTarget? target, string yaml, CancellationToken token)
    {
        var selected = target?.Clone();
        await management.WaitAsync(token);
        try
        {
            Interlocked.Exchange(ref currentReview, null);
            RequireWorkload(action, selected);
            ArgumentNullException.ThrowIfNull(yaml);
            if (action != WorkloadAction.Create && (selected == null || selected.Uid == "" || selected.Revision == ""))
                return (State.Invalid, null);
            if (operation == Operation.PrepareWorkload && action == WorkloadAction.Delete)
            {
                var current = await ReadManifestAsync(selected!, token);
                if (current.State != State.Ok) return (current.State, null);
            }
            var request = new Request { Operation = operation, WorkloadAction = action, Manifest = selected, Yaml = yaml };
            // Resolve the namespace before sending a scoped create draft for server-side dry-run.
            if (!direct && action == WorkloadAction.Create && operation == Operation.PreviewWorkload)
            {
                request.Operation = Operation.PrepareWorkload;
                var resolved = await Call(request, token);
                if (resolved.State != State.Ok) return (resolved.State, null);
                if (resolved.WorkloadPreview == null) return (State.Invalid, null);
                request.Manifest = resolved.WorkloadPreview.Target;
                if (request.Manifest.Namespace != WorkloadNamespace) return (State.Denied, null);
                request.Operation = operation;
            }
            var reply = await Call(request, token);
            Lease.ThrowIfExpired();
            if (reply.State != State.Ok) return (reply.State, null);
            if (reply.WorkloadPreview == null) return (State.Invalid, null);
            if (!direct && reply.WorkloadPreview.Target.Namespace != WorkloadNamespace) return (State.Denied, null);
            var review = new WorkloadReview(this, reply.WorkloadPreview,
                !direct && action == WorkloadAction.Apply ? yaml : null);
            Volatile.Write(ref currentReview, review.Identity);
            return (State.Ok, review);
        }
        finally { management.Release(); }
    }

    public async Task<(State State, ManifestTarget? Target)> ConfirmWorkloadAsync(WorkloadReview review,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(review);
        if (review.Owner != this) throw new InvalidOperationException("Review belongs to another session.");
        await management.WaitAsync(token);
        try
        {
            var expected = review.Target;
            RequireWorkload(review.Action, expected);
            if (!Discard(review) || DateTimeOffset.UtcNow >= review.Expires) return (State.Expired, null);
            if (review.Action == WorkloadAction.Delete)
            {
                var current = await ReadManifestAsync(expected, token);
                if (current.State != State.Ok) return (current.State == State.Conflict ? State.Changed : current.State, null);
            }
            if (review.ApplyDraft != null)
            {
                var check = await Call(new() { Operation = Operation.PreviewWorkload, WorkloadAction = review.Action,
                    Manifest = expected, Yaml = review.ApplyDraft }, token);
                if (check.State != State.Ok) return (check.State, null);
                if (check.WorkloadPreview?.AfterYaml != review.AfterYaml) return (State.Changed, null);
            }
            var reply = await Call(new() { Operation = Operation.ConfirmWorkload, Token = review.Ticket }, token);
            if (reply.State != State.Submitted) return (reply.State, null);
            if (reply.SubmittedTarget is not { } actual) return (State.Uncertain, null);
            if (review.Action == WorkloadAction.Create) expected.Uid = actual.Uid;
            if (review.Action != WorkloadAction.Delete) expected.Revision = actual.Revision;
            if (!expected.Equals(actual)) return (State.Uncertain, null);
            return (State.Submitted, Active ? actual : null);
        }
        finally { management.Release(); }
    }
}
