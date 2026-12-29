using System.Collections.Immutable;
using System.Globalization;
using Forehold.Clusters;
using Resource = Forehold.Clusters.Resource;

namespace Forehold.Desktop.Cluster;

public enum Section { Cluster, Workloads, Network, Configuration, Storage, Metrics, ApiGroups }
public enum Projection { Metadata, Pod, Replicas, Service, EndpointSlice, Event, Metrics,
    StatefulSet, DaemonSet, Job, CronJob, Autoscaler, Node, Namespace, Ingress, NetworkPolicy, Claim, Volume, StorageClass }

public sealed class ResourceType
{
    internal Guid? Generation { get; private init; }
    public string Group { get; }
    public string Version { get; }
    public string Resource { get; }
    public string Kind { get; }
    public bool Namespaced { get; }
    public Section Section { get; }
    public Projection Projection { get; }
    public ImmutableArray<string> Verbs { get; }
    public string GroupVersion => Group.Length == 0 ? Version : Group + "/" + Version;
    internal (string, string, string) Gvr => (Group, Version, Resource);

    internal ResourceType(string group, string version, string resource, string kind,
        bool namespaced, Section section, ImmutableArray<string> verbs = default)
    {
        (Group, Version, Resource, Kind, Namespaced, Section) = (group, version, resource, kind, namespaced, section);
        Verbs = verbs.IsDefault ? [] : verbs;
        Projection = (group, version, resource) switch
        {
            ("", "v1", "pods") => Projection.Pod,
            ("apps", "v1", "deployments" or "replicasets") => Projection.Replicas,
            ("apps", "v1", "statefulsets") => Projection.StatefulSet,
            ("apps", "v1", "daemonsets") => Projection.DaemonSet,
            ("batch", "v1", "jobs") => Projection.Job,
            ("batch", "v1", "cronjobs") => Projection.CronJob,
            ("autoscaling", "v2", "horizontalpodautoscalers") => Projection.Autoscaler,
            ("", "v1", "nodes") => Projection.Node,
            ("", "v1", "namespaces") => Projection.Namespace,
            ("networking.k8s.io", "v1", "ingresses") => Projection.Ingress,
            ("networking.k8s.io", "v1", "networkpolicies") => Projection.NetworkPolicy,
            ("", "v1", "persistentvolumeclaims") => Projection.Claim,
            ("", "v1", "persistentvolumes") => Projection.Volume,
            ("storage.k8s.io", "v1", "storageclasses") => Projection.StorageClass,
            ("", "v1", "services") => Projection.Service,
            ("discovery.k8s.io", "v1", "endpointslices") => Projection.EndpointSlice,
            ("" or "events.k8s.io", "v1", "events") => Projection.Event,
            ("metrics.k8s.io", "v1beta1", "pods" or "nodes") => Projection.Metrics,
            _ => Projection.Metadata
        };
    }

    internal static ResourceType Discovered(Guid generation, string group, string version, Resource r)
    {
        var section = BuiltIns.FirstOrDefault(t => t.Group == group && t.Version == version && t.Resource == r.Name)?.Section;
        return new(group, version, r.Name, r.Kind, r.Namespaced, section ?? Section.ApiGroups, [.. r.Verbs])
            { Generation = generation };
    }

    // Navigation shortcuts, never a claim of availability or permission.
    public static ResourceType Namespaces { get; } = new("", "v1", "namespaces", "Namespace", false, Section.Cluster);
    public static ResourceType Pods { get; } = new("", "v1", "pods", "Pod", true, Section.Workloads);
    public static ResourceType Deployments { get; } = new("apps", "v1", "deployments", "Deployment", true, Section.Workloads);
    public static ImmutableArray<ResourceType> BuiltIns { get; } =
    [
        new("", "v1", "nodes", "Node", false, Section.Cluster), Namespaces,
        new("", "v1", "events", "Event", true, Section.Cluster),
        Pods, Deployments,
        new("apps", "v1", "statefulsets", "StatefulSet", true, Section.Workloads),
        new("apps", "v1", "daemonsets", "DaemonSet", true, Section.Workloads),
        new("batch", "v1", "jobs", "Job", true, Section.Workloads),
        new("batch", "v1", "cronjobs", "CronJob", true, Section.Workloads),
        new("apps", "v1", "replicasets", "ReplicaSet", true, Section.Workloads),
        new("autoscaling", "v2", "horizontalpodautoscalers", "HorizontalPodAutoscaler", true, Section.Workloads),
        new("", "v1", "services", "Service", true, Section.Network),
        new("discovery.k8s.io", "v1", "endpointslices", "EndpointSlice", true, Section.Network),
        new("networking.k8s.io", "v1", "ingresses", "Ingress", true, Section.Network),
        new("networking.k8s.io", "v1", "networkpolicies", "NetworkPolicy", true, Section.Network),
        new("", "v1", "configmaps", "ConfigMap", true, Section.Configuration),
        new("", "v1", "secrets", "Secret", true, Section.Configuration),
        new("", "v1", "persistentvolumeclaims", "PersistentVolumeClaim", true, Section.Storage),
        new("", "v1", "persistentvolumes", "PersistentVolume", false, Section.Storage),
        new("storage.k8s.io", "v1", "storageclasses", "StorageClass", false, Section.Storage),
        new("metrics.k8s.io", "v1beta1", "pods", "PodMetrics", true, Section.Metrics),
        new("metrics.k8s.io", "v1beta1", "nodes", "NodeMetrics", false, Section.Metrics),
        new("apiextensions.k8s.io", "v1", "customresourcedefinitions", "CustomResourceDefinition", false, Section.ApiGroups)
    ];
}

