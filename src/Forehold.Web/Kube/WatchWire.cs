using System.Text.Json;
using System.Buffers.Binary;
using Forehold.Application;
using Forehold.Clusters;

namespace Forehold.Desktop.Cluster;

internal static class WatchWire
{
    internal static async Task<WatchBatch?> ReadAsync(WebStream socket, string list, CancellationToken token)
    {
        var header = new byte[4];
        if (!await ReadExactly(header)) return null;
        int size = BinaryPrimitives.ReadInt32BigEndian(header);
        if (size is <= 0 or > 32 << 20) throw new InvalidDataException();
        var bytes = new byte[size];
        if (!await ReadExactly(bytes)) throw new EndOfStreamException();
        var batch = JsonSerializer.Deserialize(bytes, KubeWire.Batch) ?? throw new InvalidDataException();
        if (batch.Token.Length != 0 || batch.WatchId != list || batch.Cursor.Length > 64 || batch.State == State.Unset ||
            batch.Changes.Count > 0 && (batch.State != State.Ok || batch.Cursor.Length == 0))
            throw new InvalidDataException();
        return batch;

        async ValueTask<bool> ReadExactly(Memory<byte> target)
        {
            for (int used = 0; used < target.Length;)
            {
                var read = await socket.ReadAsync(target[used..], token);
                if (read.Count == 0)
                {
                    if (used != 0 || read.ExitCode != null) throw new EndOfStreamException();
                    return false;
                }
                used += read.Count;
            }
            return true;
        }
    }
}
