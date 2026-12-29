using System.Text.Json.Nodes;
using Forehold.Application;
using Forehold.Clusters;

namespace Forehold.Desktop.Cluster;

internal sealed partial class SessionIO : IPodStreamIO
{
    public async Task<(State, StartPod?)> PreparePodAsync(PodSnapshot pod, string revision, PodShell? shell,
        int columns, int rows, Func<string, string>? _, CancellationToken token)
        => await PrepareCommand(pod, revision, shell, null, shell != null, columns, rows, token);

    public Task<(State, StartPod?)> PrepareCommandAsync(PodSnapshot pod, string revision, string[] argv,
        bool tty, int columns, int rows, CancellationToken token) =>
        PrepareCommand(pod, revision, null, argv, tty, columns, rows, token);

    async Task<(State, StartPod?)> PrepareCommand(PodSnapshot pod, string revision, PodShell? shell, string[]? argv,
        bool tty, int columns, int rows, CancellationToken token)
    {
        var source = pod.Overview.Evidence.Source;
        if (source.Generation != Lease.Generation || source.Profile != Lease.ProfileId.ToString())
            throw new UnauthorizedAccessException();
        var request = new JsonObject
        {
            ["namespace"] = pod.Namespace, ["name"] = pod.Name, ["uid"] = source.WorkloadId,
            ["revision"] = revision, ["container"] = pod.Container, ["runtime"] = pod.RuntimeId,
            ["restarts"] = pod.Overview.Restarts!.Value, ["mode"] = shell == null && argv == null ? "follow" : "exec"
        };
        if (shell != null)
        {
            request["shell"] = shell switch
            {
                PodShell.Sh => "/bin/sh", PodShell.Bash => "/bin/bash", _ => throw new ArgumentException()
            };
            request["columns"] = columns;
            request["rows"] = rows;
        }
        if (argv != null)
        {
            request["argv"] = new JsonArray(argv.Select(a => (JsonNode)a).ToArray());
            request["tty"] = tty;
            request["columns"] = columns;
            request["rows"] = rows;
        }
        var result = await Post("stream-preview", request, token);
        var state = Status(result);
        if (state != State.Ok) return (state, null);
        var review = (string?)result["review"];
        if (!Guid.TryParseExact(review, "N", out var id) || id == Guid.Empty) throw new InvalidDataException();
        return (state, Start);

        async Task<(State, PodConnection?)> Start(bool confirmed, CancellationToken lifetime)
        {
            var response = await Post("stream-confirm", new() { ["review"] = review, ["confirmed"] = confirmed }, lifetime);
            var outcome = Status(response);
            if (outcome != State.Ok) return (outcome, null);
            if (!confirmed || response["grant"] is not JsonObject grant ||
                (string?)grant["gateway"] != "kube" || (bool?)grant["duplex"] != tty ||
                !Guid.TryParseExact((string?)grant["stream"], "D", out var stream) || stream == Guid.Empty)
                throw new InvalidDataException();
            var stop = CancellationTokenSource.CreateLinkedTokenSource(Lease.Lifetime, Channel.Lifetime,
                WebApi.PageLifetime, lifetime);
            try
            {
                var socket = await WebStream.OpenAsync(grant, Channel.Tab, stop.Token);
                return (outcome, new RemotePod(socket, stop));
            }
            catch { stop.Dispose(); throw; }
        }
    }
}

internal sealed class RemotePod(WebStream socket, CancellationTokenSource stop) : PodConnection(socket.Duplex, stop)
{
    int remaining = 1 << 20;

    private protected override async ValueTask<(int, int?)> Receive(Memory<byte> buffer, CancellationToken token)
    {
        var read = await socket.ReadAsync(buffer, token);
        return (read.Count, read.ExitCode);
    }

    private protected override async ValueTask Send(ReadOnlyMemory<byte> data, int columns, int rows, CancellationToken token)
    {
        if (columns != 0)
        {
            await socket.ResizeAsync((ushort)columns, (ushort)rows, token);
            return;
        }
        if (data.Length > remaining) throw new IOException("Terminal input limit.");
        remaining -= data.Length;
        while (!data.IsEmpty)
        {
            int n = Math.Min(WebStream.MaxChunk, data.Length);
            await socket.WriteAsync(data[..n], token);
            data = data[n..];
        }
    }

    private protected override ValueTask CloseAsync() => socket.DisposeAsync();
}
