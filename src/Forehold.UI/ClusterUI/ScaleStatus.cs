using Forehold.Desktop.Cluster;
using KState = Forehold.Clusters.State;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    [State] internal partial ClusterBrowser.ScaleReceipt? LastScale { get; set; }

    Node? ScaleStatus(ResourceItem item)
    {
        if (LastScale is not { } receipt || Browser is not { } owner || !receipt.Matches(owner, item) ||
            receipt.Outcome.State is not (KState.Submitted or KState.Uncertain or KState.Conflict)) return null;
        var plan = receipt.Plan;
        var result = receipt.Outcome;
        var expected = result.Replicas ?? plan.Server;
        var status = result.State == KState.Submitted ? Words.StateSubmitted :
            result.State == KState.Uncertain ? Words.SubmissionUnknown : Problem(result.State);
        var panel = Column(Title(OverviewText("Last scale request", "上次扩缩容请求")),
            Text(status).Wrap(),
            Text(Words.ScalePreview(plan.Before, plan.Requested, plan.Server)).Wrap(),
            Show(() => result.State == KState.Submitted && result.Replicas != null, () => Caption($"{Words.StateSubmitted} · {result.Replicas} · {Words.PlanRevision(result.Revision)}")),
            Caption($"UID {item.Uid}").ToolTip(Identity(plan.Target)),
            Button(OverviewText("Recheck by UID", "按 UID 核实"), () =>
            {
                if (LastScale != receipt || CurrentItem != item || Panel != ObjectTab.Scale ||
                    !OverviewScopeAllowed(item.Namespace) || Plan != null || Dispatching) return;
                _ = InspectObject(v => receipt.RecheckAsync(v, item), _ => { });
            }).Enabled(() => !Inspecting && !Dispatching && Plan == null).TestId("scale-recheck")).Gap(6);
        _ = Inspecting;
        _ = AgeVersion;
        if (receipt.Latest(View) is { } check)
        {
            panel.Add(Caption(Freshness(check)));
            if (check is { IsStale: false, Value: { } progress })
            {
                string Count(long? n) => n?.ToString() ?? "—";
                string Answer(bool? b) => b == null ? Words.Unknown : b.Value ? Words.Yes : Words.No;
                panel.Add(Text($"{Words.Desired} {Count(progress.Desired)} · " +
                    OverviewText("Matches target", "符合目标") + $" {Answer(progress.Desired == null ? null : progress.Desired == expected)}").Wrap());
                panel.Add(Text($"{Words.Generation} {Count(progress.Generation)} · {Words.Observed} {Count(progress.Observed)}").Wrap());
                panel.Add(Text(OverviewText("Controller observed current generation", "控制器已观察到当前代次") +
                    $" · {Answer(progress.ControllerObserved)}").Wrap());
                panel.Add(Text($"{Words.Ready} {Count(progress.Ready)}/{Count(progress.Desired)} · {Words.Updated} {Count(progress.Updated)} · " +
                    $"{Words.Available} {Count(progress.Available)}").Wrap());
                panel.Add(Text(OverviewText("Replica counts match desired", "副本数符合当前期望") +
                    $" · {Answer(progress.ReplicasReady)}").Wrap());
                panel.Add(Caption(Words.PlanRevision(progress.Revision)));
            }
        }
        else panel.Add(Caption(OverviewText("Current state unverified", "尚未核实当前状态")));
        panel.Add(HRule());
        return panel;
    }
}