public sealed record ApiGroup(string Group, ImmutableArray<string> Versions);

/// <summary>One immutable handle per observed row. Copy nested details only on demand.</summary>
public sealed partial class ResourceItem
{
    internal readonly Row Data;
    internal readonly object Stamp;
    public ResourceType Type { get; }
    public string Namespace => Data.Namespace;
    public string Name => Data.Name;
    public string Uid => Data.Uid;
    public string Revision => Data.Revision;
    public string Created => Data.Created;
    public string Phase => Data.Phase;
    public string Reason => Data.Reason;
    public string Node => Data.Node;
    public string Service => Data.Service;
    public string ServiceType => Data.ServiceType;
    public long? Desired => Data.HasDesired ? Data.Desired : null;
    public long? Ready => Data.HasReady ? Data.Ready : null;
    public long? Available => Data.HasAvailable ? Data.Available : null;
    public long? Updated => Data.HasUpdated ? Data.Updated : null;
    public long? Generation => Data.HasGeneration ? Data.Generation : null;
    public long? ObservedGeneration => Data.HasObservedGeneration ? Data.ObservedGeneration : null;
    public long? DurationSeconds { get; }
    public long? EventCount => Data.HasCount ? Data.Count : null;
    public long? ReadyEndpoints => Type.Projection == Projection.EndpointSlice &&
        (Data.Network?.ReadinessKnown ?? Data.ReadyEndpoints > 0) ? Data.ReadyEndpoints : null;
    public long? EndpointCount => Data.Network is { HasEndpoints: true } n ? n.Endpoints : null;
    public long? ServicePortCount => Data.Network is { HasPortCount: true } n ? n.PortCount : PortCount > 0 ? PortCount : null;
    public string? Involved => Data.Involved?.Name;
    public string? Owner => Data.Owners.FirstOrDefault(o => o.Controller)?.Name;
    public int PortCount => Data.Ports.Count;
    public long PortAt(int index) => Data.Ports[index];
    public int ContainerCount => Data.Containers.Count;
    public string ContainerAt(int index) => Data.Containers[index].Name;
    public string ImageAt(int index) => Data.Containers[index].Image;
    public int SampleCount => Data.Samples.Count;
    public Sample SampleAt(int index) => Data.Samples[index].Clone();
    public int? ReadyContainers { get; private set; }
    public int RegularContainers { get; private set; }
    public long? Restarts { get; private set; }
    public string? ContainerReason { get; private set; }

    internal ResourceItem(ResourceType type, Row row, object stamp)
    {
        (Type, Data, Stamp) = (type, row, stamp);
        if (type.Projection == Projection.Pod) ReadPod(row);
        if (row.Job is { StartTime.Length: > 0, CompletionTime.Length: > 0 } job &&
            DateTimeOffset.TryParse(job.StartTime, CultureInfo.InvariantCulture, out var start) &&
            DateTimeOffset.TryParse(job.CompletionTime, CultureInfo.InvariantCulture, out var end) && end >= start)
            DurationSeconds = (end - start).Ticks / TimeSpan.TicksPerSecond;
        Status = ProjectStatus();
        HasIssue = CheckIssue();
    }

