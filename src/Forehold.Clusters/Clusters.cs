using Forehold.Clusters.Discovery;

namespace Forehold.Clusters;

public enum Operation
{
    Unknown = 0, Hello = 1, Candidates = 2, Activate = 3, Discover = 4, List = 5, Detail = 6,
    Logs = 7, Watch = 8, Lookup = 9, PreviewScale = 10, ConfirmScale = 11, Resolve = 12,
    StartForward = 13, MonitorForward = 14, StopForward = 15, Metrics = 16, ReadManifest = 17,
    DryRunManifest = 18, SaveManifest = 19, CheckedLogs = 20, CheckChanges = 21, Subscribe = 22,
    Unsubscribe = 23, PreviewWorkload = 24, ConfirmWorkload = 25, PrepareWorkload = 26
}

public enum Scope
{
    Unspecified = 0, Namespace = 1, All = 2, Cluster = 3
}

public enum State
{
    Unset = 0, Ok = 1, VersionMismatch = 2, Denied = 3, Unauthorized = 4, Missing = 5, Changed = 6,
    Unsupported = 7, Limit = 8, Unavailable = 9, Throttled = 10, Expired = 11, Unchanged = 12,
    Invalid = 13, Managed = 14, OwnershipUnknown = 15, ZeroConfirmationRequired = 16, PreviewFailed = 17,
    Conflict = 18, Uncertain = 19, Submitted = 20, Interrupted = 21, Stopped = 22
}

public enum WorkloadAction
{
    NoAction = 0, Create = 1, Apply = 2, Delete = 3
}

public sealed class Request
{
    public Operation Operation { get; set; }
    public string File { get; set; } = "";
    public string Context { get; set; } = "";
    public ReadOnlyMemory<byte> Fingerprint { get; set; }
    public string Group { get; set; } = "";
    public string Version { get; set; } = "";
    public string Resource { get; set; } = "";
    public Scope Scope { get; set; }
    public string Namespace { get; set; } = "";
    public string Name { get; set; } = "";
    public string Uid { get; set; } = "";
    public string Container { get; set; } = "";
    public bool Previous { get; set; }
    public int Replicas { get; set; }
    public string Token { get; set; } = "";
    public bool ConfirmZero { get; set; }
    public Reference? Source { get; set; }
    public uint Port { get; set; }
    public Choice? Choice { get; set; }
    public string Address { get; set; } = "";
    public uint LocalPort { get; set; }
    public ManifestTarget? Manifest { get; set; }
    public string Yaml { get; set; } = "";
    public LogAttempt? Attempt { get; set; }
    public string WatchId { get; set; } = "";
    public string WatchCursor { get; set; } = "";
    public WorkloadAction WorkloadAction { get; set; }

    public Request Clone()
    {
        var copy = (Request)MemberwiseClone();
        copy.Fingerprint = Fingerprint.ToArray();
        copy.Source = Source?.Clone();
        copy.Choice = Choice?.Clone();
        copy.Manifest = Manifest?.Clone();
        copy.Attempt = Attempt?.Clone();
        return copy;
    }
}

public sealed class WorkloadPreview
{
    public ManifestTarget Target { get; set; } = new();
    public WorkloadAction Action { get; set; }
    public string BeforeYaml { get; set; } = "";
    public string AfterYaml { get; set; } = "";
    public string Token { get; set; } = "";
    public long ExpiresUnixMs { get; set; }

    public WorkloadPreview Clone()
    {
        var copy = (WorkloadPreview)MemberwiseClone();
        copy.Target = Target.Clone();
        return copy;
    }
}

