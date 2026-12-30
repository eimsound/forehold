using System.Collections.Immutable;
using Forehold.Desktop.Cluster;
using Fuju.Accessibility;
using KState = Forehold.Clusters.State;
using Reference = Forehold.Clusters.Reference;

namespace Forehold.Desktop;

internal enum SummaryTab { Facts, Owners, Children, Network, Events }

internal sealed partial class Shell
{
    [State] internal partial SummaryTab SummarySection { get; set; }
    [State] internal partial Relation? ReadingRelation { get; set; }
    [State] internal partial int RelatedVersion { get; set; }
    internal readonly Dictionary<Relation, Observation<RelatedRow[]>> Related = [];
    RelatedReads? relatedReads;
    Relation? failedRead;
    [State] private partial ImmutableHashSet<string> FoldedSets { get; set; } = [];

    static string Local(string en, string zh) => Chinese ? zh : en;

    void ResetSummary()
    {
        relatedReads?.Retire();
        relatedReads = null;
        Related.Clear();
        FoldedSets = [];
        ReadingRelation = failedRead = null;
        SummarySection = SummaryTab.Facts;
    }

    bool Fresh(ResourceItem item)
    {
        _ = AgeVersion;
        return CurrentItem == item && item.Uid != "" && item.Name != "" && !Inspecting &&
            View is { IsCurrent: true } view && view.Type.Gvr == item.Type.Gvr &&
            (item.Type.Namespaced ? ValidScope(item.Namespace) && (view.Namespace == ResourceView.All || view.Namespace == item.Namespace)
                : item.Namespace == "" && view.Namespace == "") &&
            (DetailResult is { } detail ? detail.Value == item && !detail.IsStale :
                Snapshot is { IsStale: false } page && page.Value?.Contains(item) == true);
    }

    async Task ReadRelated(ResourceItem item, Relation relation)
    {
        if (Browser is not { } owner || !Live(owner) || View is not { } view ||
            ReadingRelation != null || !Fresh(item)) return;
        var reads = relatedReads ??= new(owner, view, item, Snapshot, DetailResult);
        ReadingRelation = relation;
        failedRead = null;
        try
        {
            var result = await reads.ReadAsync(relation, refresh: true);
            if (!Live(owner) || relatedReads != reads || !view.IsCurrent || !result.IsCurrent || !Fresh(item)) return;
            if (relation == Relation.ReplicaSets)
            {
                FoldedSets = [];
                Related.Remove(Relation.Pods);
            }
            if (item.Type.Projection == Projection.Replicas && relation is Relation.ReplicaSets or Relation.Pods)
                Related.Remove(Relation.Slices);
            Related[relation] = result;
            _ = Expire(result);
        }
        catch { if (Live(owner) && relatedReads == reads) failedRead = relation; }
        finally
        {
            if (relatedReads == reads)
            {
                ReadingRelation = null;
                RelatedVersion++;
                UpdateTasks();
            }
        }
    }

