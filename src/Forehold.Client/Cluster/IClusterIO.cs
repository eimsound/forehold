using Forehold.Application;
using Forehold.Clusters;
using Forehold.Connections;

namespace Forehold.Desktop.Cluster;

// No view cancellation token crosses this boundary. Application owns timeouts and revocation.
public interface IClusterIO
{
    SessionLease Lease { get; }
    Task<Reply> ReadAsync(Request request);
    Task<Reply> ReadRelatedAsync(Request request) => ReadAsync(request);
    Task<(State State, Diagnostics.LogEntry? Entry)> LogsAsync(PodSnapshot snapshot, bool previous);
    Task<Reply> PreviewAsync(Reference source, int replicas);
    Task<Reply> ConfirmAsync(string ticket, bool zero);
    Task<Reply> ResolveAsync(Reference source, uint port);
    Task<Reply> StartAsync(Choice choice, uint local);
    Task<Reply> StopAsync(string ticket);

    Task<Reply> PreviewScaleAsync(ManifestTarget target, int replicas) =>
        PreviewAsync(new() { Kind = target.Kind, Namespace = target.Namespace, Name = target.Name, Uid = target.Uid }, replicas);
    Task<Reply> StartAsync(Choice choice, string address, uint local) =>
        address == "127.0.0.1" ? StartAsync(choice, local) : throw new NotSupportedException();
    Task<Reply> RelatedAsync(Request collection, Reference parent) => throw new NotSupportedException();
    Task<Reply> EvictPodAsync(Reference pod) => throw new NotSupportedException();
    Task<Reply> RolloutAsync(ManifestTarget target, Rollout action, string? template) => throw new NotSupportedException();
    Task<IReadOnlyList<Clusters.PodLog>> AggregateLogsAsync(string ns, string container, LogOptions options,
        string labelSelector, string ownerUid) => throw new NotSupportedException();
}
