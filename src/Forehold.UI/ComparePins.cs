using System.Runtime.CompilerServices;
using Forehold.Application;
using Forehold.Connections;
using Forehold.Desktop.Cluster;
using Forehold.Diagnostics;
using Container = Forehold.Clusters.Container;

namespace Forehold.Desktop;

// Keep the selected observation without retaining the full inspect document.
internal sealed record ComparePin(Evidence Evidence, DateTimeOffset Pinned, string Name,
    long? Restarts, string? Namespace = null, string? Container = null, bool Init = false,
    string? Node = null, string? ImageId = null, DateTimeOffset? Observed = null, string? Excerpt = null)
{
    internal Instance Source => Evidence.Source;
    internal bool Pod => Container != null;
    internal string? Host => Pod ? string.IsNullOrEmpty(Node) ? null : $"{Source.Profile}/node/{Node}" : Source.Profile;

    internal bool Matches(ResourceItem item) => Namespace == item.Namespace && Name == item.Name;
    internal bool Replaced(ResourceItem item) => item.Uid != Source.WorkloadId ||
        !item.Data.Containers.Any(c => c.Name == Container && c.Init == Init &&
            (c.HasRestarts ? c.Restarts : (long?)null) == Restarts &&
            (c.RuntimeId.Length > 0 ? c.RuntimeId : $"{c.Name}/{Restarts}") == Source.ContainerInstanceId);

    internal static bool HasAttempt(Container c) => c.Name.Length > 0 &&
        (c.HasRestarts ? c.Restarts >= 0 : !string.IsNullOrWhiteSpace(c.RuntimeId));

    internal static ComparePin? FromPod(ResourceItem item, Container c, SessionLease lease,
        DateTimeOffset observed, DateTimeOffset pinned)
    {
        if (item.Type.Projection != Projection.Pod || string.IsNullOrWhiteSpace(item.Uid) ||
            !item.Data.Containers.Any(x => ReferenceEquals(x, c)) ||
            !HasAttempt(c) ||
            c.HostPorts.Any(p => p.Published is < 1 or > 65535 || p.Target is < 1 or > 65535)) return null;
        var pod = ClusterSession.ProjectPod(item.Data, c, lease);
        var evidence = Observation(pod.Overview.Evidence);
        if (evidence == null) return null;
        return new(evidence, pinned, pod.Name, pod.Overview.Restarts,
            pod.Namespace, pod.Container, pod.Init, item.Node, pod.ImageId, observed);
    }

    internal static ComparePin? FromEngine(Evidence current, DateTimeOffset pinned)
    {
        var e = Observation(current);
        if (e == null || !e.Source.ContainerInstanceId.StartsWith(e.Source.WorkloadId + "/", StringComparison.Ordinal))
            return null;
        return new(e, pinned, e.Source.WorkloadId, null);
    }

    static Evidence? Observation(Evidence e)
    {
        if (e.Source.ContainerInstanceId.Length > 2048 || e.Source.ContainerInstanceId.Any(char.IsWhiteSpace) ||
            e.Source.ContainerInstanceId.Any(char.IsControl) ||
            e.Source.ContainerInstanceId.Contains('@') || e.Source.ContainerInstanceId.Contains('=')) return null;
        return e with { RawJson = null, RawJsonState = EvidenceState.Unread };
    }
}

// Like the mounted Shells, the pair and its signal are confined to the UI thread.
// Check tokens even before the queued revocation callback has run.
internal sealed class ComparePins
{
    static readonly ConditionalWeakTable<DesktopFiles, ComparePins> Boards = new();
    internal static ComparePins For(DesktopFiles files) => Boards.GetValue(files, static _ => new());

    sealed class Slot(ComparePin pin, CancellationToken lease, CancellationToken mounted)
    {
        internal readonly ComparePin Pin = pin;
        internal bool Active => !lease.IsCancellationRequested && !mounted.IsCancellationRequested;
        internal CancellationTokenRegistration Revoked, Closed;
    }

    readonly Slot?[] slots = new Slot?[2];
    readonly Signal<int> version = new(0);
    internal ComparePin? this[int index]
    {
        get
        {
            _ = version.Value;
            return slots[index] is { Active: true } slot ? slot.Pin : null;
        }
    }

    internal void Set(int index, ComparePin pin, SessionLease lease, CancellationToken mounted, AppWindow window)
    {
        if (pin.Source.Profile != lease.ProfileId.ToString() || pin.Source.Generation != lease.Generation ||
            lease.Lifetime.IsCancellationRequested || mounted.IsCancellationRequested) return;
        Clear(index);
        var slot = slots[index] = new(pin, lease.Lifetime, mounted);
        void Expire() => window.Post(() => { if (slots[index] == slot) Clear(index); });
        slot.Revoked = lease.Lifetime.Register(Expire);
        slot.Closed = mounted.Register(Expire);
        version.Value = version.Peek() + 1;
    }

    internal void Clear(int index)
    {
        if (slots[index] is not { } slot) return;
        slot.Revoked.Unregister();
        slot.Closed.Unregister();
        slots[index] = null;
        version.Value = version.Peek() + 1;
    }

    internal void Remove(Guid generation, Func<ComparePin, bool> invalid)
    {
        for (int i = 0; i < slots.Length; i++)
            if (slots[i] is { Pin: var pin } && pin.Source.Generation == generation && invalid(pin)) Clear(i);
    }
}
