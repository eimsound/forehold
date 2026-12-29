using Forehold.Application;
using Forehold.Clusters;

namespace Forehold.Desktop.Cluster;

internal delegate Task<(State State, PodConnection? Stream)> StartPod(bool confirmed, CancellationToken lifetime);

internal interface IPodStreamIO
{
    Task<(State, StartPod?)> PreparePodAsync(PodSnapshot pod, string revision, PodShell? shell,
        int columns, int rows, Func<string, string>? redact, CancellationToken token);

    Task<(State, StartPod?)> PrepareCommandAsync(PodSnapshot pod, string revision, string[] command, bool terminal,
        int columns, int rows, CancellationToken token) => Task.FromResult<(State, StartPod?)>((State.Unsupported, null));
}

public sealed class PodReview
{
    public PodSnapshot Target { get; }
    public PodShell? Shell { get; }
    public IReadOnlyList<string>? Command { get; internal init; }
    public bool Terminal => Shell != null || Command != null && Columns > 0;
    public int Columns { get; }
    public int Rows { get; }
    StartPod? start;

    internal PodReview(PodSnapshot target, PodShell? shell, int columns, int rows, StartPod start) =>
        (Target, Shell, Columns, Rows, this.start) = (target, shell, columns, rows, start);

    public Task<(State State, PodConnection? Stream)> StartAsync(bool confirmed, CancellationToken lifetime = default) =>
        Interlocked.Exchange(ref start, null)?.Invoke(confirmed, lifetime) ??
            Task.FromResult<(State, PodConnection?)>((State.Expired, null));
}

public sealed partial class ClusterBrowser
{
    public PodStreamPolicy? Streams { get; internal init; }

    internal static bool ValidStreams(PodStreamPolicy policy) =>
        (policy.Follow || policy.Exec) && ValidNamespace(policy.Namespace);

    public Task<(State State, PodReview? Review)> PrepareFollowAsync(ResourceItem pod, string container,
        CancellationToken token = default) => PreparePod(pod, container, null, 0, 0, token);

    public Task<(State State, PodReview? Review)> PrepareTerminalAsync(ResourceItem pod, string container,
        PodShell shell, int columns, int rows, CancellationToken token = default)
    {
        if (shell is not (PodShell.Sh or PodShell.Bash) || columns is < 1 or > 512 || rows is < 1 or > 256)
            throw new ArgumentOutOfRangeException();
        return PreparePod(pod, container, shell, columns, rows, token);
    }

    public Task<(State State, PodReview? Review)> PrepareTerminalAsync(ResourceItem pod, string container,
        string[] command, int columns, int rows, CancellationToken token = default)
    {
        if (columns is < 1 or > 512 || rows is < 1 or > 256) throw new ArgumentOutOfRangeException();
        return PreparePod(pod, container, null, columns, rows, token, command.ToArray());
    }

    public Task<(State State, PodReview? Review)> PrepareExecAsync(ResourceItem pod, string container,
        string[] command, CancellationToken token = default) =>
        PreparePod(pod, container, null, 0, 0, token, command.ToArray());

