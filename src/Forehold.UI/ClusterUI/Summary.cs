using Forehold.Desktop.Cluster;
using System.Text.Json;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    static string ConditionStatus(string status) => status switch
    {
        "True" => Words.Yes, "False" => Words.No, "Unknown" => Words.Unknown, _ => status
    };

    Node SummaryPanel(ResourceItem item)
    {
        List<(SummaryTab, string)> tabs = [(SummaryTab.Facts, Local("Facts", "详情")),
            (SummaryTab.Owners, Local("Links", "引用"))];
        if (RelatedReads.Supports(item, Relation.Jobs) ||
            RelatedReads.Supports(item, Relation.Pods) && item.Type.Projection != Projection.Service)
            tabs.Add((SummaryTab.Children, Local("Children", "下属")));
        if (item.Type.Projection is Projection.Service or Projection.EndpointSlice or Projection.Replicas
            or Projection.Pod or Projection.Ingress or Projection.StatefulSet)
            tabs.Add((SummaryTab.Network, Words.Network));
        if (RelatedReads.Supports(item, Relation.Events)) tabs.Add((SummaryTab.Events, Words.Events));

        return Column(Row(ClusterTabs("related", tabs, () => SummarySection, tab =>
                {
                    if (tab != SummaryTab.Facts) SecretRevealed = false;
                    SummarySection = tab;
                }, compact: true))
                .AlignSelf(Align.Stretch).Background(Side),
            Dynamic(() => PageEntrance(SummarySection == SummaryTab.Facts ? FactsPanel(item) : RelatedPanel(item)))).Grow();
    }

    Node FactsPanel(ResourceItem item)
    {
        // Secret lists normally contain metadata only. Read the selected UID only
        // after an explicit reveal request, and never reveal a replacement row.
        void ToggleSecret()
        {
            if (CurrentItem != item || Inspecting || !IsActiveWorkspace) return;
            if (item.RawJson.Length == 0) _ = Reread(item, revealSecret: true);
            else SecretRevealed = !SecretRevealed;
        }
        return Column(
        Show(() => IsSecret(item), () => Button(() => SecretRevealed
            ? LocalText("Hide Secret", "隐藏 Secret") : LocalText("Reveal Secret", "显示 Secret"), ToggleSecret)
            .Enabled(() => !Inspecting && (item.RawJson.Length > 0 || item.Uid != "" && OffersVerb(item.Type, "get")))
            .ToolTip(item.RawJson.Length > 0 ? Words.Details : Words.ReloadByUID).TestId("secret-toggle")),
        Show(() => item.Type.Projection == Projection.Pod, CompareButton),
        Show(() => item.Type.Gvr == ResourceType.Namespaces.Gvr,
            () => Button(Words.ViewPods, () =>
            {
                if (Fresh(item) && ValidScope(item.Name)) Go(ResourceType.Pods, item.Name);
            }).Enabled(() => Fresh(item) && ValidScope(item.Name))),
        List(() => ObjectFacts(item, KColumns, SecretRevealed).Select((fact, index) => (fact, index)), x => (x.index, x.fact),
            x => SummaryRow(item, x.fact))
            .SelectionArea().Grow().TestId("k-facts")).Grow();
    }

    Node SummaryRow(ResourceItem item, SummaryFact fact)
    {
        if (fact.Link is { } link) return LinkRow(item, link);
        var line = new FactLine(fact.Label, fact.Value);
        if (fact.LabelKey is { Length: > 0 } key && fact.Value.Length <= 384)
        {
            // Only metadata.labels can create a query. A printer column or Secret
            // field with the same display name remains plain, selectable text.
            return ResourceFact(line, $"k-copy-label-{key}", ($"k-filter-label-{key}", () =>
            {
                if (!IsActiveWorkspace || Saving || Loading || Filtering || Dispatching || !Fresh(item)) return;
                Push(Here() with { Filter = fact.Value, Start = 0, Target = null, IssuesOnly = false });
                Query = fact.Value;
                IssuesOnly = false;
                _ = FilterRows();
            })).ToolTip(Local("Filter by this label", "按此标签筛选"));
        }
        return fact.CopyId == null ? Fact(line) : ResourceFact(line, fact.CopyId);
    }

    static bool IsSecret(ResourceItem item) => item.Type is { Group: "", Kind: "Secret" };

    static IEnumerable<SummaryFact> Configuration(ResourceItem item, bool reveal)
    {
        if (item.Type.Group != "" || item.Type.Kind is not ("Secret" or "ConfigMap")) yield break;
        if (item.RawJson.Length == 0) { yield return new("data", Words.UnknownOrIncomplete); yield break; }
        using var json = JsonDocument.Parse(item.RawJson);
        foreach (var field in new[] { "data", "stringData", "binaryData" })
        {
            if (!json.RootElement.TryGetProperty(field, out var values) || values.ValueKind != JsonValueKind.Object) continue;
            foreach (var pair in values.EnumerateObject())
                yield return new($"{field}.{pair.Name}", IsSecret(item) && !reveal ? "••••••" : pair.Value.ToString());
        }
    }

    internal readonly record struct SummaryFact(string Label, string Value, Link? Link = null,
        string? CopyId = null, string? LabelKey = null);

    static string Parts(params string?[] values) => string.Join(" · ", values.Where(v => !string.IsNullOrEmpty(v)));
    static string FieldValue(string value) => value.Length > 0 ? value : "—";

    // Use the same scalar formatters as the table. Expand previews in the virtual list.
    internal static IEnumerable<SummaryFact> ObjectFacts(ResourceItem item, KubeColumn[] fields, bool reveal = false)
    {
        var row = item.Data;
        var projection = item.Type.Projection;
        if (projection != Projection.Metadata && Guidance(item) is { } hint)
            yield return new(Local("Check", "排查建议"), hint);
        yield return new(Local("Kind / API", "种类 / API"), Parts(item.Type.Kind, item.Type.GroupVersion));
        if (projection == Projection.Pod && item.Status != item.Phase)
            yield return new(Local("Phase", "阶段"), FieldValue(PodPhase(item.Phase)));
        if (projection == Projection.Metadata && item.Type.Section == Cluster.Section.ApiGroups)
            foreach (var field in KubeColumn.ServerCells(item)) yield return new(field.Key, FieldValue(field.Value));
        foreach (var entry in Configuration(item, reveal)) yield return entry;
        foreach (var col in fields)
            if (!col.Preview) yield return new(col.Name, col.Show(item));

        if (projection != Projection.Metadata)
        {
            if (projection is not (Projection.Replicas or Projection.StatefulSet or Projection.DaemonSet))
            {
                if (item.Generation is { } generation) yield return new(Words.Generation, generation.ToString());
                if (item.ObservedGeneration is { } observed) yield return new(Words.Observed, observed.ToString());
            }
            foreach (var fact in ProjectedFacts(item)) yield return fact;
            foreach (var condition in row.Conditions)
                yield return new(Words.Condition, Parts(condition.Type, ConditionStatus(condition.Status), condition.Reason));
        }
        foreach (var link in References(item, SummaryTab.Owners)) yield return new("", "", link);
        yield return new("UID", FieldValue(item.Uid), CopyId: "k-copy-uid");
        yield return new(Words.ResourceVersion, FieldValue(item.Revision), CopyId: "k-copy-version");
        foreach (var l in row.Selector) yield return new(Words.Selector, $"{l.Key}={l.Value}");
        foreach (var l in row.Labels) yield return new(Words.Label, $"{l.Key}={l.Value}", LabelKey: l.Key);

        if (projection == Projection.Metadata) yield break;
        foreach (var c in row.Containers)
        {
            yield return new(c.Init ? Words.InitContainer : Words.Container, FieldValue(c.Name));
            yield return new(Words.Image, FieldValue(c.Image));
            if (projection == Projection.Pod)
            {
                yield return new(Words.Ready, c.HasReady ? c.Ready ? Words.Yes : Words.No : "—");
                yield return new(Words.RestartCount, c.HasRestarts ? c.Restarts.ToString() : "—");
                if (c.Reason != "") yield return new(Words.Reason, c.Reason);
                if (c.HasLastExitCode) yield return new(Words.LastExitCode, c.LastExitCode.ToString());
                if (c.LastReason != "") yield return new(Words.LastReason, c.LastReason);
                if (c.ImageId != "") yield return new(Words.ImageID, c.ImageId);
                if (c.RuntimeId != "") yield return new(Words.RuntimeID, c.RuntimeId);
                if (c.LastRuntimeId != "") yield return new(Local("Previous runtime ID", "上次运行时 ID"), c.LastRuntimeId);
            }
            if (projection is not (Projection.Pod or Projection.Replicas)) continue;
            if (!c.EnvironmentKnown) yield return new(Words.Variable, Words.UnknownOrIncomplete);
            foreach (var key in c.Environment.Union(c.EnvironmentValues.Keys))
                yield return new(Words.Variable, c.EnvironmentValues.TryGetValue(key, out var value) ? $"{key}={value}" : key);
            if (!c.MountsKnown) yield return new(Words.Mount, Words.UnknownOrIncomplete);
            foreach (var m in c.Mounts)
                yield return new(Words.Mount, m.ReadOnly ? $"{m.Name} → {m.Target} · {Words.ReadOnly}" : $"{m.Name} → {m.Target}");
            if (!c.PortsKnown) yield return new(Words.HostPort, Words.UnknownOrIncomplete);
            foreach (var p in c.HostPorts)
            {
                var address = p.Address.Contains(':') ? $"[{p.Address}]" : p.Address;
                var host = address == "" ? p.Published.ToString() : $"{address}:{p.Published}";
                yield return new(Words.HostPort, $"{host} → {p.Target}/{FieldValue(p.Protocol)}");
            }
        }
        foreach (var s in row.Samples)
        {
            yield return new(Words.Sample, FieldValue(Parts(s.Container, s.Timestamp, s.Window)));
            if (s.HasCpuNanos) yield return new("CPU", $"{s.CpuNanos} n");
            if (s.HasMemoryBytes) yield return new(Words.Memory, Inventory.Size(s.MemoryBytes));
        }
    }

    static IEnumerable<SummaryFact> ProjectedFacts(ResourceItem item)
    {
        var row = item.Data;
        switch (item.Type.Projection)
        {
            case Projection.Pod when item.Reason != "" && item.ContainerReason != null:
                yield return new(Local("Pod reason", "Pod 原因"), item.Reason);
                break;
            case Projection.Replicas when row.Workload is { } w:
                if (w.HasCurrent) yield return new(Words.Current, w.Current.ToString());
                if (w.HasUnavailable) yield return new(Local("Unavailable", "不可用"), w.Unavailable.ToString());
                if (w.Strategy != "") yield return new(Local("Strategy", "更新策略"), w.Strategy);
                break;
            case Projection.StatefulSet when row.Workload is { } stateful:
                yield return new(Local("Pod management", "Pod 管理策略"), FieldValue(stateful.ManagementPolicy));
                yield return new(Local("Current revision", "当前修订版"), FieldValue(stateful.CurrentRevision));
                yield return new(Local("Update revision", "更新修订版"), FieldValue(stateful.UpdateRevision));
                foreach (var name in stateful.ClaimTemplates)
                    yield return new(Local("Claim template", "卷声明模板"), name);
                break;
            case Projection.Job when row.Job is { } job:
                yield return new(Local("Parallelism", "并行度"), job.HasParallelism ? job.Parallelism.ToString() : "—");
                yield return new(Local("Backoff limit", "重试上限"), job.HasBackoffLimit ? job.BackoffLimit.ToString() : "—");
                yield return new(Local("Suspended", "已暂停"), job.HasSuspend ? job.Suspend ? Words.Yes : Words.No : "—");
                break;
            case Projection.CronJob when row.Cron is { } cron:
                yield return new(Local("Success history limit", "成功任务保留上限"),
                    cron.HasSuccessfulHistoryLimit ? cron.SuccessfulHistoryLimit.ToString() : "—");
                yield return new(Local("Failure history limit", "失败任务保留上限"),
                    cron.HasFailedHistoryLimit ? cron.FailedHistoryLimit.ToString() : "—");
                break;
            case Projection.Volume or Projection.Claim when item.Reason != "":
                yield return new(Words.Reason, item.Reason);
                break;
            case Projection.Service or Projection.EndpointSlice or Projection.Ingress:
                if (row.Network is { } network)
                {
                    foreach (var address in network.Addresses)
                        yield return new(Local("Load balancer", "负载均衡地址"), address);
                    foreach (var port in network.Ports)
                    {
                        var number = port.HasPort ? port.Port.ToString() : "—";
                        var protocol = port.Protocol == "" ? number : $"{number}/{port.Protocol}";
                        yield return new(Words.Ports, Parts(port.Name, protocol,
                            port.Target == "" ? null : $"{Words.Target} {port.Target}",
                            port.HasNodePort ? $"NodePort {port.NodePort}" : null));
                    }
                    foreach (var route in network.Routes)
                        yield return new(Local("Route", "路由"), Parts(route.Host, route.PathType,
                            $"Service {FieldValue(route.Service)}", route.Port == "" ? null : $"{Words.ServicePort} {route.Port}"));
                }
                if (row.Network?.Ports.Count is null or 0)
                    foreach (var port in row.Ports) yield return new(Words.Ports, port.ToString());
                break;
        }
    }
}
