using Forehold.Clusters;

namespace Forehold.Desktop.Cluster;

// A remote adapter keeps its opaque handle inside the two callbacks.
internal interface IWorkloadIO
{
    Task<(State State, WorkloadDiff? Diff)> PrepareWorkloadAsync(WorkloadAction action, ManifestTarget? target, string yaml)
        => Task.FromResult<(State, WorkloadDiff?)>((State.Unsupported, null));

    Task<(State State, WorkloadDiff? Diff)> PreviewWorkloadAsync(WorkloadAction action, ManifestTarget? target, string yaml);
}

public sealed class WorkloadDiff(ManifestTarget target, string before, string after, DateTimeOffset expires,
    Func<Task<(State State, ManifestTarget? Target)>> confirm, Action discard)
{
    public ManifestTarget Target => target.Clone();
    public string Before => before;
    public string After => after;
    public DateTimeOffset Expires => expires;
    internal Task<(State State, ManifestTarget? Target)> ConfirmAsync() => confirm();
    internal void Discard() => discard();
}

public sealed partial class ClusterBrowser
{
    internal static ManifestTarget TargetFor(ResourceItem row) => new()
    {
        Group = row.Type.Group, Version = row.Type.Version, Resource = row.Type.Resource,
        Kind = row.Type.Kind, Namespace = row.Namespace, Name = row.Name, Uid = row.Uid, Revision = row.Revision
    };

    internal bool SupportsWorkload(ResourceType type, WorkloadAction action) =>
        io is IWorkloadIO && (Direct || type.Namespaced && type.Section == Section.Workloads && type.Group is "apps" or "batch" &&
        ResourceType.BuiltIns.Any(t => t.Gvr == type.Gvr && t.Kind == type.Kind) &&
        (type.Generation == null || (action == WorkloadAction.Create ? type.Verbs.Contains("create") :
            type.Verbs.Contains("get") && type.Verbs.Contains(action == WorkloadAction.Apply ? "patch" : "delete"))));

    internal bool Granted(WorkloadAction action, string ns) =>
        !RequiresApproval && (Direct ? action is WorkloadAction.Create or WorkloadAction.Apply or WorkloadAction.Delete :
        !Lease.ReadOnly && Grants.Workloads is { } p && p.Namespace == ns &&
        ValidNamespace(ns) && (action switch
        {
            WorkloadAction.Create => p.Create,
            WorkloadAction.Apply => p.Apply && Grants.ReadYaml,
            WorkloadAction.Delete => p.Delete && Grants.ReadYaml,
            _ => false
        }));

    sealed record PendingWorkload(WorkloadDiff Diff, OpenYaml? Baseline, WorkloadAction Action, ResourceItem? Row);

    public Task<(State State, WorkloadDiff? Diff)> PreviewWorkloadAsync(ResourceView view,
        WorkloadAction action, ResourceItem? row, ManifestDocument? document, string yaml) =>
        ReviewWorkloadAsync(view, action, row, document, yaml, prepare: false);

    public Task<(State State, WorkloadDiff? Diff)> PrepareWorkloadAsync(ResourceView view,
        WorkloadAction action, ResourceItem? row, string yaml) =>
        ReviewWorkloadAsync(view, action, row, null, yaml, prepare: true);

    async Task<(State State, WorkloadDiff? Diff)> ReviewWorkloadAsync(ResourceView view,
        WorkloadAction action, ResourceItem? row, ManifestDocument? document, string yaml, bool prepare)
    {
        if (prepare && action is not (WorkloadAction.Create or WorkloadAction.Delete)) return (State.Unsupported, null);
        var ns = row?.Namespace ?? view.Namespace;
        var selected = row == null ? null : TargetFor(row);
        OpenYaml? baseline;
        var ticket = new object();
        lock (Gate)
        {
            Check();
            if (!Granted(action, ns) || !SupportsWorkload(view.Type, action)) return (State.Denied, null);
            if (active != view || (row == null) != (action == WorkloadAction.Create) ||
                action == WorkloadAction.Delete && !CanOpenManifest(row!)) return (State.Expired, null);
            baseline = action == WorkloadAction.Apply ? view.PendingAction as OpenYaml : null;
            // A pinned document, unlike a list row, survives the freshness timer.
            if (action == WorkloadAction.Apply && (baseline == null || baseline.Document != document ||
                baseline.Row != row || !baseline.Document.Target.Equals(selected))) return (State.Expired, null);
            AcquireCommand();
            view.PendingAction = ticket;
        }
        try
        {
            var peer = (IWorkloadIO)io;
            var (state, diff) = await Task.Run(() => prepare
                ? peer.PrepareWorkloadAsync(action, selected?.Clone(), yaml)
                : peer.PreviewWorkloadAsync(action, selected?.Clone(), yaml)).ConfigureAwait(false);
            lock (Gate)
            {
                if (state == State.Unauthorized) unauthorized = true;
                if (state is State.Changed or State.Missing or State.Conflict) view.Invalidate();
                if (state == State.Ok && diff != null && view.IsCurrent && view.PendingAction == ticket &&
                    diff.Expires > clock.GetUtcNow() && diff.Target is { } target && (target.Namespace == ns || Direct && ns == ResourceView.All && ValidNamespace(target.Namespace)) &&
                    target.Kind == view.Type.Kind && (target.Group, target.Version, target.Resource) == view.Type.Gvr &&
                    (!prepare || diff.Before == "" && diff.After == "") &&
                    (selected == null ? target.Uid == "" && target.Revision == "" && !string.IsNullOrWhiteSpace(target.Name)
                        : selected.Equals(target)))
                {
                    view.PendingAction = new PendingWorkload(diff, baseline, action, row);
                    return (state, diff);
                }
                diff?.Discard();
                return (state == State.Ok ? State.Expired : state, null);
            }
        }
        finally
        {
            lock (Gate) if (view.PendingAction == ticket) view.PendingAction = baseline;
            wire.Release();
        }
    }

    internal static void DiscardPendingWorkload(object? action)
    {
        if (action is PendingWorkload pending) pending.Diff.Discard();
    }

    public void DiscardWorkload(ResourceView view, WorkloadDiff diff)
    {
        lock (Gate)
            if (view.PendingAction is PendingWorkload pending && pending.Diff == diff)
                view.PendingAction = pending.Baseline;
        diff.Discard();
    }

    public bool CanConfirmWorkload(ResourceView view, WorkloadDiff diff)
    {
        lock (Gate)
            return active == view && view.IsCurrent && view.PendingAction is PendingWorkload pending &&
                pending.Diff == diff && clock.GetUtcNow() < diff.Expires &&
                Granted(pending.Action, diff.Target.Namespace) && SupportsWorkload(view.Type, pending.Action) &&
                (pending.Row == null || TargetFor(pending.Row).Equals(diff.Target) &&
                    (pending.Action != WorkloadAction.Delete || CanOpenManifest(pending.Row)));
    }

    public async Task<(State State, ManifestTarget? Target)> ConfirmWorkloadAsync(ResourceView view, WorkloadDiff diff)
    {
        lock (Gate)
        {
            if (!CanConfirmWorkload(view, diff)) return (State.Expired, null);
            AcquireCommand();
            view.PendingAction = null; // Confirmation now owns the review.
            view.Invalidate();
        }
        try
        {
            var result = await Task.Run(diff.ConfirmAsync).ConfigureAwait(false);
            if (result.State == State.Unauthorized) lock (Gate) unauthorized = true;
            return result;
        }
        catch { return (State.Uncertain, null); }
        finally { wire.Release(); }
    }
}
