using Forehold.Clusters;

namespace Forehold.Desktop.Cluster;

// Keep small facts from retired lists. Neither ResourceItem nor Observation can be
// retained here, since their data or currentness checks can keep whole pages alive.
internal sealed record OverviewIssue(ObjectIdentity Id, string Phase, string Reason, string Subject,
    long? Ready, long? Desired, long? Updated, long? Available, long? Count, long? Exit, bool Behind,
    long? Misscheduled, long? Unavailable, long? Failed);

internal sealed record OverviewSummary(object Stamp, int Total, int Ready, int Unknown, int Issues, OverviewIssue[] Examples)
{
    internal const int Limit = 128;

    internal static OverviewSummary Project(ResourcePage page, string scope, CancellationToken token)
    {
        int total = 0, ready = 0, unknown = 0, issues = 0;
        List<OverviewIssue> examples = [];
        foreach (var row in page.Items)
        {
            token.ThrowIfCancellationRequested();
            if (row.Namespace != scope) continue;
            total++;
            if (row.Type.Projection == Projection.Replicas)
            {
                if (row.Ready == null || row.Desired == null) unknown++;
                else if (row.Ready >= row.Desired) ready++;
            }
            if (!row.HasIssue) continue;
            issues++;
            if (examples.Count >= Limit) continue;
            var pod = row.Type.Projection == Projection.Pod;
            var container = pod && row.ContainerReason is { } reason
                ? row.Data.Containers.FirstOrDefault(c => c.Reason == reason) : null;
            var subject = row.Data.Involved is { } target ? $"{target.Kind} {target.Name}" : "";
            examples.Add(new(new(row.Type.Kind, row.Namespace, row.Name, row.Uid),
                pod ? row.Phase : row.Status, IssueReason(row), subject,
                pod ? row.ReadyContainers : row.Ready, pod ? row.RegularContainers : row.Desired,
                row.Updated, row.Available, pod ? row.Restarts : row.EventCount,
                container?.HasLastExitCode == true ? container.LastExitCode : null, row.ObservedGeneration < row.Generation,
                row.Data.Workload is { HasMisscheduled: true } m ? m.Misscheduled : null,
                row.Data.Workload is { HasUnavailable: true } u ? u.Unavailable : null,
                row.Data.Job is { HasFailed: true } j ? j.Failed : null));
        }
        return new(page.Stamp, total, ready, unknown, issues, [.. examples]);
    }

    static string IssueReason(ResourceItem row)
    {
        if (row.ContainerReason == row.Status) return row.Status;
        if (row.Reason != "") return row.Reason;
        foreach (var c in row.Data.Conditions)
        {
            if ((c.Type, c.Status) is
                ("Ready", "False" or "Unknown") or
                ("Available" or "Progressing" or "PodScheduled" or "ScalingActive" or "AbleToScale", "False") or
                ("Failed" or "FailureTarget" or "ReplicaFailure", "True"))
                return c.Reason != "" ? c.Reason : $"{c.Type}={c.Status}";
        }
        return row.ContainerReason ?? "";
    }
}

internal sealed record OverviewReading(State? State, DateTimeOffset Attempt, DateTimeOffset? Success,
    OverviewSummary? Summary, Func<bool> Expired);

public sealed partial class ClusterBrowser
{
    internal Observation<ResourcePage>? OverviewNamespaces
    {
        get { lock (Gate) return NamespacePage.Latest; }
    }

    internal Func<bool> OverviewExpiry(Observation<ResourcePage> source)
    {
        var remaining = source.AttemptedAt + source.MaxAge - clock.GetUtcNow();
        var start = clock.GetTimestamp();
        if (source.IsStale) return static () => true;
        var stamp = source.Value?.Stamp;
        return () => stamp?.Changed == true || clock.GetElapsedTime(start) >= remaining;
    }
}
