using Forehold.Runtime;
using Fuju.Terminal;

namespace Forehold.Desktop;

// One already-authorized connection. The peer must accept concurrent read, write
// and resize, honor cancellation and finish reporting exit status before EOF.
internal sealed class TerminalTransport : ITerminalTransport
{
    readonly Func<Memory<byte>, CancellationToken, ValueTask<int>> read;
    readonly Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> write;
    readonly Func<int, int, CancellationToken, ValueTask> resize;
    readonly Func<int?> exitCode;
    readonly CancellationToken lease;
    readonly CancellationTokenSource stop = new();
    readonly Lazy<Task> closing;
    readonly TaskCompletionSource<int> exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    Exception? failure;

    internal TerminalTransport(CancellationToken lease,
        Func<Memory<byte>, CancellationToken, ValueTask<int>> read,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> write,
        Func<int, int, CancellationToken, ValueTask> resize,
        Func<int?> exitCode, Func<ValueTask> close)
    {
        (this.lease, this.read, this.write, this.resize, this.exitCode) = (lease, read, write, resize, exitCode);
        closing = new(async () =>
        {
            try { Stop(); }
            finally { await close().ConfigureAwait(false); }
        });
    }

    internal int? Result { get; private set; }
    internal Exception? Failure => Volatile.Read(ref failure);
    public Task<int> ExitCode => exit.Task;
    public bool ReportsProcessExit => false;
    public bool CanWrite => !lease.IsCancellationRequested && !stop.IsCancellationRequested;

    // No hooks are installed or token shared. Ignore unsolicited OSC 133 command records.
    public string ShellIntegrationToken { get; } = Guid.NewGuid().ToString("N");

    // Mark cancellation synchronously. An inline read continuation can reenter
    // DisposeAsync, so do not run these callbacks inside the lazy close factory.
    internal Task AbortAsync() => stop.CancelAsync();

    void Stop()
    {
        exit.TrySetResult(-1); // Fuju requires an integer. Only Result is authoritative.
        stop.Cancel();
    }

    void Fail(Exception error)
    {
        if (!CanWrite) return;
        Interlocked.CompareExchange(ref failure, error, null);
        Stop();
    }

    CancellationTokenSource Begin(CancellationToken token)
    {
        lease.ThrowIfCancellationRequested();
        stop.Token.ThrowIfCancellationRequested();
        token.ThrowIfCancellationRequested();
        return CancellationTokenSource.CreateLinkedTokenSource(lease, stop.Token, token);
    }

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token)
    {
        using var operation = Begin(token);
        try
        {
            var count = await read(buffer, operation.Token).ConfigureAwait(false);
            operation.Token.ThrowIfCancellationRequested();
            if ((uint)count > buffer.Length) throw new InvalidDataException();
            if (count == 0)
            {
                Result = exitCode();
                exit.TrySetResult(Result ?? -1);
                Stop();
            }
            return count;
        }
        catch (Exception e) { Fail(e); throw; }
    }

    public async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token)
    {
        using var operation = Begin(token);
        try
        {
            // Never queue input here. In particular one paste may span many runtime writes.
            while (!buffer.IsEmpty)
            {
                lease.ThrowIfCancellationRequested();
                operation.Token.ThrowIfCancellationRequested();
                var chunk = buffer[..Math.Min(buffer.Length, RuntimeClient.ContainerTerminal.MaxBytes)];
                await write(chunk, operation.Token).ConfigureAwait(false);
                buffer = buffer[chunk.Length..];
            }
        }
        catch (Exception e) { Fail(e); throw; }
    }

    public async ValueTask ResizeAsync(int columns, int rows, int pixelWidth, int pixelHeight, CancellationToken token)
    {
        using var operation = Begin(token);
        try { await resize(columns, rows, operation.Token).ConfigureAwait(false); }
        catch (Exception e) { Fail(e); throw; }
    }

    public ValueTask DisposeAsync() => new(closing.Value);
}
