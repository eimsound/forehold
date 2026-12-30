using Forehold.Desktop.Cluster;

namespace Forehold.Desktop;

internal sealed record KubeColumn(string Name, Func<ResourceItem, string?> Value, int Width = 135,
    Func<ResourceItem, long?>? Number = null, bool IsStatus = false, bool Preview = false)
{
    public string Show(ResourceItem item)
    {
        if (Value(item) is not { Length: > 0 } value) return "—";
        return value;
    }

    public int Compare(ResourceItem a, ResourceItem b) => Number != null ? Nullable.Compare(Number(a), Number(b)) :
        StringComparer.OrdinalIgnoreCase.Compare(Value(a), Value(b));

    static KubeColumn Count(string name, Func<ResourceItem, long?> value) =>
        new(name, r => value(r)?.ToString(), Math.Max(84, name.Length * (Chinese ? 14 : 7) + 48), value);

    static string L(string en, string zh) => Chinese ? zh : en;
    static string? Bool(bool? value) => value is bool b ? b ? Words.Yes : Words.No : null;
    static string? Truth(string? value) => value switch
    {
        "True" => Words.Yes, "False" => Words.No, "Unknown" => Words.Unknown, _ => null
    };

    static string? FirstImage(ResourceItem item) => item.ContainerCount > 0 ? item.ImageAt(0) : null;
    static string? Target(Forehold.Clusters.Reference? target) =>
        target is not { Name.Length: > 0 } ? null : target.Kind.Length > 0 ? $"{target.Kind}/{target.Name}" : target.Name;

    static KubeColumn[] Ports() => [
        Count(Words.Ports, r => r.ServicePortCount),
        Count(Words.FirstPort, r => r.Data.Network is { } n ?
            n.Ports.FirstOrDefault() is { HasPort: true } p ? p.Port : null : r.PortCount > 0 ? r.PortAt(0) : null) with { Preview = true },
        new(L("Protocol", "协议"), r => r.Data.Network?.Ports.FirstOrDefault()?.Protocol, Preview: true)];

    static KubeColumn[] Storage() => [
        new(Words.Status, r => r.DisplayStatus, IsStatus: true),
        new("StorageClass", r => r.Data.Storage?.StorageClass),
        new(L("Capacity", "容量"), r => r.Data.Storage?.Capacity),
        new(L("Access modes", "访问模式"), r => r.Data.Storage is { } v ? string.Join(", ", v.AccessModes) : null, 174),
        new(L("Volume mode", "卷模式"), r => r.Data.Storage?.VolumeMode)];

    public static KubeColumn[] For(ResourceView view, ResourcePage? page = null)
    {
        var all = view.Namespace == ResourceView.All;
        var defaults = For(view.Type.Projection, all);
        if (view.Type.Section != Cluster.Section.ApiGroups || view.Type.Projection != Projection.Metadata ||
            page?.Items.FirstOrDefault() is not { Data.Columns.Count: > 0 } sample) return defaults;

        // Use the API server's Table headers as supplied. Watch updates can lack these
        // cells, so never copy a previous version's value into a newer resource.
        int prefix = all ? 2 : 1;
        return [.. defaults[..prefix], .. ServerCells(sample).Take(12).Select(pair =>
            new KubeColumn(pair.Key, r => r.Data.Columns.GetValueOrDefault(pair.Key), 165, Preview: true)),
            .. defaults[prefix..]];
    }

    internal static IEnumerable<KeyValuePair<string, string>> ServerCells(ResourceItem item) =>
        item.Data.Columns.Where(pair => pair.Key.Length > 0 &&
            !pair.Key.Equals("Name", StringComparison.OrdinalIgnoreCase) &&
            !pair.Key.Equals("Namespace", StringComparison.OrdinalIgnoreCase));

    internal static KubeColumn[] For(Projection projection, bool allNamespaces)
    {
        List<KubeColumn> columns = [new(Words.Name, r => r.Name, 224)];
        if (allNamespaces) columns.Add(new(Words.Namespace, r => r.Namespace));
        KubeColumn[] details = projection switch
        {
            Projection.Pod => [
                new(Words.Status, r => r.DisplayStatus, 152, IsStatus: true),
                new(Words.Ready, r => r.ReadyContainers is { } n ? $"{n}/{r.RegularContainers}" : null, 90, r => r.ReadyContainers),
                Count(Words.Restarts, r => r.Restarts), new(Words.Reason, r => r.ContainerReason ?? r.Reason, 155),
                new(Words.Node, r => r.Node), new("Pod IP", r => r.Data.PodIp), new(Words.Controller, r => r.Owner),
                new(Words.FirstImage, FirstImage, 206, Preview: true)],
            Projection.Replicas => [
                Count(Words.Desired, r => r.Desired), Count(Words.Ready, r => r.Ready), Count(Words.Available, r => r.Available),
                Count(Words.Updated, r => r.Updated), Count(Words.Generation, r => r.Generation), Count(Words.Observed, r => r.ObservedGeneration),
                new(Words.Controller, r => r.Owner), new(Words.FirstImage, FirstImage, 206, Preview: true)],
            Projection.StatefulSet or Projection.DaemonSet => [
                Count(Words.Ready, r => r.Ready), Count(Words.Desired, r => r.Desired),
                Count(Words.Available, r => r.Available), Count(Words.Updated, r => r.Updated),
                projection == Projection.StatefulSet ? new("Service", r => r.Service) :
                    Count(L("Misscheduled", "错调度"), r => r.Data.Workload is { HasMisscheduled: true } w ? w.Misscheduled : null),
                new(Words.FirstImage, FirstImage, 206, Preview: true), new(L("Strategy", "更新策略"), r => r.Data.Workload?.Strategy),
                Count(L("Unavailable", "不可用"), r => r.Data.Workload is { HasUnavailable: true } w ? w.Unavailable : null),
                Count(Words.Current, r => r.Data.Workload is { HasCurrent: true } w ? w.Current : null),
                Count(Words.Generation, r => r.Generation), Count(Words.Observed, r => r.ObservedGeneration)],
            Projection.Job => [
                new(Words.Status, r => r.DisplayStatus, IsStatus: true), Count(Words.Succeeded, r => r.Data.Job is { HasSucceeded: true } j ? j.Succeeded : null),
                Count(L("Completions", "目标次数"), r => r.Data.Job is { HasCompletions: true } j ? j.Completions : null),
                Count(Words.Failed, r => r.Data.Job is { HasFailed: true } j ? j.Failed : null),
                Count(L("Active", "活跃"), r => r.Data.Job is { HasActive: true } j ? j.Active : null),
                Count(L("Duration (s)", "耗时（秒）"), r => r.DurationSeconds),
                new(Words.Controller, r => r.Owner), new(L("Started", "开始时间"), r => r.Data.Job?.StartTime, 190),
                new(L("Completed", "完成时间"), r => r.Data.Job?.CompletionTime, 190), new(Words.FirstImage, FirstImage, 206, Preview: true)],
            Projection.CronJob => [
                new(L("Schedule", "调度表达式"), r => r.Data.Cron?.Schedule),
                new(L("Time zone", "时区"), r => r.Data.Cron?.TimeZone),
                new(L("Suspended", "已暂停"), r => Bool(r.Data.Cron is { HasSuspend: true } c ? c.Suspend : null)),
                Count(L("Active", "活跃"), r => r.Data.Cron is { HasActive: true } c ? c.Active : null),
                new(L("Last scheduled", "上次调度"), r => r.Data.Cron?.LastSchedule, 190),
                new(L("Last success", "上次成功"), r => r.Data.Cron?.LastSuccess, 190),
                new(L("Concurrency", "并发策略"), r => r.Data.Cron?.ConcurrencyPolicy), new(Words.FirstImage, FirstImage, 206, Preview: true)],
            Projection.Autoscaler => [
                new(Words.Target, r => Target(r.Data.Autoscaler?.Target), 196),
                Count(Words.Current, r => r.Data.Autoscaler is { HasCurrent: true } a ? a.Current : null),
                Count(Words.Desired, r => r.Desired),
                Count(L("Minimum", "最小副本"), r => r.Data.Autoscaler is { HasMinimum: true } a ? a.Minimum : null),
                Count(L("Maximum", "最大副本"), r => r.Data.Autoscaler is { HasMaximum: true } a ? a.Maximum : null),
                Count("CPU %", r => r.Data.Autoscaler is { HasCurrentCpuPercent: true } a ? a.CurrentCpuPercent : null),
                Count(L("Target CPU %", "目标 CPU %"), r => r.Data.Autoscaler is { HasTargetCpuPercent: true } a ? a.TargetCpuPercent : null),
                new(L("Scaling active", "伸缩活跃"), r => Truth(r.Condition("ScalingActive"))),
                new(L("Last scale", "上次伸缩"), r => r.Data.Autoscaler?.LastScale, 190)],
            Projection.Node => [
                new(Words.Status, r => r.DisplayStatus, IsStatus: true), new(L("Internal IP", "内部 IP"), r => r.Data.NodeInfo?.InternalIp),
                new("Kubelet", r => r.Data.NodeInfo?.Kubelet),
                new(L("Memory pressure", "内存压力"), r => Truth(r.Condition("MemoryPressure")), 150),
                new(L("Disk pressure", "磁盘压力"), r => Truth(r.Condition("DiskPressure"))),
                new(L("Cordoned", "禁止调度"), r => Bool(r.Data.NodeInfo is { HasUnschedulable: true } n ? n.Unschedulable : null)),
                new(L("Allocatable CPU", "可分配 CPU"), r => r.Data.NodeInfo?.AllocatableCpu),
                new(L("Allocatable memory", "可分配内存"), r => r.Data.NodeInfo?.AllocatableMemory, 166),
                new(L("Pod limit", "Pod 上限"), r => r.Data.NodeInfo?.AllocatablePods),
                new(L("Runtime", "运行时"), r => r.Data.NodeInfo?.Runtime, 176),
                new(L("OS", "操作系统"), r => r.Data.NodeInfo?.Os), new(L("Architecture", "架构"), r => r.Data.NodeInfo?.Architecture)],
            Projection.Namespace => [new(Words.Status, r => r.DisplayStatus, IsStatus: true), new(Words.Reason, r =>
                r.Data.Conditions.FirstOrDefault(c => c.Status == "True")?.Reason, 215)],
            Projection.Service => [
                new(Words.Type, r => r.ServiceType), new("Cluster IP", r => r.Data.Network?.ClusterIp), .. Ports(),
                new(L("Target port", "目标端口"), r => r.Data.Network?.Ports.FirstOrDefault()?.Target, Preview: true),
                Count("NodePort", r => r.Data.Network?.Ports.FirstOrDefault() is { HasNodePort: true } p ? p.NodePort : null) with { Preview = true },
                new(L("External name", "外部名称"), r => r.Data.Network?.ExternalName),
                new(L("Address", "地址"), r => r.Data.Network?.Addresses.FirstOrDefault(), Preview: true),
                new(L("Session affinity", "会话亲和性"), r => r.Data.Network?.Affinity)],
            Projection.EndpointSlice => [new("Service", r => r.Service), Count(Words.ReadyEndpoints, r => r.ReadyEndpoints),
                Count(L("Endpoints", "端点数"), r => r.EndpointCount), new(L("Address type", "地址类型"), r => r.Data.Network?.AddressType),
                .. Ports()],
            Projection.Ingress => [
                new(L("First host", "首个域名"), r => r.Data.Network?.Routes.FirstOrDefault()?.Host, 192, Preview: true),
                new("Service", r => r.Data.Network?.Routes.FirstOrDefault()?.Service, Preview: true),
                new(Words.ServicePort, r => r.Data.Network?.Routes.FirstOrDefault()?.Port, Preview: true),
                new(L("Class", "入口类"), r => r.Data.Network?.IngressClass),
                new(L("Address", "地址"), r => r.Data.Network?.Addresses.FirstOrDefault(), 174, Preview: true),
                Count(L("Rules", "规则数"), r => r.Data.Network is { HasIngressRules: true } n ? n.IngressRules : null),
                Count("TLS", r => r.Data.Network is { HasTlsCount: true } n ? n.TlsCount : null)],
            Projection.NetworkPolicy => [
                new(Words.Type, r => r.Data.Network is { } n ? string.Join(", ", n.PolicyTypes) : null),
                Count(L("Selector terms", "选择条件数"), r => r.Data.Network is { HasSelectorTerms: true } n ? n.SelectorTerms : null),
                Count(L("Ingress rules", "入站规则"), r => r.Data.Network is { HasIngressRules: true } n ? n.IngressRules : null),
                Count(L("Egress rules", "出站规则"), r => r.Data.Network is { HasEgressRules: true } n ? n.EgressRules : null)],
            Projection.Claim => [.. Storage(), new(L("Requested", "申请容量"), r => r.Data.Storage?.Requested),
                new("PersistentVolume", r => r.Data.Storage?.Volume, 180)],
            Projection.Volume => [.. Storage(), new("PersistentVolumeClaim", r => r.Data.Storage?.Claim is { Name.Length: > 0 } c ?
                c.Namespace.Length > 0 ? $"{c.Namespace}/{c.Name}" : c.Name : null, 180),
                new(L("Reclaim policy", "回收策略"), r => r.Data.Storage?.ReclaimPolicy)],
            Projection.StorageClass => [new(L("Provisioner", "制备器"), r => r.Data.Storage?.Provisioner, 215),
                new(L("Reclaim policy", "回收策略"), r => r.Data.Storage?.ReclaimPolicy),
                new(L("Binding mode", "绑定模式"), r => r.Data.Storage?.BindingMode, 182),
                new(L("Expansion", "允许扩容"), r => Bool(r.Data.Storage is { HasAllowExpansion: true } s ? s.AllowExpansion : null))],
            Projection.Event => [new(Words.Type, r => r.DisplayStatus, IsStatus: true), new(Words.Object, r => Target(r.Data.Involved), 190),
                new(Words.Reason, r => r.Reason, 172), Count(Words.Count, r => r.EventCount),
                new(L("Message", "消息"), r => r.Message, 288),
                new(L("Last seen", "最近发生"), r => r.Data.EventLastSeen, 200)],
            Projection.Metrics => [Count(Words.Samples, r => r.SampleCount > 0 ? r.SampleCount : null),
                new(Words.FirstContainer, r => r.Data.Samples.FirstOrDefault()?.Container),
                Count("CPU (n)", r => r.Data.Samples.FirstOrDefault() is { HasCpuNanos: true } s ? s.CpuNanos : null),
                new(Words.Memory, r => r.Data.Samples.FirstOrDefault() is { HasMemoryBytes: true } s ? Inventory.Size(s.MemoryBytes) : null,
                    Number: r => r.Data.Samples.FirstOrDefault() is { HasMemoryBytes: true } s ? s.MemoryBytes : null),
                new(Words.SampleTime, r => r.Data.Samples.FirstOrDefault()?.Timestamp, 198)],
            _ => [new(Words.Controller, r => r.Owner),
                Count(L("Labels", "标签数"), r => r.Data.Labels.Count > 0 ? r.Data.Labels.Count : null) with { Preview = true },
                new(Words.ResourceVersion, r => r.Revision, 165, Preview: true), new("UID", r => r.Uid, 290, Preview: true)]
        };
        columns.AddRange(details);
        if (projection != Projection.Metrics) columns.Add(new(Words.Created, r => r.Created, 190));
        return [.. columns];
    }
}