public sealed class ManifestTarget : IEquatable<ManifestTarget>
{
    public string Group { get; set; } = "";
    public string Version { get; set; } = "";
    public string Resource { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Namespace { get; set; } = "";
    public string Name { get; set; } = "";
    public string Uid { get; set; } = "";
    public string Revision { get; set; } = "";

    public bool Equals(ManifestTarget? other) => other != null &&
        Group == other.Group && Version == other.Version &&
        Resource == other.Resource && Kind == other.Kind &&
        Namespace == other.Namespace && Name == other.Name &&
        Uid == other.Uid && Revision == other.Revision;
    public override bool Equals(object? obj) => Equals(obj as ManifestTarget);
    public override int GetHashCode() => HashCode.Combine(Group, Version, Resource, Kind, Namespace, Name, Uid, Revision);

    public ManifestTarget Clone() => (ManifestTarget)MemberwiseClone();
}

public sealed class Candidate
{
    public string Context { get; set; } = "";
    public string Cluster { get; set; } = "";
    public string User { get; set; } = "";
    public string Namespace { get; set; } = "";
    public string Server { get; set; } = "";
    public bool Supported { get; set; }
    public bool EmbeddedCa { get; set; }

    public Candidate Clone() => (Candidate)MemberwiseClone();
}

public sealed class Resource
{
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "";
    public bool Namespaced { get; set; }
    public List<string> Verbs { get; private set; } = [];

    public Resource Clone()
    {
        var copy = (Resource)MemberwiseClone();
        copy.Verbs = [.. Verbs];
        return copy;
    }
}

public sealed class Reference : IEquatable<Reference>
{
    public string Kind { get; set; } = "";
    public string Name { get; set; } = "";
    public string Uid { get; set; } = "";
    public bool Controller { get; set; }
    public string Namespace { get; set; } = "";

    public bool Equals(Reference? other) => other != null &&
        Kind == other.Kind && Name == other.Name &&
        Uid == other.Uid && Controller == other.Controller &&
        Namespace == other.Namespace;
    public override bool Equals(object? obj) => Equals(obj as Reference);
    public override int GetHashCode() => HashCode.Combine(Kind, Name, Uid, Controller, Namespace);

    public Reference Clone() => (Reference)MemberwiseClone();
}

public sealed class Container
{
    public string Name { get; set; } = "";
    public string Image { get; set; } = "";
    public List<string> Environment { get; private set; } = [];
    public string Reason { get; set; } = "";
    bool? ready;
    public bool Ready { get => ready ?? default; set => ready = value; }
    public bool HasReady => ready.HasValue;
    public void ClearReady() => ready = null;
    long? restarts;
    public long Restarts { get => restarts ?? default; set => restarts = value; }
    public bool HasRestarts => restarts.HasValue;
    public void ClearRestarts() => restarts = null;
    public bool Init { get; set; }
    public string RuntimeId { get; set; } = "";
    public string ImageId { get; set; } = "";
    long? lastExitCode;
    public long LastExitCode { get => lastExitCode ?? default; set => lastExitCode = value; }
    public bool HasLastExitCode => lastExitCode.HasValue;
    public void ClearLastExitCode() => lastExitCode = null;
    public string LastReason { get; set; } = "";
    public bool EnvironmentKnown { get; set; }
    public bool MountsKnown { get; set; }
    public bool PortsKnown { get; set; }
    public List<VolumeMount> Mounts { get; private set; } = [];
    public List<HostPort> HostPorts { get; private set; } = [];
    public string LastRuntimeId { get; set; } = "";
    public Dictionary<string, string> EnvironmentValues { get; private set; } = [];

    public Container Clone()
    {
        var copy = (Container)MemberwiseClone();
        copy.Environment = [.. Environment];
        copy.Mounts = Mounts.ConvertAll(item => item.Clone());
        copy.HostPorts = HostPorts.ConvertAll(item => item.Clone());
        copy.EnvironmentValues = new(EnvironmentValues);
        return copy;
    }

    public Container CopyFull() => Clone();
}

public sealed class VolumeMount
{
    public string Name { get; set; } = "";
    public string Target { get; set; } = "";
    public bool ReadOnly { get; set; }

    public VolumeMount Clone() => (VolumeMount)MemberwiseClone();
}

public sealed class HostPort
{
    public string Address { get; set; } = "";
    public long Published { get; set; }
    public long Target { get; set; }
    public string Protocol { get; set; } = "";

