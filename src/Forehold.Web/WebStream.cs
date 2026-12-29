using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Text.Json.Nodes;

namespace Forehold.Desktop;

internal readonly record struct WebStreamRead(int Count, int? ExitCode = null);

internal sealed partial class WebStream : IAsyncDisposable
{
    public const int MaxChunk = 16384;
    const byte Ready = 0, Data = 1, Resize = 2, Exit = 3;
    readonly ClientWebSocket socket;
    readonly CancellationToken lifetime;
    readonly CancellationTokenRegistration cancellation;
    readonly byte[] incoming = new byte[MaxChunk + 1];
    readonly byte[]? outgoing;
    int reading, writing, closed, offset, available;
    volatile bool receivedExit;

    public bool Duplex => outgoing != null;
    internal bool ReceivedExit => receivedExit;

    WebStream(ClientWebSocket socket, bool duplex, CancellationToken ct)
    {
        this.socket = socket;
        lifetime = ct;
        if (duplex) outgoing = new byte[MaxChunk + 1];
        cancellation = ct.Register(socket.Abort);
    }

    static async Task<WebStream> AttachAsync(ClientWebSocket socket, JsonObject grant, Guid? tab, CancellationToken ct)
    {
        using var timeout = Deadline(ct);
        var hello = new byte[67];
        var id = Guid.ParseExact(grant["tab"]!.GetValue<string>(), "D");
        if (id == Guid.Empty || tab.HasValue && id != tab.Value) throw new InvalidDataException();
        var duplex = grant["duplex"]!.GetValue<bool>();
        hello[0] = 1;
        hello[1] = grant["gateway"]!.GetValue<string>() switch
        {
            "engine" => 1, "kube" => 2, _ => throw new InvalidDataException()
        };
        hello[2] = duplex ? (byte)1 : (byte)0;
        id.TryWriteBytes(hello.AsSpan(3));
        Guid.ParseExact(grant["stream"]!.GetValue<string>(), "D").TryWriteBytes(hello.AsSpan(19));
        var ticket = grant["ticket"]!.GetValue<string>();
        if (ticket.Length != 64) throw new InvalidDataException();
        Convert.FromHexString(ticket).CopyTo(hello, 35);
        try { await socket.SendAsync(hello, WebSocketMessageType.Binary, true, timeout.Token); }
        finally { Array.Clear(hello); }
        var ready = await socket.ReceiveAsync(hello.AsMemory(), timeout.Token);
        if (ready.MessageType != WebSocketMessageType.Binary || !ready.EndOfMessage || ready.Count != 1 || hello[0] != Ready)
            throw new InvalidDataException();
        ct.ThrowIfCancellationRequested();
        return new WebStream(socket, duplex, ct);
    }

    static CancellationTokenSource Deadline(CancellationToken ct)
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        return timeout;
    }

    // A zero count is an explicit end. A disconnect without Exit is a failure.
    public async ValueTask<WebStreamRead> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        if (buffer.IsEmpty) throw new ArgumentException(nameof(buffer));
        ObjectDisposedException.ThrowIf(closed != 0, this);
        if (Interlocked.Exchange(ref reading, 1) != 0) throw new InvalidOperationException();
        try
        {
            lifetime.ThrowIfCancellationRequested();
            ct.ThrowIfCancellationRequested();
            if (available == 0)
            {
                var message = await socket.ReceiveAsync(incoming.AsMemory(), ct);
                int count = message.Count;
                if (!message.EndOfMessage)
                {
                    using var timeout = Deadline(ct);
                    for (int i = 1; !message.EndOfMessage; i++)
                    {
                        if (i >= 32 || count == incoming.Length) throw new InvalidDataException();
                        message = await socket.ReceiveAsync(incoming.AsMemory(count), timeout.Token);
                        count += message.Count;
                    }
                }
                if (message.MessageType != WebSocketMessageType.Binary || count == 0) throw new InvalidDataException();
                if (incoming[0] == Exit && count is 1 or 5)
                {
                    int? code = count == 5 ? BinaryPrimitives.ReadInt32BigEndian(incoming.AsSpan(1)) : null;
                    receivedExit = true;
                    await CloseAsync();
                    return new(0, code);
                }
                if (incoming[0] != Data || count == 1) throw new InvalidDataException();
                offset = 1;
                available = count - 1;
            }
            lifetime.ThrowIfCancellationRequested();
            ct.ThrowIfCancellationRequested();
            int n = Math.Min(buffer.Length, available);
            incoming.AsMemory(offset, n).CopyTo(buffer);
            offset += n;
            available -= n;
            return new(n);
        }
        catch { socket.Abort(); throw; }
        finally { Volatile.Write(ref reading, 0); }
    }

    public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
    {
        if (data.Length is 0 or > MaxChunk) throw new ArgumentOutOfRangeException(nameof(data));
        return SendAsync(data, 0, 0, ct);
    }

    public ValueTask ResizeAsync(ushort columns, ushort rows, CancellationToken ct = default)
    {
        if (columns is 0 or > 4096 || rows is 0 or > 4096) throw new ArgumentOutOfRangeException();
        return SendAsync(default, columns, rows, ct);
    }

    async ValueTask SendAsync(ReadOnlyMemory<byte> data, ushort columns, ushort rows, CancellationToken ct)
    {
        if (outgoing == null) throw new InvalidOperationException();
        ObjectDisposedException.ThrowIf(closed != 0, this);
        if (Interlocked.Exchange(ref writing, 1) != 0) throw new InvalidOperationException();
        try
        {
            using var timeout = Deadline(ct);
            lifetime.ThrowIfCancellationRequested();
            outgoing[0] = data.IsEmpty ? Resize : Data;
            if (data.IsEmpty)
            {
                BinaryPrimitives.WriteUInt16BigEndian(outgoing.AsSpan(1), columns);
                BinaryPrimitives.WriteUInt16BigEndian(outgoing.AsSpan(3), rows);
            }
            else data.CopyTo(outgoing.AsMemory(1));
            await socket.SendAsync(outgoing.AsMemory(0, data.IsEmpty ? 5 : data.Length + 1),
                WebSocketMessageType.Binary, true, timeout.Token);
        }
        catch { socket.Abort(); throw; }
        finally { Volatile.Write(ref writing, 0); }
    }

    public async ValueTask CloseAsync(CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref closed, 1) != 0) return;
        try
        {
            if (Interlocked.Exchange(ref writing, 1) == 0 && socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var timeout = Deadline(ct);
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token);
            }
        }
        catch (WebSocketException) { }
        finally
        {
            cancellation.Dispose();
            socket.Dispose();
        }
    }

    public ValueTask DisposeAsync() => CloseAsync();
}
