using System.Runtime.CompilerServices;
using System.Text;
using Forehold.Diagnostics;
using Forehold.Hosting;

namespace Forehold.Desktop;

// Own the registry operation and authorization until close, including while the
// view is unmounted. Clean EOF must not cancel the console's authorization token.
internal sealed class WebEngineStream : IAsyncDisposable
{
    readonly WebStream socket;
    readonly TaskRegistry.Operation operation;
    readonly CancellationTokenSource stop;
    readonly Action check;
    readonly CancellationTokenRegistration revoked;
    readonly SemaphoreSlim send = new(1, 1);
    readonly Lock gate = new();
    Task? closing;

    public CancellationToken Lifetime { get; }
    public int? ExitCode { get; private set; }

    internal WebEngineStream(WebStream socket, TaskRegistry.Operation operation,
        CancellationTokenSource stop, Action check)
    {
        (this.socket, this.operation, this.stop, this.check) = (socket, operation, stop, check);
        Lifetime = stop.Token;
        revoked = Lifetime.Register(() => _ = Close(Outcome.Canceled));
    }

    internal void Check()
    {
        check();
        Lifetime.ThrowIfCancellationRequested();
    }

    internal Task Close(Outcome outcome)
    {
        lock (gate) return closing ??= Finish(outcome);
    }

    async Task Finish(Outcome outcome)
    {
        revoked.Unregister();
        try { await socket.DisposeAsync(); }
        catch { outcome = Outcome.Unknown; }
        finally
        {
            stop.Dispose();
            operation.Complete(outcome);
        }
    }

    public ValueTask DisposeAsync() => new(Close(socket.Duplex ? Outcome.Unknown : Outcome.Canceled));

    async Task<Exception> Fail(CancellationToken token)
    {
        var canceled = Lifetime.IsCancellationRequested || token.IsCancellationRequested;
        // A lease can expire before its asynchronous callbacks reach the stream.
        if (socket.Duplex && !canceled)
        {
            try { check(); }
            catch (OperationCanceledException) { canceled = true; }
        }
        await Close(canceled ? Outcome.Canceled : Outcome.Unknown);
        return canceled ? new OperationCanceledException() : new InvalidDataException();
    }

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token)
    {
        try
        {
            Check();
            var result = await socket.ReadAsync(buffer, token);
            Check();
            if (result.Count == 0 && socket.Duplex)
            {
                ExitCode = result.ExitCode;
                await Close(ExitCode.HasValue ? Outcome.Confirmed : Outcome.Unknown);
            }
            return result.Count;
        }
        catch { throw await Fail(token); }
    }

    // ConsoleSession may resize during a write. WebStream has one send slot.
    public ValueTask WriteAsync(ReadOnlyMemory<byte> input, CancellationToken token) =>
        SendAsync(input, 0, 0, token);

    public ValueTask ResizeAsync(int columns, int rows, CancellationToken token)
    {
        if (columns is < 1 or > 4096 || rows is < 1 or > 4096) throw new ArgumentOutOfRangeException();
        return SendAsync(default, (ushort)columns, (ushort)rows, token);
    }

    async ValueTask SendAsync(ReadOnlyMemory<byte> input, ushort columns, ushort rows, CancellationToken token)
    {
        try
        {
            await send.WaitAsync(token);
            try
            {
                Check();
                if (socket.ReceivedExit) return;
                if (columns == 0) await socket.WriteAsync(input, token);
                else await socket.ResizeAsync(columns, rows, token);
                Check();
            }
            // An Exit frame closes the socket before ReadAsync can report EOF.
            // Let that read finish the operation even if it interrupted a send.
            catch when (socket.ReceivedExit)
            {
                token.ThrowIfCancellationRequested();
                Check();
            }
            finally { send.Release(); }
        }
        catch { throw await Fail(token); }
    }
}

internal sealed partial class EngineSession
{
    public IAsyncEnumerable<string> FollowLogsAsync(Instance source, CancellationToken token = default) =>
        FollowLogsAsync(source, null, token, includeNewline: false);

    async IAsyncEnumerable<string> FollowLogsAsync(Instance source, Func<CancellationToken, Task<IDisposable>>? setup,
        [EnumeratorCancellation] CancellationToken token, bool includeNewline)
    {
        await using var stream = await OpenFollowAsync(source, setup, token);
        var buffer = new byte[WebStream.MaxChunk];
        using var line = new MemoryStream();
        while (true)
        {
            int count = await stream.ReadAsync(buffer, token);
            if (count == 0)
            {
                if (line.Length != 0) yield return Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length);
                await stream.Close(Outcome.Confirmed);
                yield break;
            }
            int start = 0;
            while (start < count)
            {
                int lf = Array.IndexOf(buffer, (byte)'\n', start, count - start);
                line.Write(buffer, start, (lf < 0 ? count : lf) - start);
                if (line.Length > 16 << 20) throw new InvalidDataException();
                if (lf < 0) break;
                stream.Check();
                if (includeNewline) line.WriteByte((byte)'\n');
                yield return Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length);
                line.SetLength(0);
                start = lf + 1;
            }
        }
    }
}