    public HostPort Clone() => (HostPort)MemberwiseClone();
}

public sealed class Row
{
    public string Name { get; set; } = "";
    public string Namespace { get; set; } = "";
    public string Uid { get; set; } = "";
    public string Revision { get; set; } = "";
    public List<Reference> Owners { get; private set; } = [];
    public string Phase { get; set; } = "";
    public string Reason { get; set; } = "";
    long? desired;
    public long Desired { get => desired ?? default; set => desired = value; }
    public bool HasDesired => desired.HasValue;
    public void ClearDesired() => desired = null;
    long? ready;
    public long Ready { get => ready ?? default; set => ready = value; }
    public bool HasReady => ready.HasValue;
    public void ClearReady() => ready = null;
    long? available;
    public long Available { get => available ?? default; set => available = value; }
    public bool HasAvailable => available.HasValue;
    public void ClearAvailable() => available = null;
    public List<Container> Containers { get; private set; } = [];
    public Dictionary<string, string> Selector { get; private set; } = [];
    public Dictionary<string, string> Labels { get; private set; } = [];
    public string Service { get; set; } = "";
    public List<Reference> Targets { get; private set; } = [];
    public Reference? Involved { get; set; }
    long? count;
    public long Count { get => count ?? default; set => count = value; }
    public bool HasCount => count.HasValue;
    public void ClearCount() => count = null;
    public string Node { get; set; } = "";
    public List<Condition> Conditions { get; private set; } = [];
    public string Created { get; set; } = "";
    public string ServiceType { get; set; } = "";
    public List<long> Ports { get; private set; } = [];
    public long ReadyEndpoints { get; set; }
    public List<Sample> Samples { get; private set; } = [];
    long? generation;
    public long Generation { get => generation ?? default; set => generation = value; }
    public bool HasGeneration => generation.HasValue;
    public void ClearGeneration() => generation = null;
    long? observedGeneration;
    public long ObservedGeneration { get => observedGeneration ?? default; set => observedGeneration = value; }
    public bool HasObservedGeneration => observedGeneration.HasValue;
    public void ClearObservedGeneration() => observedGeneration = null;
    long? updated;
    public long Updated { get => updated ?? default; set => updated = value; }
    public bool HasUpdated => updated.HasValue;
    public void ClearUpdated() => updated = null;
    public WorkloadSummary? Workload { get; set; }
    public JobSummary? Job { get; set; }
    public CronSummary? Cron { get; set; }
    public NodeSummary? NodeInfo { get; set; }
    public NetworkSummary? Network { get; set; }
    public StorageSummary? Storage { get; set; }
    public AutoscalerSummary? Autoscaler { get; set; }
    public string EventLastSeen { get; set; } = "";
    public string PodIp { get; set; } = "";
    public string Message { get; set; } = "";
    public string RawJson { get; set; } = "";
    public Dictionary<string, string> Columns { get; private set; } = [];

    public Row Clone()
    {
        var copy = (Row)MemberwiseClone();
        copy.Owners = Owners.ConvertAll(item => item.Clone());
        copy.Containers = Containers.ConvertAll(item => item.Clone());
        copy.Selector = new(Selector);
        copy.Labels = new(Labels);
        copy.Targets = Targets.ConvertAll(item => item.Clone());
        copy.Involved = Involved?.Clone();
        copy.Conditions = Conditions.ConvertAll(item => item.Clone());
        copy.Ports = [.. Ports];
        copy.Samples = Samples.ConvertAll(item => item.Clone());
        copy.Workload = Workload?.Clone();
        copy.Job = Job?.Clone();
        copy.Cron = Cron?.Clone();
        copy.NodeInfo = NodeInfo?.Clone();
        copy.Network = Network?.Clone();
        copy.Storage = Storage?.Clone();
        copy.Autoscaler = Autoscaler?.Clone();
        copy.Columns = new(Columns);
        return copy;
    }