    Node RelatedPanel(ResourceItem item)
    {
        _ = RelatedVersion;
        var tab = SummarySection;
        var deployment = item.Type.Gvr == ResourceType.Deployments.Gvr;
        var service = item.Type.Projection == Projection.Service;
        var workload = item.Type.Projection == Projection.Replicas;
        Relation[] choices = tab switch
        {
            SummaryTab.Children when deployment => [Relation.ReplicaSets, Relation.Pods],
            SummaryTab.Children when RelatedReads.Supports(item, Relation.Jobs) => [Relation.Jobs],
            SummaryTab.Children => [Relation.Pods],
            SummaryTab.Network when service => [Relation.Slices, Relation.Pods],
            SummaryTab.Network when workload => [Relation.Slices],
            SummaryTab.Network when item.Type.Projection == Projection.Pod => [Relation.Services, Relation.Slices],
            SummaryTab.Events => [Relation.Events],
            _ => []
        };
        var available = choices.Where(r => RelatedReads.Supports(item, r)).ToArray();
        bool Loaded(Relation r)
        {
            _ = AgeVersion;
            return Related.GetValueOrDefault(r) is { IsStale: false, Value.Length: > 0 };
        }
        bool Ready(Relation r) => r switch
        {
            Relation.Pods when deployment => Loaded(Relation.ReplicaSets),
            Relation.Slices when workload => Loaded(Relation.Pods),
            _ => true
        };
        string Note() => tab switch
        {
            SummaryTab.Events => Local("Limited Event history for this UID.", "仅显示该 UID 的有限事件历史。"),
            SummaryTab.Children when RelatedReads.Supports(item, Relation.Jobs) => Local("Jobs by controller UID.", "按控制器 UID 关联 Job。"),
            SummaryTab.Children => Local("Controller UID matches. Check affected Pods first.", "按控制器 UID 关联，优先排查异常 Pod。"),
            SummaryTab.Network when service => item.Data.Selector.Count > 0
                ? Local("Slices by Service label. Pod selector matches do not imply readiness.", "按 Service 标签关联 EndpointSlice。匹配选择器的 Pod 不一定就绪。")
                : Local("No projected selector. Inspect slice target references.", "未返回选择器，请核对切片的目标引用。"),
            SummaryTab.Network when workload && Loaded(Relation.Pods) =>
                Local("Slices linked by Pod UID.", "按 Pod UID 关联 EndpointSlice。"),
            SummaryTab.Network when workload => Local("Load Pods in Children first. Slices must reference their UIDs.",
                "请先在下属中读取 Pod。切片需引用其 UID。"),
            SummaryTab.Network when item.Type.Projection == Projection.Pod =>
                Local("Services by selector. Slices by Pod target UID.", "按选择器匹配 Service，按目标 Pod UID 匹配 EndpointSlice。"),
            _ => Local("Projected references. Name-only links open a filtered list.", "已返回的引用。仅有名称时打开筛选后的列表。")
        };
        var actions = Row().Gap(5).AlignItems(Align.Center);
        if (tab == SummaryTab.Network && workload)
            actions.Add(Show(() => !Ready(Relation.Slices), () =>
                SubtleButton(Local("View children", "查看下属"), () => SummarySection = SummaryTab.Children)
                    .TestId("related-view-children")));
        var status = Column().Gap(3);
        foreach (var relation in available)
        {
            var name = RelatedReads.TypeFor(relation).Kind;
            var result = Related.GetValueOrDefault(relation);
            actions.Add(Button(() => ReadingRelation == relation ? Words.Reading :
                    $"{(result == null ? Local("Load", "读取") : Local("Refresh", "刷新"))} {name}",
                    () => ReadRelated(item, relation))
                .Enabled(() => Fresh(item) && Ready(relation) && ReadingRelation == null)
                .TestId($"load-{relation}"));
            if (failedRead == relation) status.Add(Text(Words.StaleReadFailure).Color(ThemeColors.Critical).Wrap());
            if (result != null)
            {
                if (result.State != KState.Ok) status.Add(Text(Problem(result.State)).Color(ThemeColors.Critical).Wrap());
                status.Add(Text(() => $"{name} · {Freshness(result)}" +
                    (!result.IsStale ? $" · {Words.ItemCount(result.Value!.Length)}" : ""))
                    .Color(Muted).FontSize(11).Wrap());
            }
        }
        var refs = References(item, tab).ToArray();
        var tree = deployment && tab == SummaryTab.Children;
        // Index before filtering so duplicate references are allowed and surviving
        // branches keep their focus, scroll anchor and chevron when Pods fold.
        var links = refs.Concat(RelatedLinks(available, tree)).Select((link, i) => (link, i)).ToArray();
        return Column(Text(Note).FontSize(12).Color(Muted).Wrap(),
            Show(() => !Fresh(item), () => Text(Words.Reselect).Color(ThemeColors.Caution).Wrap()),
            actions, Show(() => ReadingRelation is { } r && available.Contains(r),
                () => ProgressBar().AccessibleName(Words.Reading)), status, HRule(),
            Show(() => refs.Length == 0 && available.Length == 0, () => Caption(Local("No projected references", "未返回引用"))),
            List(() => links.Where(x => !x.link.Nested || !FoldedSets.Contains(x.link.Row!.OwnerUid)),
                x => x.i, x => LinkRow(item, x.link)).ItemExtent(52).Grow().TestId("related-list"))
            .Padding(10).Gap(6).Grow();
    }

    internal enum ReferenceScope { ByKind, SameNamespace, ClaimNamespace }

    internal sealed record Link(ObjectIdentity Id, Relation? Source, RelatedRow? Row, string Label,
        bool Branch = false, bool Nested = false, ReferenceScope Scope = ReferenceScope.ByKind);

    IEnumerable<Link> RelatedLinks(Relation[] available, bool tree)
    {
        RelatedRow[] Rows(Relation r) => Related.GetValueOrDefault(r)?.Value ?? [];
        if (tree)
        {
            var pods = Rows(Relation.Pods).ToLookup(row => row.OwnerUid);
            foreach (var set in Rows(Relation.ReplicaSets))
            {
                yield return new(set.Id, Relation.ReplicaSets, set, "", Branch: pods.Contains(set.Id.Uid));
                foreach (var pod in pods[set.Id.Uid]) yield return new(pod.Id, Relation.Pods, pod, "", Nested: true);
            }
            yield break;
        }
        foreach (var relation in available)
            foreach (var row in Rows(relation)) yield return new(row.Id, relation, row, "");
    }

