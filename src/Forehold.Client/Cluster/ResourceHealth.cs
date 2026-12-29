namespace Forehold.Desktop.Cluster;

public sealed partial class ResourceItem
{
    public bool HasIssue { get; }
    public string Status { get; }

    internal string? Condition(string type)
    {
        for (int i = 0; i < Data.Conditions.Count; i++)
            if (Data.Conditions[i].Type == type) return Data.Conditions[i].Status;
        return null;
    }

    static bool ContainerFailure(string? reason) => reason is
        "CrashLoopBackOff" or "ImagePullBackOff" or "ErrImagePull" or "ErrImageNeverPull" or
        "InvalidImageName" or "CreateContainerConfigError" or "CreateContainerError" or
        "RunContainerError" or "ContainerCannotRun" or "StartError" or "OOMKilled" or "Error" or
        "ContainerStatusUnknown" or "RegistryUnavailable" or "ImageInspectError";

    string ProjectStatus() => Type.Projection switch
    {
        Projection.Pod when Phase != "Succeeded" && ContainerFailure(ContainerReason) => ContainerReason!,
        Projection.Node => Condition("Ready") switch
        {
            "True" => "Ready", "False" => "NotReady", "Unknown" => "Unknown", _ => Phase
        },
        Projection.Job when Condition("Failed") == "True" || Condition("FailureTarget") == "True" => "Failed",
        Projection.Job when Condition("Complete") == "True" || Data.Job?.CompletionTime.Length > 0 => "Complete",
        Projection.Job when Condition("Suspended") == "True" || Data.Job is { HasSuspend: true, Suspend: true } => "Suspended",
        Projection.Job when Data.Job is { HasActive: true, Active: > 0 } => "Running",
        _ => Phase
    };

    // Count each row at most once. Omitted fields and historical failures
    // (a previous exit, a retry on a completed Job) do not imply current trouble.
    bool CheckIssue() => Type.Projection switch
    {
        Projection.Pod => Phase != "Succeeded" && (Phase is "Failed" or "Unknown" ||
            ContainerFailure(ContainerReason) || ContainerFailure(Reason) || Reason is "Evicted" or "NodeLost" ||
            Condition("PodScheduled") == "False" || Phase == "Running" &&
            (Condition("Ready") is "False" or "Unknown" || ReadyContainers < RegularContainers)),
        Projection.Replicas or Projection.StatefulSet or Projection.DaemonSet =>
            Ready < Desired || Available < Desired || Data.Workload is { HasMisscheduled: true, Misscheduled: > 0 }
            or { HasUnavailable: true, Unavailable: > 0 } || Condition("ReplicaFailure") == "True" ||
            Condition("Available") == "False" || Condition("Progressing") == "False",
        Projection.Job => Status == "Failed" || Status is not ("Complete" or "Suspended") &&
            Data.Job is { HasFailed: true, Failed: > 0 },
        Projection.Node => Status is "NotReady" or "Unknown" || Condition("MemoryPressure") == "True" ||
            Condition("DiskPressure") == "True" || Condition("PIDPressure") == "True" || Condition("NetworkUnavailable") == "True",
        Projection.Namespace => Data.Conditions.Any(c => c.Status == "True" && c.Type is
            "NamespaceDeletionDiscoveryFailure" or "NamespaceDeletionGroupVersionParsingFailure" or
            "NamespaceDeletionContentFailure" or "NamespaceContentRemaining" or "NamespaceFinalizersRemaining"),
        Projection.Event => Phase == "Warning",
        Projection.EndpointSlice => ReadyEndpoints < EndpointCount,
        Projection.Claim => Phase is "Lost" or "Pending" or "Failed" ||
            Condition("ControllerResizeError") == "True" || Condition("NodeResizeError") == "True",
        Projection.Volume => Phase == "Failed",
        Projection.Autoscaler => Condition("ScalingActive") == "False" || Condition("AbleToScale") == "False",
        _ => false
    };
}