    public Row CopyFull() => Clone();
}

public sealed class WorkloadSummary
{
    long? current;
    public long Current { get => current ?? default; set => current = value; }
    public bool HasCurrent => current.HasValue;
    public void ClearCurrent() => current = null;
    long? unavailable;
    public long Unavailable { get => unavailable ?? default; set => unavailable = value; }
    public bool HasUnavailable => unavailable.HasValue;
    public void ClearUnavailable() => unavailable = null;
    long? misscheduled;
    public long Misscheduled { get => misscheduled ?? default; set => misscheduled = value; }
    public bool HasMisscheduled => misscheduled.HasValue;
    public void ClearMisscheduled() => misscheduled = null;
    public string Strategy { get; set; } = "";
    public string ManagementPolicy { get; set; } = "";
    public List<string> ClaimTemplates { get; private set; } = [];
    public string CurrentRevision { get; set; } = "";
    public string UpdateRevision { get; set; } = "";

    public WorkloadSummary Clone()
    {
        var copy = (WorkloadSummary)MemberwiseClone();
        copy.ClaimTemplates = [.. ClaimTemplates];
        return copy;
    }
}

public sealed class JobSummary
{
    long? completions;
    public long Completions { get => completions ?? default; set => completions = value; }
    public bool HasCompletions => completions.HasValue;
    public void ClearCompletions() => completions = null;
    long? succeeded;
    public long Succeeded { get => succeeded ?? default; set => succeeded = value; }
    public bool HasSucceeded => succeeded.HasValue;
    public void ClearSucceeded() => succeeded = null;
    long? failed;
    public long Failed { get => failed ?? default; set => failed = value; }
    public bool HasFailed => failed.HasValue;
    public void ClearFailed() => failed = null;
    long? active;
    public long Active { get => active ?? default; set => active = value; }
    public bool HasActive => active.HasValue;
    public void ClearActive() => active = null;
    long? parallelism;
    public long Parallelism { get => parallelism ?? default; set => parallelism = value; }
    public bool HasParallelism => parallelism.HasValue;
    public void ClearParallelism() => parallelism = null;
    long? backoffLimit;
    public long BackoffLimit { get => backoffLimit ?? default; set => backoffLimit = value; }
    public bool HasBackoffLimit => backoffLimit.HasValue;
    public void ClearBackoffLimit() => backoffLimit = null;
    bool? suspend;
    public bool Suspend { get => suspend ?? default; set => suspend = value; }
    public bool HasSuspend => suspend.HasValue;
    public void ClearSuspend() => suspend = null;
    public string StartTime { get; set; } = "";
    public string CompletionTime { get; set; } = "";

    public JobSummary Clone() => (JobSummary)MemberwiseClone();
}

public sealed class CronSummary
{
    public string Schedule { get; set; } = "";
    public string TimeZone { get; set; } = "";
    public string ConcurrencyPolicy { get; set; } = "";
    bool? suspend;
    public bool Suspend { get => suspend ?? default; set => suspend = value; }
    public bool HasSuspend => suspend.HasValue;
    public void ClearSuspend() => suspend = null;
    long? active;
    public long Active { get => active ?? default; set => active = value; }
    public bool HasActive => active.HasValue;
    public void ClearActive() => active = null;
    public string LastSchedule { get; set; } = "";
    public string LastSuccess { get; set; } = "";
    long? successfulHistoryLimit;
    public long SuccessfulHistoryLimit { get => successfulHistoryLimit ?? default; set => successfulHistoryLimit = value; }
    public bool HasSuccessfulHistoryLimit => successfulHistoryLimit.HasValue;
    public void ClearSuccessfulHistoryLimit() => successfulHistoryLimit = null;
    long? failedHistoryLimit;
    public long FailedHistoryLimit { get => failedHistoryLimit ?? default; set => failedHistoryLimit = value; }
    public bool HasFailedHistoryLimit => failedHistoryLimit.HasValue;
    public void ClearFailedHistoryLimit() => failedHistoryLimit = null;

