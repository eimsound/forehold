using Fuju.Terminal;

namespace Forehold.Desktop;

internal enum ConsoleStatus { Connected, Exited, Failed, Closed }

// The tab owns this session, including while no view is mounted. Observe
// Completion for I/O failures and await DisposeAsync on close/app teardown.
internal sealed partial class ConsoleSession : IAsyncDisposable
{
    readonly TerminalSession terminal;
    readonly TerminalTransport transport;
    readonly Lazy<Task> shutdown;
    readonly CancellationTokenRegistration revoked;
    readonly CancellationToken lease;
    internal Task Completion { get; }
    internal int? ExitCode => Completion.IsCompletedSuccessfully ? transport.Result : null;
    internal ConsoleStatus Status => Closed ? ConsoleStatus.Closed : Completion.Status switch
    {
        TaskStatus.Faulted => ConsoleStatus.Failed,
        TaskStatus.Canceled => ConsoleStatus.Closed,
        TaskStatus.RanToCompletion => ConsoleStatus.Exited,
        _ => ConsoleStatus.Connected
    };

    volatile bool closing;
    bool Closed => lease.IsCancellationRequested || closing;
    internal event Action? Changed;

    ConsoleSession(TerminalTransport transport, CancellationToken lease)
    {
        this.transport = transport;
        this.lease = lease;
        terminal = new(transport, new TerminalSessionOptions
        {
            HistoryLines = 2000,
            HistoryBytes = 4 * 1024 * 1024,
            ImageBytes = 0,
            AllowClipboardWrite = false,
            AllowQueries = false
        });
        shutdown = new(ShutdownAsync);
        Completion = DrainAsync();
        _ = Completion.ContinueWith(task =>
        {
            _ = task.Exception;
            Changed?.Invoke();
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        revoked = lease.Register(() => _ = shutdown.Value);
    }

    // Takes ownership even if the lease has already expired or native initialization fails.
    internal static async Task<ConsoleSession> OpenAsync(CancellationToken lifetime,
        Func<Memory<byte>, CancellationToken, ValueTask<int>> read,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> write,
        Func<int, int, CancellationToken, ValueTask> resize,
        Func<int?> exitCode, Func<ValueTask> close)
    {
        var transport = new TerminalTransport(lifetime, read, write, resize, exitCode, close);
        try
        {
            if (!lifetime.CanBeCanceled) throw new ArgumentException(nameof(lifetime));
            lifetime.ThrowIfCancellationRequested();
            return new(transport, lifetime);
        }
        catch
        {
            await transport.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    async Task DrainAsync()
    {
        try
        {
            try { await terminal.Completion.ConfigureAwait(false); }
            catch when (transport.Failure != null || Closed) { }
            if (transport.Failure is { } failure) throw failure;
            if (Closed) throw new OperationCanceledException();
        }
        finally { await transport.DisposeAsync().ConfigureAwait(false); }
    }

    async Task ShutdownAsync()
    {
        closing = true;
        revoked.Unregister();
        // Fuju cancels its pending operations before disposing the transport.
        // Mark the transport stopped first, so an aborted socket read/write
        // cannot win that race and get recorded as a new I/O failure.
        var abort = transport.AbortAsync();
        try { await terminal.DisposeAsync().ConfigureAwait(false); }
        finally
        {
            // Completion reports I/O failures. Teardown must still surface close errors.
            await Completion.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            Changed?.Invoke();
            try { await abort.ConfigureAwait(false); }
            finally { await transport.DisposeAsync().ConfigureAwait(false); }
        }
    }

    public ValueTask DisposeAsync() => new(shutdown.Value);

    internal Node View(Appearance appearance, bool allowPaste = false) =>
        new TerminalPane(this, terminal, appearance, allowPaste);
}
