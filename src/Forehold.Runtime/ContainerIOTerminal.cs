using System.Net;

namespace Forehold.Runtime;

public sealed partial class RuntimeClient
{
    public sealed class ContainerTerminal : IDisposable
    {
        public const int MaxBytes = 16384;
        readonly HttpClient transport;
        readonly Stream stream;
        readonly string path, id;
        readonly bool native;
        readonly CancellationTokenSource lifetime;
        readonly CancellationToken lease, permission;
        int reading, writing, resizing, disposed;

        public ContainerAttempt Attempt { get; }
        public CancellationToken Closed { get; }
        public int? ExitCode { get; private set; }

        internal ContainerTerminal(HttpClient transport, HttpResponseMessage response, Stream stream,
            string path, string id, bool native, ContainerAttempt attempt, CancellationTokenSource lifetime,
            CancellationToken lease, CancellationToken permission)
        {
            this.native = native;
            (this.lease, this.permission) = (lease, permission);
            (this.transport, this.stream, this.path, this.id, Attempt, this.lifetime) =
                (transport, stream, path, id, attempt, lifetime);
            Closed = lifetime.Token;
            Closed.Register(() =>
            {
                response.Dispose();
                transport.Dispose();
            });
        }

        void CheckActive()
        {
            // Lease revocation marks the source token before asynchronous callbacks run.
            lease.ThrowIfCancellationRequested();
            permission.ThrowIfCancellationRequested();
            Closed.ThrowIfCancellationRequested();
        }

        // One request per direction. No queues of input, history or pending resize events.
        void Enter(ref int busy, CancellationToken token)
        {
            CheckActive();
            token.ThrowIfCancellationRequested();
            if (Interlocked.Exchange(ref busy, 1) != 0) throw new InvalidOperationException();
        }

        public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (buffer.IsEmpty) throw new ArgumentException(nameof(buffer));
            Enter(ref reading, token);
            try
            {
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(Closed, token);
                var count = await stream.ReadAsync(buffer[..Math.Min(MaxBytes, buffer.Length)], stop.Token);
                CheckActive();
                stop.Token.ThrowIfCancellationRequested();
                if (count == 0)
                {
                    // One exit observation only. EOF alone does not establish success.
                    stop.CancelAfter(TimeSpan.FromSeconds(5));
                    try
                    {
                        var data = await InspectExecAsync(transport, path, id, Attempt.Id, stop.Token);
                        if (!data.GetProperty("Running").GetBoolean() &&
                            data.GetProperty("ExitCode").TryGetInt32(out int code) && code >= 0) ExitCode = code;
                    }
                    catch { ExitCode = null; }
                    CheckActive();
                    token.ThrowIfCancellationRequested();
                    Dispose();
                }
                return count;
            }
            catch (Exception e) { throw Abort(e, token); }
            finally { Volatile.Write(ref reading, 0); }
        }

        internal async Task CopyOutputAsync(Stream stdout, Stream stderr, CancellationToken token)
        {
            var header = new byte[8];
            var bytes = new byte[MaxBytes];
            while (await ReadAsync(header.AsMemory(0, 1), token) != 0)
            {
                for (int offset = 1; offset < header.Length;)
                {
                    int count = await ReadAsync(header.AsMemory(offset), token);
                    if (count == 0) throw new ContainerIOException(ContainerIOFailure.Protocol);
                    offset += count;
                }
                int remaining = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(4));
                if (remaining < 0 || header[0] is not (1 or 2) || (header[1] | header[2] | header[3]) != 0)
                    throw new ContainerIOException(ContainerIOFailure.Protocol);
                var destination = header[0] == 1 ? stdout : stderr;
                while (remaining > 0)
                {
                    var count = await ReadAsync(bytes.AsMemory(0, Math.Min(bytes.Length, remaining)), token);
                    if (count == 0) throw new ContainerIOException(ContainerIOFailure.Protocol);
                    await destination.WriteAsync(bytes.AsMemory(0, count), Closed);
                    remaining -= count;
                }
            }
        }

        public async ValueTask WriteAsync(ReadOnlyMemory<byte> input, CancellationToken token = default)
        {
            if (input.Length is 0 or > MaxBytes) throw new ArgumentOutOfRangeException(nameof(input));
            Enter(ref writing, token);
            try
            {
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(Closed, token);
                await stream.WriteAsync(input, stop.Token);
                stop.Token.ThrowIfCancellationRequested();
            }
            catch (Exception e) { throw Abort(e, token); }
            finally { Volatile.Write(ref writing, 0); }
        }

        public async Task ResizeAsync(int columns, int rows, CancellationToken token = default)
        {
            if (columns is < 1 or > 4096) throw new ArgumentOutOfRangeException(nameof(columns));
            if (rows is < 1 or > 4096) throw new ArgumentOutOfRangeException(nameof(rows));
            Enter(ref resizing, token);
            try
            {
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(Closed, token);
                stop.CancelAfter(TimeSpan.FromSeconds(10));
                using var request = new HttpRequestMessage(HttpMethod.Post,
                    FormattableString.Invariant($"{path}/resize?h={rows}&w={columns}"));
                using var response = await transport.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stop.Token);
                response.EnsureSuccessStatusCode();
                if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.NoContent) &&
                    !(native && response.StatusCode == HttpStatusCode.Created)) throw new InvalidDataException();
                stop.Token.ThrowIfCancellationRequested();
            }
            catch (Exception e) { throw Abort(e, token); }
            finally { Volatile.Write(ref resizing, 0); }
        }

        Exception Abort(Exception error, CancellationToken token)
        {
            var failure = Failure(error, token.IsCancellationRequested ? token : lease.IsCancellationRequested ? lease :
                permission.IsCancellationRequested ? permission : Closed);
            Dispose();
            return failure;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            lifetime.Cancel();
            lifetime.Dispose();
        }
    }
}
