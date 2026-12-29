using System.Buffers.Binary;
using System.IO.Compression;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;

namespace Forehold.Clusters;

// One WebSocket per accepted TCP connection. SPDY stream 1 carries diagnostics
// and stream 3 carries bytes. WebSocket message boundaries need not match SPDY.
internal sealed class PortTunnel(ClientWebSocket socket, uint port) : IDisposable
{
    internal const string Protocol = "SPDY/3.1+portforward.k8s.io";
    readonly SemaphoreSlim sender = new(1);
    readonly bool channels = socket.SubProtocol == "v4.channel.k8s.io";

    // Kubernetes peers which omit flow-control settings rely on TCP
    // backpressure. Honor advertised send windows when a peer supplies them.
    readonly object windowLock = new();
    readonly SemaphoreSlim credit = new(0);
    long sent, streamCredit = 65536, connectionCredit = 65536;
    bool streamControlled, connectionControlled;

    void UpdateWindow(uint kind, ReadOnlySpan<byte> body)
    {
        lock (windowLock)
        {
            if (kind == 0x80030004)
            {
                for (int i = 4; i + 8 <= body.Length; i += 8)
                {
                    if ((BinaryPrimitives.ReadUInt32BigEndian(body[i..]) & 0xffffff) != 7) continue;
                    streamControlled = true;
                    streamCredit = BinaryPrimitives.ReadUInt32BigEndian(body[(i + 4)..]);
                }
            }
            else if (body.Length == 8)
            {
                uint delta = BinaryPrimitives.ReadUInt32BigEndian(body[4..]) & 0x7fffffff;
                switch (BinaryPrimitives.ReadUInt32BigEndian(body))
                {
                    case 0: connectionControlled = true; connectionCredit += delta; break;
                    case 3: streamCredit += delta; break;
                }
            }
            if (credit.CurrentCount == 0) credit.Release();
        }
    }

    async ValueTask<int> ReserveAsync(int desired, CancellationToken ct)
    {
        while (true)
        {
            lock (windowLock)
            {
                long available = desired;
                if (connectionControlled) available = Math.Min(available, connectionCredit - sent);
                if (streamControlled) available = Math.Min(available, streamCredit - sent);
                if (available > 0)
                {
                    sent += available;
                    return (int)available;
                }
            }
            await credit.WaitAsync(ct);
        }
    }

    internal async Task CopyAsync(NetworkStream local, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (!channels) await OpenStreamsAsync(ct);
        var read = ReceiveAsync(local, stop.Token);
        var write = UploadAsync(local, stop.Token);
        try
        {
            var first = await Task.WhenAny(read, write);
            await first;
            if (first == write) await read;
        }
        finally
        {
            stop.Cancel();
            try { await Task.WhenAll(read, write); } catch (Exception) when (read.IsCanceled || write.IsCanceled) { }
        }
    }

    async Task SendAsync(byte[] frame, CancellationToken ct)
    {
        await sender.WaitAsync(ct);
        try { await socket.SendAsync(frame.AsMemory(), WebSocketMessageType.Binary, true, ct); }
        finally { sender.Release(); }
    }

    static void Put(Span<byte> target, uint n) => BinaryPrimitives.WriteUInt32BigEndian(target, n);

    static byte[] Frame(uint id, ReadOnlySpan<byte> body, bool fin = false)
    {
        var frame = new byte[8 + body.Length];
        Put(frame, id);
        Put(frame.AsSpan(4), (uint)body.Length | (fin ? 1u << 24 : 0));
        body.CopyTo(frame.AsSpan(8));
        return frame;
    }

    async Task OpenStreamsAsync(CancellationToken ct)
    {
        using MemoryStream compressed = new();
        // One continuous zlib context with SYNC_FLUSH at each header block.
        using ZLibStream compressor = new(compressed, CompressionLevel.Fastest, true);
        foreach (uint id in new uint[] { 1, 3 })
        {
            int start = (int)compressed.Length;
            byte[] length = new byte[4];
            Put(length, 3);
            compressor.Write(length);
            foreach (var field in new[] { "streamtype", id == 1 ? "error" : "data", "port", port.ToString(System.Globalization.CultureInfo.InvariantCulture), "requestid", "0" })
            {
                byte[] value = Encoding.ASCII.GetBytes(field);
                Put(length, (uint)value.Length);
                compressor.Write(length);
                compressor.Write(value);
            }
            compressor.Flush();
            byte[] body = new byte[10 + compressed.Length - start];
            Put(body, id);
            compressed.GetBuffer().AsSpan(start, body.Length - 10).CopyTo(body.AsSpan(10));
            await SendAsync(Frame(0x80030001, body), ct);
            if (id == 1) await SendAsync(Frame(1, [], true), ct);
        }
    }

