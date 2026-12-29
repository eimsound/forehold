using Forehold.Application;
using Forehold.Clusters;

namespace Forehold.Service;

internal abstract class PodSource(PodStream stream, Action check) : IWebStreamSource
{
    protected PodStream Stream => stream;
    protected void Check() => check();

    protected async ValueTask<WebStreamRead> Receive(Memory<byte> buffer, CancellationToken ct)
    {
        Check();
        var count = await stream.ReadAsync(buffer, ct);
        Check();
        if (count != 0) return new(count);
        var end = await stream.Completion.WaitAsync(ct);
        if (end.State != State.Ok) throw new IOException();
        return new(0, end.ExitCode);
    }

    public abstract ValueTask<WebStreamRead> ReadAsync(Memory<byte> buffer, CancellationToken ct);
    public ValueTask DisposeAsync() => stream.DisposeAsync();
}

internal sealed class PodTerminal(PodStream stream, Action check) : PodSource(stream, check), IWebDuplexStream
{
    public override ValueTask<WebStreamRead> ReadAsync(Memory<byte> buffer, CancellationToken ct) => Receive(buffer, ct);

    public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        Check();
        return Stream.WriteAsync(data, ct);
    }

    public ValueTask ResizeAsync(ushort columns, ushort rows, CancellationToken ct)
    {
        Check();
        return Stream.ResizeAsync(columns, rows, ct);
    }
}

internal sealed class PodLogs(PodStream stream, Action check) : PodSource(stream, check)
{
    public override ValueTask<WebStreamRead> ReadAsync(Memory<byte> buffer, CancellationToken ct) => Receive(buffer, ct);
}
