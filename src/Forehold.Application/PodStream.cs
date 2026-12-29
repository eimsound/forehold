using System.Threading.Channels;
using Forehold.Clusters;
using Forehold.Connections;
using Forehold.Hosting;

namespace Forehold.Application;

public readonly record struct PodStreamResult(State State, int? ExitCode);

/// <summary>One owner, one reader, one concurrent writer. Dispose to disconnect.</summary>
public sealed class PodStream : IAsyncDisposable
{
    readonly SessionLease lease;
    readonly CancellationTokenSource stop = new();
    readonly TaskCompletionSource<State> opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly Channel<ReadOnlyMemory<byte>> output = Channel.CreateBounded<ReadOnlyMemory<byte>>(1);
    readonly Lock gate = new();
    ReadOnlyMemory<byte> pending;
    PodStreamClient? client;
    int reading, writing;
    volatile State stopState = State.Stopped;
    public bool Terminal { get; }
    public Task<PodStreamResult> Completion { get; private set; } = null!;

    readonly IReadOnlyList<string>? command;
    int remainingInput = 1024 * 1024;
    int remainingWrites = 65535;

    internal PodStream(SessionLease lease, bool terminal, IReadOnlyList<string>? command) =>
        (this.lease, Terminal, this.command) = (lease, terminal, command);

    internal async Task<State> StartAsync(Connection connection, PodStreamOpen request, CancellationToken token)
    {
        var owner = connection.Streams!;
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var admission = owner.Enter(lease, finished);
        if (admission != State.Ok) return admission;
        Completion = RunAsync(connection, owner, finished, request, token);
        var state = await opened.Task.ConfigureAwait(false);
        if (state != State.Ok) await Completion.ConfigureAwait(false);
        lease.ThrowIfExpired();
        token.ThrowIfCancellationRequested();
        return state;
    }

    async Task<PodStreamResult> RunAsync(Connection connection, PodStreamOwner owner, TaskCompletionSource finished,
        PodStreamOpen request, CancellationToken token)
    {
        PodStreamResult result = new(State.Interrupted, null);
        TaskRegistry.Operation? op = null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            var mode = command == null ? request.Mode.ToString() : Terminal ? "Terminal" : "Exec";
            op = connection.Tasks.Start(lease, $"pod {mode} {request.Namespace}/{request.Name} {request.Uid} {request.Container}");
            using var life = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, token, op.Token, timeout.Token);
            var ct = life.Token;
            using var transport = client = owner.Open(command, Terminal);
            var state = await transport.OpenAsync(request, ct).ConfigureAwait(false);
            if (state != State.Ok) result = new(state, null);
            else
            {
                ct.ThrowIfCancellationRequested();
                lease.ThrowIfExpired();
                timeout.CancelAfter(TimeSpan.FromMinutes(15));
                opened.SetResult(State.Ok);
                while (true)
                {
                    var frame = await transport.ReadAsync(ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    lease.ThrowIfExpired();
                    if (frame.End != State.Unset)
                    {
                        result = new(frame.End, frame.HasExitCode ? frame.ExitCode : null);
                        break;
                    }
                    await output.Writer.WriteAsync(frame.Data, ct).ConfigureAwait(false);
                }
            }
        }
        catch
        {
            result = new(timeout.IsCancellationRequested ? State.Expired :
                lease.Lifetime.IsCancellationRequested || token.IsCancellationRequested ||
                op?.Token.IsCancellationRequested == true ? State.Stopped :
                stop.IsCancellationRequested ? stopState : State.Interrupted, null);
        }
        finally
        {
            if (result.State != State.Ok) Discard();
            output.Writer.TryComplete();
            op?.Complete(result.State switch
            {
                State.Ok => Outcome.Confirmed,
                State.Stopped => Outcome.Canceled,
                State.Interrupted or State.Unavailable or State.Expired => Outcome.Unknown,
                _ => Outcome.Rejected
            });
            owner.Leave(finished, result.State);
            opened.TrySetResult(result.State);
        }
        return result;
    }

    void Discard()
    {
        lock (gate)
        {
            pending = default;
            while (output.Reader.TryRead(out _)) { }
        }
    }

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
    {
        if (Interlocked.Exchange(ref reading, 1) != 0) throw new InvalidOperationException();
        try
        {
            if (buffer.IsEmpty) return 0;
            do
            {
                lock (gate)
                {
                    lease.ThrowIfExpired();
                    token.ThrowIfCancellationRequested();
                    stop.Token.ThrowIfCancellationRequested();
                    if (!pending.IsEmpty || output.Reader.TryRead(out pending))
                    {
                        int n = Math.Min(buffer.Length, pending.Length);
                        pending[..n].CopyTo(buffer);
                        pending = n == pending.Length ? default : pending[n..];
                        return n;
                    }
                }
            } while (await output.Reader.WaitToReadAsync(token).ConfigureAwait(false));
            lease.ThrowIfExpired();
            return 0;
        }
        finally { Volatile.Write(ref reading, 0); }
    }

    public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken token = default) =>
        SendAsync(data, null, token);

    public ValueTask ResizeAsync(int columns, int rows, CancellationToken token = default) =>
        SendAsync(default, PodStreamClient.Size(columns, rows), token);

    async ValueTask SendAsync(ReadOnlyMemory<byte> data, PodStreamSize? size, CancellationToken token)
    {
        if (!Terminal) throw new UnauthorizedAccessException();
        lease.ThrowIfExpired();
        token.ThrowIfCancellationRequested();
        stop.Token.ThrowIfCancellationRequested();
        if (Completion.IsCompleted || Interlocked.Exchange(ref writing, 1) != 0) throw new InvalidOperationException();
        try
        {
            if (size == null && data.IsEmpty) return;
            using var abort = token.Register(stop.Cancel);
            int frames = Math.Max(1, (int)((data.Length + (long)PodStreamClient.Chunk - 1) / PodStreamClient.Chunk));
            if (data.Length > remainingInput || frames > remainingWrites) throw new PodStreamInputLimitException();
            remainingWrites -= frames;
            remainingInput -= data.Length;
            do
            {
                stop.Token.ThrowIfCancellationRequested();
                lease.ThrowIfExpired();
                int n = Math.Min(PodStreamClient.Chunk, data.Length);
                await client!.WriteAsync(data[..n], size, stop.Token).ConfigureAwait(false);
                data = data[n..];
            } while (!data.IsEmpty);
        }
        catch (PodStreamInputLimitException)
        {
            stopState = State.Limit;
            stop.Cancel();
            throw new IOException("Terminal input limit.");
        }
        catch
        {
            stop.Cancel();
            throw new IOException("Terminal input interrupted.");
        }
        finally { Volatile.Write(ref writing, 0); }
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync().ConfigureAwait(false);
        await Completion.ConfigureAwait(false);
        Discard();
    }
}