    async Task UploadAsync(NetworkStream local, CancellationToken ct)
    {
        var buffer = new byte[16384];
        while (true)
        {
            int count = await local.ReadAsync(buffer, ct);
            if (channels)
            {
                if (count == 0) { await CloseOutputAsync(ct); return; }
                var message = new byte[count + 1];
                buffer.AsSpan(0, count).CopyTo(message.AsSpan(1));
                await SendAsync(message, ct);
            }
            else if (count == 0) await SendAsync(Frame(3, [], true), ct);
            else
            {
                int offset = 0;
                while (offset < count)
                {
                    var size = await ReserveAsync(count - offset, ct);
                    await SendAsync(Frame(3, buffer.AsSpan(offset, size)), ct);
                    offset += size;
                }
            }
            if (count == 0) return;
        }
    }

    async Task FillAsync(Memory<byte> target, CancellationToken ct)
    {
        while (!target.IsEmpty)
        {
            var result = await socket.ReceiveAsync(target, ct);
            if (result.MessageType == WebSocketMessageType.Close) throw new EndOfStreamException("Tunnel closed");
            target = target[result.Count..];
        }
    }

    async Task ReceiveAsync(NetworkStream local, CancellationToken ct)
    {
        if (channels) { await ChannelsAsync(local, ct); return; }
        var header = new byte[8];
        while (true)
        {
            await FillAsync(header, ct);
            uint kind = BinaryPrimitives.ReadUInt32BigEndian(header);
            int length = (int)(BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(4)) & 0xffffff);
            var body = new byte[length];
            await FillAsync(body, ct);
            switch (kind)
            {
                case 0x80030004: case 0x80030009:
                    UpdateWindow(kind, body);
                    break;
                case 0x80030006: // PING from server
                    if (body.Length == 4 && (body[3] & 1) == 0) await SendAsync(Frame(kind, body), ct);
                    break;
                case 0x80030003: case 0x80030007: throw new IOException("SPDY stream reset or GOAWAY");
                case 1 when length != 0: throw new IOException(Encoding.UTF8.GetString(body));
                case 3:
                    await local.WriteAsync(body, ct);
                    if ((header[4] & 1) != 0) return;
                    if (length > 0)
                    {
                        foreach (uint id in new uint[] { 3, 0 })
                        {
                            byte[] update = new byte[8];
                            Put(update, id);
                            Put(update.AsSpan(4), (uint)length);
                            await SendAsync(Frame(0x80030009, update), ct);
                        }
                    }
                    break;
            }
        }
    }

    async Task ChannelsAsync(NetworkStream local, CancellationToken ct)
    {
        var initial = new bool[2];
        var buffer = new byte[16384];
        while (true)
        {
            using MemoryStream message = new();
            ValueWebSocketReceiveResult r;
            do
            {
                r = await socket.ReceiveAsync(buffer.AsMemory(), ct);
                if (r.MessageType == WebSocketMessageType.Close) return;
                message.Write(buffer, 0, r.Count);
            } while (!r.EndOfMessage);
            if (message.Length < 1) continue;
            var bytes = message.ToArray();
            byte channel = bytes[0];
            if (channel > 1) continue;
            if (!initial[channel])
            {
                initial[channel] = true;
                if (bytes.Length == 3 && BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(1)) == port) continue;
            }
            if (channel == 1) throw new IOException(Encoding.UTF8.GetString(bytes, 1, bytes.Length - 1));
            await local.WriteAsync(bytes.AsMemory(1), ct);
        }
    }

    internal Task CloseOutputAsync(CancellationToken ct) =>
        socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", ct);

    public void Dispose() => socket.Dispose();
}