    void ReadPod(Row row)
    {
        int? ready = 0;
        long? restarts = 0;
        for (int i = 0; i < row.Containers.Count; i++)
        {
            var c = row.Containers[i];
            if (ContainerFailure(c.Reason) && ContainerReason != "CrashLoopBackOff") ContainerReason = c.Reason;
            else if (c.Reason.Length > 0 && c.Reason != "Completed") ContainerReason ??= c.Reason;
            if (c.HasRestarts && c.Restarts >= 0 && c.Restarts <= long.MaxValue - restarts) restarts += c.Restarts;
            else restarts = null;
            if (c.Init) continue;
            RegularContainers++;
            if (!c.HasReady) ready = null;
            else if (c.Ready) ready++;
        }
        if (RegularContainers > 0) (ReadyContainers, Restarts) = (ready, restarts);
    }

    public string Message => Data.Message;
    public string RawJson => Data.RawJson;
    public IReadOnlyDictionary<string, string> Columns => Data.Columns.AsReadOnly();

    public Row CopyDetails() => Data.CopyFull();

    internal bool Matches(string text, Func<ResourceItem, string, bool>? matchesLabel)
    {
        bool Has(string? s) => s?.Contains(text, StringComparison.OrdinalIgnoreCase) == true;
        if (Has(Name) || Has(Namespace) || Has(Uid)) return true;
        for (int i = 0; i < Data.Owners.Count; i++)
            if (Has(Data.Owners[i].Name)) return true;
        if (Type.Projection == Projection.Metadata) return false;
        if (Has(Node) || Has(Phase) || Has(Reason) || Has(Service)
            || Has(Status) || matchesLabel?.Invoke(this, text) == true
            || Has(Data.PodIp) || Has(Data.NodeInfo?.InternalIp) || Has(Data.NodeInfo?.Kubelet)
            || Has(Data.Network?.ClusterIp) || Has(Data.Network?.ExternalName) || Has(Data.Network?.IngressClass)
            || Has(Data.Storage?.StorageClass) || Has(Data.Storage?.Volume) || Has(Data.Storage?.Claim?.Name)
            || Has(Data.Storage?.Provisioner) || Has(Data.Autoscaler?.Target?.Name) || Has(Data.Cron?.Schedule)
            || Has(ServiceType) || Has(Involved)) return true;
        if (Data.Workload is { } workload)
            for (int i = 0; i < workload.ClaimTemplates.Count; i++)
                if (Has(workload.ClaimTemplates[i])) return true;
        for (int i = 0; i < Data.Targets.Count; i++)
            if (Has(Data.Targets[i].Name)) return true;
        if (Data.Network is { } network)
        {
            for (int i = 0; i < network.Ports.Count; i++)
                if (Has(network.Ports[i].Name) || Has(network.Ports[i].Target)) return true;
            for (int i = 0; i < network.Routes.Count; i++)
                if (Has(network.Routes[i].Host) || Has(network.Routes[i].Service)) return true;
            for (int i = 0; i < network.Addresses.Count; i++)
                if (Has(network.Addresses[i])) return true;
        }
        for (int i = 0; i < Data.Conditions.Count; i++)
            if (Has(Data.Conditions[i].Type) || Has(Data.Conditions[i].Reason)) return true;
        for (int i = 0; i < Data.Containers.Count; i++)
        {
            var c = Data.Containers[i];
            if (Has(c.Image) || Has(c.Name) || Has(c.Reason)) return true;
        }
        return false;
    }
}

public sealed partial class ResourcePage
{
    internal sealed class PageStamp { internal volatile bool Changed; }
    internal readonly PageStamp Stamp = new();
    internal readonly ReadSlot<object> Changes = new();
    internal string WatchId { get; }
    public ImmutableArray<ResourceItem> Items { get; }
    internal int Issues { get; }
    internal ResourcePage(ResourceType type, Reply reply)
    {
        WatchId = reply.WatchId;
        var items = ImmutableArray.CreateBuilder<ResourceItem>(reply.Rows.Count);
        foreach (var row in reply.Rows)
        {
            var item = new ResourceItem(type, row, Stamp);
            if (item.HasIssue) Issues++;
            items.Add(item);
        }
        Items = items.MoveToImmutable();
    }

    public ImmutableArray<ResourceItem> Filter(string text, CancellationToken token = default) =>
        Filter(text, null, token);

    internal ImmutableArray<ResourceItem> Filter(string text, Func<ResourceItem, string, bool>? matchesLabel,
        CancellationToken token)
    {
        text = text.Trim();
        if (text.Length == 0) return Items;
        var matches = ImmutableArray.CreateBuilder<ResourceItem>();
        foreach (var item in Items)
        {
            token.ThrowIfCancellationRequested();
            if (item.Matches(text, matchesLabel)) matches.Add(item);
        }
        return matches.DrainToImmutable();
    }
}
