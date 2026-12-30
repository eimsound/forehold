using Forehold.Desktop.Cluster;
using KState = Forehold.Clusters.State;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    Node MutationButton(ResourceItem item)
    {
        var owner = Browser!;
        var pod = item.Type.Kind == "Pod";
        var label = pod ? LocalText("Evict", "驱逐") : LocalText("Rollout restart", "滚动重启");
        bool supported = pod || OffersVerb(item.Type, "get") && OffersVerb(item.Type, "update");
        return SubtleButton(label, () => MutateObject(owner, item, label, async () =>
            (await (pod ? owner.EvictPodAsync(item) : owner.RolloutAsync(item, Clusters.Rollout.Restart))).State))
            .Enabled(() => owner.Direct && supported && Fresh(item) && !Dispatching && !Saving && !Loading)
            .ToolTip(!owner.Direct ? SessionUnavailable : supported ? Words.RequireUidAndVersion : "Kubernetes · get / update · " + Words.Unsupported)
            .TestId(pod ? "evict" : "rollout");
    }

    async Task MutateObject(ClusterBrowser owner, ResourceItem item, string label, Func<Task<KState>> submit)
    {
        bool Current() => IsActiveWorkspace && Live(owner) && CurrentItem == item && Fresh(item);
        if (Dispatching || Saving || !Current()) return;
        Dispatching = true;
        try
        {
            if (Options.ConfirmChanges && await ShowPodReview(new ContentDialog
            {
                Title = label,
                Content = () => Column(Text($"{owner.Lease.Generation}\n{item.Namespace}/{item.Name} · UID {item.Uid}")
                    .Wrap().SelectionArea(), Text(item.Type.Kind == "Pod" ? LocalText("Eviction may interrupt service.", "驱逐可能导致服务中断。") :
                    LocalText("Restarts the workload’s Pods and may interrupt service.", "重启工作负载的 Pod，可能导致服务中断。")).Wrap()).Gap(10),
                PrimaryButtonText = Words.Confirm, CloseButtonText = Words.Cancel, IsPrimaryButtonEnabled = Current
            }, owner.Lease.Lifetime) != ContentDialogResult.Primary) return;
            if (!Current()) return;
            var state = await submit();
            if (Live(owner)) Notice = $"{label} · {item.Name} · " +
                (state is KState.Ok or KState.Submitted ? LocalText("Submitted. Refresh to verify.", "已提交，请刷新核实。") : Problem(state));
        }
        catch { if (Live(owner)) Notice = Words.SubmissionUnknown; }
        finally { Dispatching = false; AgeVersion++; UpdateTasks(); }
    }

    async Task AggregateLogs(ResourceItem item)
    {
        if (Browser is not { Direct: true } owner || !Fresh(item)) return;
        var container = new Signal<string>(item.ContainerCount == 0 ? "" : item.ContainerAt(0));
        if (await ShowPodReview(new ContentDialog
        {
            Title = Words.Logs + " · " + item.Name,
            Content = () => TextField(() => container.Value, v => container.Value = v).Header(Words.Container),
            PrimaryButtonText = Words.Logs, CloseButtonText = Words.Cancel,
            IsPrimaryButtonEnabled = () => container.Value.Length > 0 && Fresh(item)
        }, owner.Lease.Lifetime) != ContentDialogResult.Primary || !Fresh(item) || CurrentItem != item) return;
        try
        {
            var logs = await owner.AggregateLogsAsync(item.Namespace, container.Value, new(TailLines: 2000), ownerUid: item.Uid);
            if (!Live(owner) || CurrentItem != item) return;
            var ring = new LiveLogRing();
            foreach (var log in logs)
            {
                var body = log.Result.State == KState.Ok ? System.Text.Encoding.UTF8.GetString(log.Result.Log.Span) : Problem(log.Result.State);
                foreach (var line in body.EnumerateLines())
                    ring.Append($"[{log.Pod.Name}] " + (line.Length > 65536 ? line[..65536].ToString() + Words.LogsTruncated : line.ToString()));
            }
            var snapshot = new LogSnapshot(ring.Count, i => ring.GetText(ring.KeyAt(i)), ring.Evicted > 0);
            await ShowPodReview(new ContentDialog
            {
                Title = Words.Logs + " · " + item.Name,
                Content = () => new TailViewer(this, snapshot, "aggregate-lines", 100).Width(580).Height(360),
                PrimaryButtonText = Words.Close, CloseButtonText = Words.Cancel, IsPrimaryButtonEnabled = () => true
            }, owner.Lease.Lifetime);
        }
        catch { if (Live(owner)) Notice = Words.LogsUnavailable; }
    }
}
