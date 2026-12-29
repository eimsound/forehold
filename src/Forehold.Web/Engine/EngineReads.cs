using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Forehold.Application;
using Forehold.Diagnostics;
using Forehold.Runtime;

namespace Forehold.Desktop;

internal sealed partial class EngineSession : IEngineInventoryReads
{
    static WorkspaceJson Json => WorkspaceJson.Default;
    Instance Source(string id) => new(Lease.ProfileId.ToString(), Lease.Generation, id, id);

    Task<T> Read<T>(string route, JsonTypeInfo<T> type, CancellationToken token, JsonObject? request = null)
        where T : class => Run(route, async ct =>
            (await Post(route, request ?? new(), ct))["data"].Deserialize(type) ?? throw new InvalidDataException(), token);

    readonly SharedContainerList containers = new(lease);

    public Task<ImmutableArray<EngineRow>> ListAsync(CancellationToken token) =>
        containers.ListAsync(Containers, token);

    async Task<ImmutableArray<EngineRow>> Containers(CancellationToken token)
    {
        var revision = ResetAttempt();
        var items = await Read("containers", Json.ContainerItemArray, token);
        var rows = ImmutableArray.CreateBuilder<EngineRow>(items.Length);
        var running = CanFollow || CanExec ? new HashSet<string>() : null;
        foreach (var item in items)
        {
            token.ThrowIfCancellationRequested();
            rows.Add(item.ToRow(Source(item.Id)));
            if (running != null && item.State == "running")
                running.Add(item.Id);
        }
        lock (streamGate)
            if (revision == selectionRevision) streamRows = running;
        return rows.MoveToImmutable();
    }

    public async Task<ImmutableDictionary<string, ImageInfo>> ImagesAsync(CancellationToken token) =>
        (await Read("images", Json.ImageInfoArray, token)).ToImmutableDictionary(i => i.Id);
    public async Task<ImmutableDictionary<string, VolumeInfo>> VolumesAsync(CancellationToken token) =>
        (await Read("volumes", Json.VolumeInfoArray, token)).ToImmutableDictionary(v => v.Name);
    public async Task<ImmutableDictionary<string, NetworkInfo>> NetworksAsync(CancellationToken token) =>
        (await Read("networks", Json.NetworkInfoArray, token)).ToImmutableDictionary(n => n.Id);
    public async Task<ImmutableDictionary<string, PodInfo>> PodsAsync(CancellationToken token) =>
        (await Read("pods", Json.PodInfoArray, token)).ToImmutableDictionary(p => p.Id);

    public async Task<Overview> OverviewAsync(Instance source, CancellationToken token)
    {
        if (source != Source(source.WorkloadId)) throw new InvalidOperationException();
        var revision = ResetAttempt(keepRows: true);
        var overview = await Read("overview", Json.Overview, token, new() { ["id"] = source.WorkloadId });
        var evidence = overview.Evidence;
        if (source.WorkloadId != evidence.Source.WorkloadId) throw new InvalidDataException();
        // Preserve the desktop's profile scope across browser reconnects.
        var result = overview with
        {
            ExposedPorts = overview.ExposedPorts.IsDefault ? [] : overview.ExposedPorts,
            Evidence = evidence with
            {
                Source = new(source.Profile, source.Generation, source.WorkloadId, evidence.Source.ContainerInstanceId),
                Ports = evidence.Ports?.Select(p => p with { HostScope = source.Profile }).ToImmutableHashSet(),
                Mounts = evidence.Mounts?.Select(m => m with { HostScope = source.Profile }).ToImmutableHashSet()
            }
        };
        if (overview.State == "running" && evidence.Source.Generation.ToString() == session)
        {
            lock (streamGate)
                if (revision == selectionRevision && streamRows?.Contains(source.WorkloadId) == true)
                    pinned = new(result.Evidence.Source);
        }
        return result;
    }

    JsonObject Attempt(Instance source)
    {
        if (source.Profile != Lease.ProfileId.ToString() || source.Generation != Lease.Generation ||
            !source.ContainerInstanceId.StartsWith(source.WorkloadId + "/", StringComparison.Ordinal))
            throw new InvalidOperationException();
        return new() { ["attempt"] = source.ContainerInstanceId };
    }

    public Task<Forehold.Runtime.Metrics> MetricsAsync(Instance source, CancellationToken token) =>
        Read("metrics", Json.Metrics, token, Attempt(source));

    public async Task<ImmutableArray<LogEntry>> LogsAsync(Instance source, CancellationToken token)
    {
        var entries = await Read("logs", Json.LogEntryArray, token, Attempt(source));
        return [.. entries.Select(e => e with
        {
            Source = source
        })];
    }
}
