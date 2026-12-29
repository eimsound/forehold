using System.Collections.Immutable;
using Forehold.Connections;
using Forehold.Hosting;
using Forehold.Runtime;

namespace Forehold.Application;

public interface IEngineInventoryReads
{
    Task<ImmutableArray<EngineRow>> ListAsync(CancellationToken token);
    Task<ImmutableDictionary<string, ImageInfo>> ImagesAsync(CancellationToken token);
    Task<ImmutableDictionary<string, NetworkInfo>> NetworksAsync(CancellationToken token);
    Task<ImmutableDictionary<string, VolumeInfo>> VolumesAsync(CancellationToken token);
    Task<ImmutableDictionary<string, PodInfo>> PodsAsync(CancellationToken token);
}

public sealed class SharedContainerList(SessionLease lease)
{
    // Start the host read outside SharedReads' lock. Only the last subscriber
    // leaving or the lease expiring should cancel the underlying operation.
    sealed class Pending : IDisposable
    {
        readonly CancellationTokenSource stop = new();
        readonly Lazy<Task<ImmutableArray<EngineRow>>> pending;
        public Pending(Func<CancellationToken, Task<ImmutableArray<EngineRow>>> read) =>
            pending = new(() => read(stop.Token));
        public Task<ImmutableArray<EngineRow>> Task => pending.Value;
        public void Dispose() => _ = stop.CancelAsync();
    }

    readonly SharedReads<string, Pending> lists = new();

    public async Task<ImmutableArray<EngineRow>> ListAsync(
        Func<CancellationToken, Task<ImmutableArray<EngineRow>>> read, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var sub = lists.Acquire(lease, "containers", _ => new(read));
        var result = await sub.Value.Task.WaitAsync(token);
        lease.ThrowIfExpired();
        return result;
    }
}
