using Forehold.Application;
using Forehold.Desktop.Cluster;
using Forehold.Diagnostics;
using KContainer = Forehold.Clusters.Container;
using KState = Forehold.Clusters.State;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    static bool StreamContainer(KContainer c) =>
        !c.Init && c.HasRestarts && c.Restarts is >= 0 and <= int.MaxValue && c.Reason.Length == 0 &&
        ValidScope(c.Name) && c.RuntimeId.Length is > 0 and <= 512 && SafeText(c.RuntimeId) &&
        !c.RuntimeId.Any(char.IsWhiteSpace) && c.RuntimeId.IndexOf("://", StringComparison.Ordinal) > 0 &&
        !c.RuntimeId.EndsWith("://", StringComparison.Ordinal);

    // Pure eligibility check shared by the buttons, keyboard shortcuts and final confirmation.
    bool StreamAllowed(ClusterBrowser owner, ResourceItem pod, bool terminal)
    {
        if (!IsActiveWorkspace || Browser != owner || !SameConnection(Target, owner.Lease.Profile) || owner.RequiresApproval ||
            Review is not { } approved || approved.Lease != owner.Lease ||
            approved.Fingerprint != owner.Lease.Fingerprint ||
            approved.Context.Context != owner.Lease.Identity || !approved.Context.Supported ||
            !ValidScope(pod.Namespace) || View == null || ScopeName != View.Namespace || View.Namespace != ResourceView.All && View.Namespace != pod.Namespace)
            return false;

        return !Loading && !Filtering && !Dispatching && !Saving && !Picking && !Discovering && Error.Length == 0 &&
            pod.Type is { Projection: Projection.Pod, Kind: "Pod", Namespaced: true } && pod.Phase == "Running" &&
            Fresh(pod) && View.FreshManifestRow(pod) && pod.Uid.Length <= 256 && !pod.Uid.Any(char.IsWhiteSpace) &&
            SafeText(pod.Uid) && pod.Revision.Length <= 256 && !string.IsNullOrWhiteSpace(pod.Revision) &&
            SafeText(pod.Revision) && pod.Name.Length <= 253 && pod.Name.Split('.').All(ValidScope);
    }

    static bool ExactContainer(ResourceItem pod, PodPin pin)
    {
        if (pin.Previous || pin.Init || pin.Namespace != pod.Namespace || pin.Name != pod.Name || pin.Uid != pod.Uid)
            return false;
        bool found = false;
        foreach (var c in pod.Data.Containers)
        {
            if (c.Name != pin.Container) continue;
            if (found || !StreamContainer(c) || !pin.SameAttempt(c)) return false;
            found = true;
        }
        return found;
    }

    // Retain a selection only during review and startup. A connected tab owns just the
    // stream and its immutable pin, independently of subsequent resource navigation.
    sealed class PodStreamTarget(Shell ui, ClusterBrowser owner, ResourceItem row, PodPin pin, bool terminal)
    {
        internal const int Columns = 80, Rows = 24;
        readonly int selection = ui.selectionId;
        readonly string revision = row.Revision;
        readonly ClusterReview approved = ui.Review!;
        internal readonly DateTimeOffset Expires = ui.DetailResult is { } d
            ? d.AttemptedAt + d.MaxAge : ui.Snapshot!.AttemptedAt + ui.Snapshot.MaxAge;
        internal readonly Instance Attempt = new(owner.Lease.ProfileId.ToString(), owner.Lease.Generation,
            pin.Uid, pin.Runtime);

        internal bool Current() => ui.IsActiveWorkspace && ui.Screen == Surface.Workspace && ui.selectionId == selection &&
            ui.Review == approved && row.Revision == revision && ui.StreamAllowed(owner, row, terminal) &&
            ExactContainer(row, pin) && DateTimeOffset.UtcNow < Expires;

        internal TerminalIdentity Identify()
        {
            var context = approved.Context;
            if (!new[] { context.Server, context.User, context.Cluster, context.Context, approved.Fingerprint }
                .All(s => !string.IsNullOrWhiteSpace(s) && SafeText(s))) throw new InvalidDataException();
            var peer = $"{Words.Context} · {context.Context} · {context.Cluster} · {context.Server} · {Words.User} · {context.User}";
#if FOREHOLD_WEB
            peer = $"{LiveServer} · {peer}";
#endif
            var execution = $"{pin.Label} · UID {pin.Uid} · {pin.Runtime}";
            if (terminal) execution += " · " + DockText("Initial size", "初始尺寸") + $" · {Columns} × {Rows}";
            return new(peer, approved.Fingerprint, execution);
        }

        void Failed(KState state)
        {
            if (!ui.Live(owner)) return;
            if (state is KState.Changed or KState.Missing)
            {
                ui.ExpirePodOverview(pin.Namespace);
                // Prepare/Start may already have invalidated the current view.
                if (owner.InvalidatePodAttempt(pin.Namespace, pin.Matches, ui.View) ||
                    ui.CurrentItem == row && !ui.Fresh(row))
                {
                    ui.AgeVersion++;
                    ui.Error = Words.ListExpired;
                }
                foreach (var tab in ui.LogTabs)
                    if (tab.Lease == owner.Lease && tab.Pod is { Previous: false } old &&
                        old.Namespace == pin.Namespace && old.Uid == pin.Uid && old.Container == pin.Container &&
                        old.Restarts == pin.Restarts && old.Runtime == pin.Runtime)
                    {
                        if (tab.Busy.Value) tab.Stop();
                        tab.Live.Value?.Stop();
                        tab.Ended.Value = true;
                        tab.Error.Value = Words.InstanceChanged;
                    }
            }
            else if (state == KState.Expired) ui.Notice = Words.Reselect;
            else ui.Notice = Problem(state);
        }

        internal async Task<PodReview> Prepare(PodShell? shell, CancellationToken token, string[]? argv = null, bool tty = true)
        {
            if (!Current() || terminal != (shell.HasValue || argv != null)) throw new InvalidOperationException();
            var (state, review) = await Task.Run(() => argv != null
                ? tty ? owner.PrepareTerminalAsync(row, pin.Container, argv, Columns, Rows, token)
                      : owner.PrepareExecAsync(row, pin.Container, argv, token)
                : shell is { } command
                ? owner.PrepareTerminalAsync(row, pin.Container, command, Columns, Rows, token)
                : owner.PrepareFollowAsync(row, pin.Container, token), token);
            if (state != KState.Ok || review == null)
            {
                Failed(state);
                throw new InvalidOperationException();
            }
            token.ThrowIfCancellationRequested();
            var pod = review.Target;
            if (!Current()) throw new InvalidOperationException();
            if (review.Shell != shell || argv != null && review.Command?.SequenceEqual(argv) != true ||
                review.Columns != (terminal && tty ? Columns : 0) ||
                review.Rows != (terminal && tty ? Rows : 0) || pod.Init || pod.Container != pin.Container ||
                pod.Name != pin.Name || pod.Namespace != pin.Namespace || pod.RuntimeId != pin.Runtime ||
                pod.Overview.State != "Running" || pod.Overview.Restarts != pin.Restarts ||
                pod.Overview.Evidence.Source != Attempt)
            {
                Failed(KState.Changed);
                throw new InvalidOperationException();
            }
            return review;
        }

        internal async Task<PodConnection> Start(PodReview review, CancellationToken token)
        {
            if (!Current()) throw new InvalidOperationException();
            var (state, stream) = await Task.Run(() => review.StartAsync(true, token), token);
            if (state == KState.Ok && stream != null && stream.Terminal == review.Terminal &&
                !token.IsCancellationRequested && Current()) return stream;
            if (stream != null) await stream.DisposeAsync();
            if (state != KState.Ok) Failed(state);
            throw new InvalidOperationException();
        }
    }
}