    public CronSummary Clone() => (CronSummary)MemberwiseClone();
}

public sealed class NodeSummary
{
    public string InternalIp { get; set; } = "";
    public string Kubelet { get; set; } = "";
    public string Runtime { get; set; } = "";
    public string Os { get; set; } = "";
    public string Architecture { get; set; } = "";
    bool? unschedulable;
    public bool Unschedulable { get => unschedulable ?? default; set => unschedulable = value; }
    public bool HasUnschedulable => unschedulable.HasValue;
    public void ClearUnschedulable() => unschedulable = null;
    public string AllocatableCpu { get; set; } = "";
    public string AllocatableMemory { get; set; } = "";
    public string AllocatablePods { get; set; } = "";

    public NodeSummary Clone() => (NodeSummary)MemberwiseClone();
}

public sealed class NetworkSummary
{
    public string ClusterIp { get; set; } = "";
    public string ExternalName { get; set; } = "";
    public string Affinity { get; set; } = "";
    public List<NetworkPort> Ports { get; private set; } = [];
    long? portCount;
    public long PortCount { get => portCount ?? default; set => portCount = value; }
    public bool HasPortCount => portCount.HasValue;
    public void ClearPortCount() => portCount = null;
    public string AddressType { get; set; } = "";
    long? endpoints;
    public long Endpoints { get => endpoints ?? default; set => endpoints = value; }
    public bool HasEndpoints => endpoints.HasValue;
    public void ClearEndpoints() => endpoints = null;
    public bool ReadinessKnown { get; set; }
    public string IngressClass { get; set; } = "";
    public List<IngressRoute> Routes { get; private set; } = [];
    long? tlsCount;
    public long TlsCount { get => tlsCount ?? default; set => tlsCount = value; }
    public bool HasTlsCount => tlsCount.HasValue;
    public void ClearTlsCount() => tlsCount = null;
    public List<string> Addresses { get; private set; } = [];
    long? ingressRules;
    public long IngressRules { get => ingressRules ?? default; set => ingressRules = value; }
    public bool HasIngressRules => ingressRules.HasValue;
    public void ClearIngressRules() => ingressRules = null;
    long? egressRules;
    public long EgressRules { get => egressRules ?? default; set => egressRules = value; }
    public bool HasEgressRules => egressRules.HasValue;
    public void ClearEgressRules() => egressRules = null;
    public List<string> PolicyTypes { get; private set; } = [];
    long? selectorTerms;
    public long SelectorTerms { get => selectorTerms ?? default; set => selectorTerms = value; }
    public bool HasSelectorTerms => selectorTerms.HasValue;
    public void ClearSelectorTerms() => selectorTerms = null;

    public NetworkSummary Clone()
    {
        var copy = (NetworkSummary)MemberwiseClone();
        copy.Ports = Ports.ConvertAll(item => item.Clone());
        copy.Routes = Routes.ConvertAll(item => item.Clone());
        copy.Addresses = [.. Addresses];
        copy.PolicyTypes = [.. PolicyTypes];
        return copy;
    }
}

public sealed class NetworkPort
{
    public string Protocol { get; set; } = "";
    public string Name { get; set; } = "";
    long? port;
    public long Port { get => port ?? default; set => port = value; }
    public bool HasPort => port.HasValue;
    public void ClearPort() => port = null;
    public string Target { get; set; } = "";
    long? nodePort;
    public long NodePort { get => nodePort ?? default; set => nodePort = value; }
    public bool HasNodePort => nodePort.HasValue;
    public void ClearNodePort() => nodePort = null;

    public NetworkPort Clone() => (NetworkPort)MemberwiseClone();
}

public sealed class IngressRoute
{
    public string Host { get; set; } = "";
    public string Service { get; set; } = "";
    public string Port { get; set; } = "";
    public string PathType { get; set; } = "";

