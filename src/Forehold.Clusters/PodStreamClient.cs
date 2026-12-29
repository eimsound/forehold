using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("Forehold.Application")]
[assembly: InternalsVisibleTo("Forehold.Clusters.Tests")]

namespace Forehold.Clusters;

internal sealed class PodStreamInputLimitException : InvalidOperationException;

internal sealed class PodStreamClient : IDisposable
{
    internal const int Chunk = 16 * 1024;
    readonly ClusterClient owner;
    readonly string[]? command;
    readonly bool tty;
    readonly LogOptions logs;
    KubeChannel? channel;
    KubeChannel Channel => channel ?? throw new InvalidOperationException("Stream is not open");
    public string Diagnostic { get; private set; } = "";

    PodStreamClient(ClusterClient session, IEnumerable<string>? command, bool tty, LogOptions? logs) =>
        (owner, this.command, this.tty, this.logs) = (session, command?.ToArray(), tty, logs ?? new());

    internal static PodStreamClient CreateInProcess(ClusterClient session, IEnumerable<string>? command = null,
        bool tty = false, LogOptions? logs = null) => new(session, command, tty, logs);

    internal static PodStreamSize Size(int columns, int rows) =>
        columns is > 0 and <= 512 && rows is > 0 and <= 256
            ? new() { Columns = (uint)columns, Rows = (uint)rows }
            : throw new ArgumentOutOfRangeException(nameof(columns));

    internal ValueTask WriteAsync(ReadOnlyMemory<byte> data, PodStreamSize? size, CancellationToken token) =>
        Channel.WriteAsync(data, size, token);

    internal ValueTask<PodStreamFrame> ReadAsync(CancellationToken token) => Channel.ReadAsync(token);

    internal async Task<State> OpenAsync(PodStreamOpen request, CancellationToken ct)
    {
        try
        {
            var s = owner.Session;
            channel?.Dispose();
            channel = new KubeChannel(s.Lifetime);
            await channel.OpenAsync(s.Streams, request.Clone(), command, tty, logs, ct);
            s.Lifetime.ThrowIfCancellationRequested();
            return State.Ok;
        }
        catch (Exception ex)
        {
            channel?.Dispose();
            channel = null;
            if (ex is OperationCanceledException) throw;
            Diagnostic = ex.Message;
            return KubeError.Failure(ex).State;
        }
    }

    public void Dispose() => Interlocked.Exchange(ref channel, null)?.Dispose();
}
