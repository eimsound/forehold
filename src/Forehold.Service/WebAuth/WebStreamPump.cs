using System.Buffers.Binary;
using System.Net.WebSockets;

namespace Forehold.Service;

internal static class WebStreamPump
{
    const int Chunk = 16384, Messages = 16384, MaxBytes = 16 * 1024 * 1024;
    const byte Ready = 0, Data = 1, Resize = 2, Exit = 3;

    // An idle receive is normal. Once a message starts, bound both fragmentation and time.
    internal static async ValueTask<int> Receive(WebSocket socket, Memory<byte> buffer, CancellationToken ct)
    {
        var result = await socket.ReceiveAsync(buffer, ct);
        if (result.MessageType == WebSocketMessageType.Close) return 0;
        int count = result.Count;
        if (result.MessageType != WebSocketMessageType.Binary) throw new InvalidDataException();
        if (!result.EndOfMessage)
        {
            using var partial = Deadline(ct);
            for (int i = 1; !result.EndOfMessage; i++)
            {
                if (count == buffer.Length || i >= 32) throw new InvalidDataException();
                result = await socket.ReceiveAsync(buffer[count..], partial.Token);
                if (result.MessageType != WebSocketMessageType.Binary) throw new InvalidDataException();
                count += result.Count;
            }
        }
        return count > 0 ? count : throw new InvalidDataException();
    }

    static CancellationTokenSource Deadline(CancellationToken ct)
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        return timeout;
    }

    public static async Task Run(WebSocket socket, IWebStreamSource source, Action<bool> check, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var abort = ct.Register(socket.Abort);
        check(false);
        await Send(socket, new byte[] { Ready }, ct);
        var input = Input(socket, source as IWebDuplexStream, check, stop.Token);
        var output = Output(socket, source, check, stop.Token);
        var first = await Task.WhenAny(input, output);
        try
        {
            await first;
            // No pending send on EOF. For client close, stop the writer first.
            if (first == output)
            {
                using var closing = Deadline(ct);
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, closing.Token);
                await input.WaitAsync(closing.Token);
            }
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await Task.WhenAll(input, output).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        if (socket.State == WebSocketState.CloseReceived)
        {
            using var closing = Deadline(ct);
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, closing.Token);
        }
    }

    static async Task Input(WebSocket socket, IWebDuplexStream? duplex, Action<bool> check, CancellationToken ct)
    {
        var buffer = new byte[duplex == null ? 1 : Chunk + 1];
        int remaining = MaxBytes;
        for (int i = 0; i < Messages; i++)
        {
            var count = await Receive(socket, buffer, ct);
            if (count == 0) return;
            if (socket.State != WebSocketState.Open || duplex == null || (remaining -= count - 1) < 0) throw new InvalidDataException();
            using var timeout = Deadline(ct);
            timeout.Token.ThrowIfCancellationRequested();
            if (buffer[0] == Data && count > 1)
            {
                check(true);
                await duplex.WriteAsync(buffer.AsMemory(1, count - 1), timeout.Token);
            }
            else if (buffer[0] == Resize && count == 5)
            {
                var columns = BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(1));
                var rows = BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(3));
                if (columns is 0 or > 4096 || rows is 0 or > 4096) throw new InvalidDataException();
                check(true);
                await duplex.ResizeAsync(columns, rows, timeout.Token);
            }
            else throw new InvalidDataException();
        }
        throw new InvalidDataException();
    }

    static async ValueTask Send(WebSocket socket, ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        using var timeout = Deadline(ct);
        await socket.SendAsync(data, WebSocketMessageType.Binary, true, timeout.Token);
    }

    // One outstanding chunk. Also cap total bytes and messages because browser WebSocket
    // receive queues may drain TCP independently of the application.
    static async Task Output(WebSocket socket, IWebStreamSource source, Action<bool> check, CancellationToken ct)
    {
        var buffer = new byte[Chunk + 1];
        int remaining = MaxBytes;
        for (int i = 0; i < Messages; i++)
        {
            ct.ThrowIfCancellationRequested();
            var read = await source.ReadAsync(buffer.AsMemory(1), ct);
            ct.ThrowIfCancellationRequested();
            check(false);
            if (read.Count == 0)
            {
                buffer[0] = Exit;
                if (read.ExitCode is int code) BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(1), code);
                await Send(socket, buffer.AsMemory(0, read.ExitCode == null ? 1 : 5), ct);
                return;
            }
            if (read.ExitCode != null || read.Count is < 0 or > Chunk || (remaining -= read.Count) < 0)
                throw new InvalidDataException();
            buffer[0] = Data;
            await Send(socket, buffer.AsMemory(0, read.Count + 1), ct);
        }
        throw new InvalidDataException();
    }
}