    public IngressRoute Clone() => (IngressRoute)MemberwiseClone();
}

public sealed class StorageSummary
{
    public string StorageClass { get; set; } = "";
    public string Volume { get; set; } = "";
    public Reference? Claim { get; set; }
    public string Requested { get; set; } = "";
    public string Capacity { get; set; } = "";
    public List<string> AccessModes { get; private set; } = [];
    public string VolumeMode { get; set; } = "";
    public string ReclaimPolicy { get; set; } = "";
    public string Provisioner { get; set; } = "";
    public string BindingMode { get; set; } = "";
    bool? allowExpansion;
    public bool AllowExpansion { get => allowExpansion ?? default; set => allowExpansion = value; }
    public bool HasAllowExpansion => allowExpansion.HasValue;
    public void ClearAllowExpansion() => allowExpansion = null;

    public StorageSummary Clone()
    {
        var copy = (StorageSummary)MemberwiseClone();
        copy.Claim = Claim?.Clone();
        copy.AccessModes = [.. AccessModes];
        return copy;
    }
}

public sealed class AutoscalerSummary
{
    public Reference? Target { get; set; }
    long? current;
    public long Current { get => current ?? default; set => current = value; }
    public bool HasCurrent => current.HasValue;
    public void ClearCurrent() => current = null;
    long? minimum;
    public long Minimum { get => minimum ?? default; set => minimum = value; }
    public bool HasMinimum => minimum.HasValue;
    public void ClearMinimum() => minimum = null;
    long? maximum;
    public long Maximum { get => maximum ?? default; set => maximum = value; }
    public bool HasMaximum => maximum.HasValue;
    public void ClearMaximum() => maximum = null;
    long? currentCpuPercent;
    public long CurrentCpuPercent { get => currentCpuPercent ?? default; set => currentCpuPercent = value; }
    public bool HasCurrentCpuPercent => currentCpuPercent.HasValue;
    public void ClearCurrentCpuPercent() => currentCpuPercent = null;
    long? targetCpuPercent;
    public long TargetCpuPercent { get => targetCpuPercent ?? default; set => targetCpuPercent = value; }
    public bool HasTargetCpuPercent => targetCpuPercent.HasValue;
    public void ClearTargetCpuPercent() => targetCpuPercent = null;
    public string LastScale { get; set; } = "";

    public AutoscalerSummary Clone()
    {
        var copy = (AutoscalerSummary)MemberwiseClone();
        copy.Target = Target?.Clone();
        return copy;
    }
}

public sealed class Condition
{
    public string Type { get; set; } = "";
    public string Status { get; set; } = "";
    public string Reason { get; set; } = "";

    public Condition Clone() => (Condition)MemberwiseClone();
}

public sealed class Reply
{
    public State State { get; set; }
    public ReadOnlyMemory<byte> Fingerprint { get; set; }
    public List<Candidate> Candidates { get; private set; } = [];
    public List<Resource> Resources { get; private set; } = [];
    public List<Row> Rows { get; private set; } = [];
    public ReadOnlyMemory<byte> Log { get; set; }
    public bool Relisted { get; set; }
    public List<string> GroupVersions { get; private set; } = [];
    public ScalePlan? Plan { get; set; }
    public List<Choice> Choices { get; private set; } = [];
    public string Token { get; set; } = "";
    public string Address { get; set; } = "";
    public uint LocalPort { get; set; }
    int? replicas;
    public int Replicas { get => replicas ?? default; set => replicas = value; }
    public bool HasReplicas => replicas.HasValue;
    public void ClearReplicas() => replicas = null;
    public string Revision { get; set; } = "";
    public string Yaml { get; set; } = "";
    public bool ManifestEditable { get; set; }
    public string WatchId { get; set; } = "";
    public WatchBatch? Update { get; set; }
    public WorkloadPreview? WorkloadPreview { get; set; }
    public ManifestTarget? SubmittedTarget { get; set; }
    public string Diagnostic { get; set; } = "";
    public uint RetrySeconds { get; set; }
    public List<ApiGroup> ApiGroups { get; private set; } = [];