    static IEnumerable<Link> References(ResourceItem item, SummaryTab tab)
    {
        var row = item.Data;
        var projection = item.Type.Projection;
        if (tab == SummaryTab.Owners)
        {
            foreach (var owner in row.Owners)
                if (owner.Name != "") yield return Ref(owner, owner.Controller ? Words.Controller : Words.Owner);
            if (projection == Projection.Event && row.Involved is { Name.Length: > 0 } involved)
                yield return Ref(involved, Words.RelatedObject);
            if (projection == Projection.Autoscaler && row.Autoscaler?.Target is { Name.Length: > 0 } target)
                yield return Ref(target, Words.Target) with { Scope = ReferenceScope.SameNamespace };
            if (projection == Projection.CronJob)
                foreach (var job in row.Targets)
                    if (job.Name != "" && job.Kind is "" or "Job")
                        yield return new(new("Job", job.Namespace, job.Name, job.Uid), null, null, Local("Active Job", "活跃 Job"));
            if (item.Node != "" && projection is Projection.Pod or Projection.Replicas or Projection.StatefulSet
                or Projection.DaemonSet or Projection.Job or Projection.CronJob)
                yield return Named("Node", "", item.Node, Words.Node);
            if (row.Storage is { } storage && projection is Projection.Claim or Projection.Volume)
            {
                if (storage.StorageClass != "")
                    yield return Named("StorageClass", "", storage.StorageClass, "StorageClass");
                if (projection == Projection.Claim && storage.Volume != "")
                    yield return Named("PersistentVolume", "", storage.Volume, "PersistentVolume");
                if (projection == Projection.Volume && storage.Claim is { Name.Length: > 0, Kind: "" or "PersistentVolumeClaim" } claim)
                    yield return new(new("PersistentVolumeClaim", claim.Namespace, claim.Name, claim.Uid),
                        null, null, "PersistentVolumeClaim", Scope: ReferenceScope.ClaimNamespace);
            }
        }
        if (tab is not (SummaryTab.Network or SummaryTab.Owners)) yield break;
        if (projection == Projection.StatefulSet && item.Service != "")
            yield return Named("Service", item.Namespace, item.Service, "Service");
        if (projection == Projection.Ingress && row.Network is { } network)
            foreach (var route in network.Routes)
                if (route.Service != "")
                    yield return Named("Service", item.Namespace, route.Service,
                        Parts(Local("Route", "路由"), route.Host, route.PathType, route.Port));
        if (projection == Projection.EndpointSlice)
        {
            if (item.Service != "")
            {
                var owner = row.Owners.FirstOrDefault(o => o.Kind == "Service" && o.Name == item.Service);
                if (owner == null)
                    yield return Named("Service", item.Namespace, item.Service, "kubernetes.io/service-name");
                else if (tab == SummaryTab.Network)
                    yield return Ref(owner, "kubernetes.io/service-name");
            }
            foreach (var target in row.Targets)
                if (target.Name != "") yield return Ref(target, Words.Target);
        }
        static Link Ref(Reference r, string label) => new(ObjectIdentity.From(r), null, null, label);
        static Link Named(string kind, string ns, string name, string label) => new(new(kind, ns, name, ""), null, null, label);
    }

    ResourceType? ResolveKind(string kind)
    {
        var types = ResourceType.BuiltIns.Concat(apiTypes.Values.Where(v => !v.IsStale).SelectMany(v => v.Value!))
            .Where(t => t.Kind == kind && t.Projection != Projection.Metrics).DistinctBy(t => t.Gvr).Take(2).ToArray();
        return types.Length == 1 ? types[0] : null;
    }

