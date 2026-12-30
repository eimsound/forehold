using Forehold.Desktop.Cluster;
using WorkloadAction = Forehold.Clusters.WorkloadAction;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    static string WorkloadLabel(WorkloadAction action) => action switch
    {
        WorkloadAction.Create => LocalText("Create", "创建"),
        WorkloadAction.Apply => LocalText("Apply", "应用"),
        _ => LocalText("Delete", "删除")
    };

    static string WorkloadRisk(WorkloadAction action, ResourceItem? item)
    {
        var risk = action switch
        {
            WorkloadAction.Create => LocalText("Creation can run code, access secrets and consume cluster resources. Check the image and service account.",
                "创建后可能执行代码、访问机密并消耗集群资源。请核对镜像及服务账户。"),
            WorkloadAction.Apply => LocalText("Server-side apply (forehold-workloads) can share field ownership, remove omitted owned fields, change security or stop Pods. No force.",
                "服务器端应用（forehold-workloads）可能共享字段所有权、移除省略的自有字段、更改安全设置或停止 Pod。不会强制覆盖。"),
            _ => LocalText("Deletion can stop Pods and lose data. Kubernetes chooses propagation and grace period. Dependents may be deleted or orphaned. Finalizers can delay removal.",
                "删除可能停止 Pod 并导致数据丢失。传播策略和宽限期采用 Kubernetes 默认值，从属资源可能被回收或成为孤儿，终结器可能延迟删除。")
        };
        if (item == null) return risk;
        return risk + " " + (item.Owner is { } owner && SafeText(owner)
            ? LocalText($"Controller {owner} may revert changes or recreate this object.", $"控制器 {owner} 可能撤销更改或重建此对象。")
            : LocalText("Check ownership. External controllers may reconcile changes.", "请核对归属，外部控制器可能重新调谐。"));
    }

    static bool OffersVerb(ResourceType type, string verb) => type.Generation == null || type.Verbs.Contains(verb);

    Node WorkloadEntry(ResourceView view, WorkloadAction action, ResourceItem? item = null)
    {
        var owner = Browser!;
        var ns = item?.Namespace ?? view.Namespace;
        var verb = action switch { WorkloadAction.Create => "create", WorkloadAction.Apply => "patch", _ => "delete" };
        var supported = OffersVerb(view.Type, verb) && (item == null || OffersVerb(view.Type, "get"));
        bool Granted() => owner.Granted(action, ns);
        bool Available() => supported && Granted() && IsActiveWorkspace && !Saving && !Dispatching && !Inspecting && !Loading && !Filtering &&
            View == view && Browser == owner && view.IsCurrent && (!view.Type.Namespaced || ValidScope(ns)) &&
            (item == null || Fresh(item) && SafeText(item.Name) && SafeText(item.Uid) && SafeText(item.Revision) &&
                !string.IsNullOrWhiteSpace(item.Revision));

        void Open()
        {
            if (Available()) OpenWorkload(owner, view, action, item);
        }
        var label = WorkloadLabel(action);
        var hint = !supported ? $"Kubernetes · {(!OffersVerb(view.Type, verb) ? verb : "get")} · {Words.Unsupported}" :
            view.Type.Namespaced && !ValidScope(ns) ? Local("Select one namespace", "请选择一个命名空间") :
            !Granted() ? SessionUnavailable :
            item != null ? Words.RequireUidAndVersion :
            $"{label} {view.Type.Kind}";
        return Show(() => owner.SupportsWorkload(view.Type, action), () =>
            (action == WorkloadAction.Create ? AccentButton(label, Open) : SubtleButton(label, Open))
                .Enabled(Available).ToolTip(hint).TestId($"workload-{action}"));
    }

    void OpenWorkload(ClusterBrowser owner, ResourceView view, WorkloadAction action, ResourceItem? item)
    {
        if (!IsActiveWorkspace || Saving || Dispatching || !Live(owner) || View != view || !view.IsCurrent ||
            !owner.Granted(action, item?.Namespace ?? view.Namespace) ||
            item != null && (!Fresh(item) || !owner.CanOpenManifest(item)) || WindowHost is not { } host) return;
        if (action == WorkloadAction.Delete && item != null && !Options.ConfirmChanges)
        {
            _ = MutateObject(owner, item, WorkloadLabel(action), async () =>
            {
                var (state, diff) = await owner.PrepareWorkloadAsync(view, action, item, "");
                if (diff == null) return state;
                if (CurrentItem != item || !Fresh(item) || !owner.CanConfirmWorkload(view, diff))
                {
                    owner.DiscardWorkload(view, diff);
                    return Clusters.State.Expired;
                }
                var reply = await owner.ConfirmWorkloadAsync(view, diff);
                if (reply.State == Clusters.State.Submitted && Browser == owner) ResetOverview();
                return reply.State;
            });
            return;
        }
        Saving = true;
        Plan = null;
        Targets = [];
        void ShowDialog() => host.ShowOverlay(new WorkloadDialog(this, owner, view, action, item), modal: true);
        try
        {
            // The selection guard must outlive the originating row, including during delete preparation.
            host.RootScope.Run(ShowDialog);
        }
        catch { Saving = false; throw; }
    }
}