    public Reply Clone()
    {
        var copy = (Reply)MemberwiseClone();
        copy.Fingerprint = Fingerprint.ToArray();
        copy.Candidates = Candidates.ConvertAll(item => item.Clone());
        copy.Resources = Resources.ConvertAll(item => item.Clone());
        copy.Rows = Rows.ConvertAll(item => item.Clone());
        copy.Log = Log.ToArray();
        copy.GroupVersions = [.. GroupVersions];
        copy.Plan = Plan?.Clone();
        copy.Choices = Choices.ConvertAll(item => item.Clone());
        copy.Update = Update?.Clone();
        copy.WorkloadPreview = WorkloadPreview?.Clone();
        copy.SubmittedTarget = SubmittedTarget?.Clone();
        copy.ApiGroups = ApiGroups.ConvertAll(group => group with
        {
            Resources = group.Resources.Select(resource => resource with
            {
                Verbs = resource.Verbs.ToArray(), Subresources = resource.Subresources.ToArray()
            }).ToArray()
        });
        return copy;
    }

    public Reply CopyFull() => Clone();
}

public sealed class WatchBatch
{
    public string Token { get; set; } = "";
    public string WatchId { get; set; } = "";
    public string Cursor { get; set; } = "";
    public State State { get; set; }
    public List<ResourceChange> Changes { get; private set; } = [];
    public uint RetrySeconds { get; set; }
    public bool Reset { get; set; }
    public string Diagnostic { get; set; } = "";

    public WatchBatch Clone()
    {
        var copy = (WatchBatch)MemberwiseClone();
        copy.Changes = Changes.ConvertAll(item => item.Clone());
        return copy;
    }

    public WatchBatch CopyFull() => Clone();
}

public sealed class ResourceChange
{
    public Row Row { get; set; } = new();
    public bool Deleted { get; set; }

    public ResourceChange Clone()
    {
        var copy = (ResourceChange)MemberwiseClone();
        copy.Row = Row.Clone();
        return copy;
    }
}

public sealed class Choice
{
    public Reference Source { get; set; } = new();
    public uint Port { get; set; }
    public Reference Pod { get; set; } = new();
    public uint Remote { get; set; }
    public Reference? Evidence { get; set; }

    public Choice Clone()
    {
        var copy = (Choice)MemberwiseClone();
        copy.Source = Source.Clone();
        copy.Pod = Pod.Clone();
        copy.Evidence = Evidence?.Clone();
        return copy;
    }
}

public sealed class ScalePlan
{
    public Reference Target { get; set; } = new();
    public string Revision { get; set; } = "";
    public int Before { get; set; }
    public int Requested { get; set; }
    public int Server { get; set; }
    public string Token { get; set; } = "";
    public long ExpiresUnixMs { get; set; }

    public ScalePlan Clone()
    {
        var copy = (ScalePlan)MemberwiseClone();
        copy.Target = Target.Clone();
        return copy;
    }
}

public sealed class Sample
{
    public string Container { get; set; } = "";
    public string Timestamp { get; set; } = "";
    public string Window { get; set; } = "";
    long? cpuNanos;
    public long CpuNanos { get => cpuNanos ?? default; set => cpuNanos = value; }
    public bool HasCpuNanos => cpuNanos.HasValue;
    public void ClearCpuNanos() => cpuNanos = null;
    long? memoryBytes;
    public long MemoryBytes { get => memoryBytes ?? default; set => memoryBytes = value; }
    public bool HasMemoryBytes => memoryBytes.HasValue;
    public void ClearMemoryBytes() => memoryBytes = null;

    public Sample Clone() => (Sample)MemberwiseClone();
}

public sealed class LogAttempt
{
    public bool Init { get; set; }
    long? restarts;
    public long Restarts { get => restarts ?? default; set => restarts = value; }
    public bool HasRestarts => restarts.HasValue;
    public void ClearRestarts() => restarts = null;
    public string RuntimeId { get; set; } = "";
    public string LastRuntimeId { get; set; } = "";

    public LogAttempt Clone() => (LogAttempt)MemberwiseClone();
}
