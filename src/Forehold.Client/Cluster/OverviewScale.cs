using System.Collections.Immutable;
using Forehold.Clusters;
using Scope = Forehold.Clusters.Scope;

namespace Forehold.Desktop.Cluster;

internal sealed record ScaleProgress(long? Desired, long? Generation, long? Observed, long? Ready,
    long? Updated, long? Available, string Revision)
{
    internal bool? ControllerObserved => Generation == null || Observed == null ? null : Observed >= Generation;
    internal bool? ReplicasReady => Desired == null || Ready == null || Available == null || Updated == null
        ? null : Ready == Desired && Available == Desired && Updated == Desired;
}

public sealed partial class ClusterBrowser
{
    // Confirmation consumes the action and invalidates the source list. Only the
    // confirmed plan can create a read-only follow-up for its original UID.
    internal sealed class ScaleReceipt
    {
        readonly ClusterBrowser owner;
        sealed class Check(ScaleReceipt receipt)
        {
            internal readonly ScaleReceipt Receipt = receipt;
            internal readonly ReadSlot<ScaleProgress> Slot = new();
        }
        internal ScaleReview Plan { get; }
        internal ScaleOutcome Outcome { get; }

        ScaleReceipt(ClusterBrowser owner, ScaleReview plan, ScaleOutcome outcome) =>
            (this.owner, Plan, Outcome) = (owner, plan, outcome);

        internal static async Task<ScaleReceipt> SubmitAsync(ClusterBrowser owner, ScaleReview plan, bool zero)
        {
            Task<ScaleOutcome> confirmation;
            bool consumed;
            lock (owner.Gate)
            {
                var view = owner.active;
                var pending = view?.PendingAction;
                confirmation = owner.ConfirmScaleAsync(plan, zero);
                // Only dispatch consumes the review synchronously under Gate. A
                // transport exception after this point leaves the outcome unknown.
                consumed = pending != null && view!.PendingAction == null;
            }
            try { return new(owner, plan, await confirmation.ConfigureAwait(false)); }
            catch when (consumed) { return new(owner, plan, new(State.Uncertain, "", null)); }
        }

        internal bool Matches(ClusterBrowser browser, ResourceItem item) =>
            owner == browser && item.Type.Gvr == ResourceType.Deployments.Gvr &&
            Plan.Target is { Kind: "Deployment", Uid.Length: > 0 } id && id.Uid == item.Uid &&
            id.Name == item.Name && id.Namespace == item.Namespace && ValidNamespace(id.Namespace);

        internal Observation<ScaleProgress>? Latest(ResourceView? view)
        {
            lock (owner.Gate)
                return view?.PendingAction is Check c && c.Receipt == this ? c.Slot.Latest : null;
        }

        internal Task<Observation<ScaleProgress>> RecheckAsync(ResourceView view, ResourceItem item)
        {
            lock (owner.Gate)
            {
                var target = Plan.Target;
                if (Outcome.State is not (State.Submitted or State.Uncertain or State.Conflict) ||
                    !owner.Current(view) || !Matches(owner, item) || view.Type.Gvr != item.Type.Gvr ||
                    view.Namespace != ResourceView.All && view.Namespace != target.Namespace ||
                    view.PendingAction is not (null or Check or Pending<ScaleReview> { Slot.Pending: null }
                        or Pending<ImmutableList<ForwardTarget>> { Slot.Pending: null }))
                    throw new InvalidOperationException();
                // Editing parameters or leaving a tab discards the UI review. Replacing
                // its idle slot also prevents a retained plan or target from dispatching.
                var check = view.PendingAction as Check ?? new(this);
                if (check.Receipt != this) throw new InvalidOperationException();
                view.PendingAction = check;
                var query = new Request
                {
                    Operation = Operation.Detail, Group = "apps", Version = "v1", Resource = "deployments",
                    Scope = Scope.Namespace, Namespace = target.Namespace, Name = target.Name, Uid = target.Uid
                };
                return owner.Read(check.Slot, true, default, async () =>
                {
                    var reply = await owner.io.ReadAsync(query).ConfigureAwait(false);
                    if (reply.State != State.Ok) return (reply.State, null);
                    if (reply.Rows.Count != 1) return (State.Invalid, null);
                    var row = new ResourceItem(ResourceType.Deployments, reply.Rows[0], new object());
                    if (!Matches(owner, row)) return (State.Changed, null);
                    return (State.Ok, new ScaleProgress(row.Desired, row.Generation, row.ObservedGeneration,
                        row.Ready, row.Updated, row.Available, row.Revision));
                }, view, () => view.PendingAction == check, completed: view.ActionReviewed);
            }
        }
    }
}