    Node LinkRow(ResourceItem item, Link link)
    {
        var id = link.Id;
        var type = link.Source is { } r ? RelatedReads.TypeFor(r) : ResolveKind(id.Kind);
        // A PV is cluster scoped. Only its explicit claimRef can supply the PVC namespace.
        var ns = link.Scope == ReferenceScope.ClaimNamespace ? id.Namespace : type?.Namespaced == true ? item.Namespace : "";
        var title = Parts(id.Kind, id.Name);
        var text = link.Row is { } row ? Evidence(row) : Parts(link.Label, id.Namespace, id.Uid);
        bool Enabled() => Fresh(item) && type != null && id.Name.Length > 0 &&
            (type.Namespaced ? ValidScope(ns) && (id.Namespace == "" || id.Namespace == ns)
                : link.Scope == ReferenceScope.ByKind && id.Namespace == "")
            && (link.Source == null || Related.GetValueOrDefault(link.Source.Value) is { IsStale: false });
        var jump = SubtleButton(Slot(() => Column(Text(title).MaxLines(1).Color(() => Enabled() ? Blue : Muted),
                Text(text).MaxLines(1).FontSize(12).Color(link.Row?.Issue == true ? ThemeColors.Caution : Muted))
            .Gap(4).AlignSelf(Align.Stretch, Align.Center), Parts(title, text)), () =>
            {
                if (!Enabled() || link.Source == null && ResolveKind(id.Kind) != type) return;
                Visit(new(type, type!.Namespaced ? ns : ScopeName, id.Uid == "" ? id.Name : "",
                    Target: id.Uid == "" ? null : new(ns, id.Name, id.Uid)));
            }).Padding(5).Height(52).Enabled(Enabled)
            .ToolTip(Parts(title, text, link.Row == null || text == id.Uid ? null : id.Uid))
            .TestId($"jump-{id.Kind}-{id.Name}");
        if (link.Nested) return Row(jump.Grow()).Padding(start: 29)
            .Enter(static s => s.Opacity(0), FluentMotion.ControlFast)
            .Exit(static s => s.Opacity(0), FluentMotion.ControlFaster);
        if (!link.Branch) return jump;
        bool Expanded() => !FoldedSets.Contains(id.Uid);
        var toggle = Local("Toggle Pods", "展开或折叠 Pod");
        return Row(SubtleButton(Slot(() => ExpanderChevron(Expanded), $"{toggle} · {id.Name}"),
                () => FoldedSets = Expanded() ? FoldedSets.Add(id.Uid) : FoldedSets.Remove(id.Uid))
            .Width(29).Height(29).Padding(0).Semantics(s => s.Expanded(Expanded()))
            .ToolTip(toggle).TestId($"toggle-{id.Name}"),
            jump.Grow()).AlignItems(Align.Center);
    }

    static string Evidence(RelatedRow row)
    {
        var parts = new List<string>();
        if (row.Via != "") parts.Add(row.Via);
        if (row.Phase != "") parts.Add(row.Phase switch
        {
            "Warning" => Local("Warning", "警告"), "Normal" => Local("Normal", "正常"), _ => PodPhase(row.Phase)
        });
        if (row.Reason != "") parts.Add(row.Reason);
        var desired = row.Id.Kind == "Pod" && row.Desired == 0 ? null : row.Desired;
        if (row.Ready != null || desired != null)
            parts.Add($"{Words.Ready} {row.Ready?.ToString() ?? "—"}" + (desired != null ? $"/{desired}" : ""));
        if (row.Count != null) parts.Add($"{(row.Id.Kind == "Pod" ? Words.Restarts : Words.Count)} {row.Count}");
        return parts.Count > 0 ? string.Join(" · ", parts) : row.Id.Uid;
    }

    static string? Guidance(ResourceItem item)
    {
        if (item.ObservedGeneration < item.Generation)
            return Local("The controller has not observed the latest generation. Check conditions and Events.",
                "控制器尚未观察到最新版本，请核对条件和事件。");
        if (item.Ready < item.Desired || item.Available < item.Desired || item.Updated < item.Desired)
            return Local("Replica counts lag desired state. Check conditions, Children and Events.", "副本数未达预期，请检查条件、下属和事件。");
        if (item.ReadyEndpoints == 0 && item.EndpointCount != 0)
            return Local("No endpoints marked ready here. Inspect targets and Pod readiness.", "本切片没有标记为就绪的端点，请核对目标和 Pod 就绪状态。");
        if (item.Type.Projection != Projection.Pod || item.Phase == "Succeeded") return null;
        if (item.Data.Containers.Any(c => c.Reason is "ImagePullBackOff" or "ErrImagePull"))
            return Local("Check the image reference, registry access and pull Events.", "请核对镜像地址、仓库访问权限和拉取事件。");
        if (item.Restarts > 0 || item.Data.Containers.Any(c => c.Reason == "CrashLoopBackOff"))
            return Local("Check last exit, restart counts and previous logs where available.", "请检查上次退出、重启次数和可用的上次日志。");
        if (item.Phase is "Pending" or "Failed" || item.ReadyContainers < item.RegularContainers)
            return Local("Review container reasons, scheduling conditions and Events.", "请检查容器原因、调度条件和事件。");
        return null;
    }
}