    async Task<(State State, PodReview? Review)> PreparePod(ResourceItem row, string container,
        PodShell? shell, int columns, int rows, CancellationToken token, string[]? command = null)
    {
        var ticket = new object();
        ResourceView view;
        PodSnapshot pod;
        IPodStreamIO adapter;
        lock (Gate)
        {
            Check();
            token.ThrowIfCancellationRequested();
            if (!Direct && (command != null || Streams == null || Streams.Namespace != row.Namespace ||
                (shell == null ? !Streams.Follow || redact == null : !Streams.Exec || Lease.ReadOnly)))
                throw new UnauthorizedAccessException();
            if (io is not IPodStreamIO peer || active == null || !active.FreshManifestRow(row) ||
                row.Type is not { Projection: Projection.Pod, Kind: "Pod", Namespaced: true } ||
                row.Phase != "Running" || string.IsNullOrWhiteSpace(row.Revision))
                return (State.Expired, null);
            var matches = row.Data.Containers.Where(x => x.Name == container).Take(2).ToArray();
            if (matches.Length != 1 || matches[0] is not { Init: false, HasRestarts: true } c ||
                c.Restarts is < 0 or > int.MaxValue || c.RuntimeId.Length == 0 || string.IsNullOrWhiteSpace(row.Uid))
                return (State.Invalid, null);
            pod = ClusterSession.ProjectPod(row.Data, c, Lease);
            adapter = peer;
            AcquireCommand();
            view = active;
            view.PendingAction = ticket;
        }

        bool Current() => view.PendingAction == ticket && view.FreshManifestRow(row);
        void Observe(State state)
        {
            if (state == State.Unauthorized) unauthorized = true;
            if (view.PendingAction == ticket) view.ActionReviewed(state);
        }
        try
        {
            var (state, start) = await (command == null
                ? adapter.PreparePodAsync(pod, row.Revision, shell, columns, rows, redact, token)
                : adapter.PrepareCommandAsync(pod, row.Revision, command.ToArray(), columns > 0, columns, rows, token))
                .ConfigureAwait(false);
            lock (Gate)
            {
                Observe(state);
                if (state != State.Ok || start == null) return (state, null);
                if (!Current()) return (State.Expired, null);
                return (State.Ok, new PodReview(pod, shell, columns, rows, Confirm) { Command = command?.AsReadOnly() });
            }

            async Task<(State, PodConnection?)> Confirm(bool confirmed, CancellationToken lifetime)
            {
                lock (Gate)
                {
                    if (!Current()) return (State.Expired, null);
                    AcquireCommand();
                }
                try
                {
                    var result = await start(confirmed, lifetime).ConfigureAwait(false);
                    lock (Gate)
                    {
                        Observe(result.State);
                        if (result.Stream == null || (view.PendingAction == ticket && view.IsCurrent &&
                            !lifetime.IsCancellationRequested)) return result;
                    }
                    await result.Stream.DisposeAsync().ConfigureAwait(false);
                    return (State.Expired, null);
                }
                finally
                {
                    lock (Gate) if (view.PendingAction == ticket) view.PendingAction = null;
                    wire.Release();
                }
            }
        }
        finally { wire.Release(); }
    }
}

/// <summary>One reader. Writes and resizes may overlap and are serialized in order.</summary>
public abstract class PodConnection : IAsyncDisposable
{
    readonly SemaphoreSlim input = new(1);
    readonly Lazy<Task> closing;
    readonly CancellationTokenSource stop;
    int reading;
    public bool Terminal { get; }
    public int? ExitCode { get; private set; }

    private protected PodConnection(bool terminal, CancellationTokenSource stop)
    {
        (Terminal, this.stop) = (terminal, stop);
        closing = new(async () =>
        {
            try { await stop.CancelAsync().ConfigureAwait(false); }
            finally
            {
                try { await CloseAsync().ConfigureAwait(false); }
                finally { stop.Dispose(); }
            }
        });
    }

    private protected abstract ValueTask<(int Count, int? ExitCode)> Receive(Memory<byte> buffer, CancellationToken token);
    private protected abstract ValueTask Send(ReadOnlyMemory<byte> data, int columns, int rows, CancellationToken token);
    private protected abstract ValueTask CloseAsync();

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
    {
        if (buffer.IsEmpty) throw new ArgumentException(nameof(buffer));
        if (Interlocked.Exchange(ref reading, 1) != 0) throw new InvalidOperationException();
        try
        {
            using var op = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, token);
            op.Token.ThrowIfCancellationRequested();
            var read = await Receive(buffer, op.Token).ConfigureAwait(false);
            op.Token.ThrowIfCancellationRequested();
            if (read.Count == 0) ExitCode = read.ExitCode;
            return read.Count;
        }
        catch
        {
            // Never resume after a decoding error or a partially consumed frame.
            await DisposeAsync().ConfigureAwait(false);
            throw;
        }
        finally { Volatile.Write(ref reading, 0); }
    }

    public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken token = default) =>
        Input(data, 0, 0, token);

    public ValueTask ResizeAsync(int columns, int rows, CancellationToken token = default)
    {
        if (columns is < 1 or > 512 || rows is < 1 or > 256) throw new ArgumentOutOfRangeException();
        return Input(default, columns, rows, token);
    }

    async ValueTask Input(ReadOnlyMemory<byte> data, int columns, int rows, CancellationToken token)
    {
        if (!Terminal) throw new UnauthorizedAccessException();
        using var op = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, token);
        await input.WaitAsync(op.Token).ConfigureAwait(false);
        try
        {
            if (columns != 0 || !data.IsEmpty) await Send(data, columns, rows, op.Token).ConfigureAwait(false);
        }
        finally { input.Release(); }
    }

    public ValueTask DisposeAsync() => new(closing.Value);
}
