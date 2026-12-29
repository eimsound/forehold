using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using static Forehold.Clusters.Fields;

namespace Forehold.Clusters;

public record LogOptions(long? TailLines = null, long? SinceSeconds = null, bool Timestamps = false, bool Previous = false);
public record PodLog(Reference Pod, Reply Result);

public sealed partial class ClusterClient
{
    public Task<Reply> ReadLogsAsync(Request pod, LogOptions options, CancellationToken ct = default) =>
        RunAsync((s, token) => s.Streams.LogsAsync(pod.Clone(), options, token), ct);

    public async Task<IReadOnlyList<PodLog>> AggregateLogsAsync(string ns, string container, LogOptions options,
        string labelSelector = "", string ownerUid = "", CancellationToken ct = default)
    {
        var s = Session;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, s.Lifetime);
        var token = lifetime.Token;
        var owners = new HashSet<string> { ownerUid };
        if (ownerUid != "")
        {
            try
            {
                var sets = await s.Http.JsonAsync(Collection("apps", "v1", "replicasets", ns), token);
                foreach (var set in sets.Items("items"))
                    if ((set?["metadata"]).Items("ownerReferences").Any(x => x.S("uid") == ownerUid)) owners.Add(set!["metadata"].S("uid"));
            }
            catch (KubeError ex) when (ex.State is State.Denied or State.Missing)
            {
                // Direct Pod owners still match without Deployment -> ReplicaSet expansion.
            }
        }
        var list = await s.Http.JsonAsync(Collection("", "v1", "pods", ns) + "?labelSelector=" + Uri.EscapeDataString(labelSelector), token);
        List<PodLog> result = [];
        foreach (var item in list.Items("items"))
        {
            var m = item?["metadata"];
            if (ownerUid != "" && !m.Items("ownerReferences").Any(o => owners.Contains(o.S("uid")))) continue;
            var pod = KubeProjection.Ref(m);
            pod.Kind = "Pod";
            var request = new Request { Namespace = ns, Name = pod.Name, Uid = pod.Uid, Container = container };
            try { result.Add(new(pod, await s.Streams.LogsAsync(request, options, token))); }
            catch (Exception ex) when (!token.IsCancellationRequested) { result.Add(new(pod, KubeError.Failure(ex))); }
        }
        return result;
    }
}

internal sealed class KubeStreams(KubeTransport http)
{
    internal static string Pod(string ns, string name) => "/api/v1/namespaces/" + Segment(ns) + "/pods/" + Segment(name);

    internal async Task<JsonNode> VerifyAsync(string path, string uid, CancellationToken ct, string container = "", LogAttempt? attempt = null)
    {
        if (uid == "") throw new InvalidDataException("Expected Pod UID");
        var pod = await http.JsonAsync(path, ct);
        pod.Verify(uid);
        if (attempt != null)
        {
            var statuses = pod["status"].Items(attempt.Init ? "initContainerStatuses" : "containerStatuses");
            var c = statuses.FirstOrDefault(x => x.S("name") == container);
            if (c == null || attempt.HasRestarts && c.Number("restartCount") != attempt.Restarts ||
                attempt.RuntimeId != "" && attempt.RuntimeId != c.S("containerID") ||
                attempt.LastRuntimeId != "" && attempt.LastRuntimeId != (c["lastState"]?["terminated"]).S("containerID"))
                throw new KubeError(State.Changed, $"Changed container attempt for {container}");
        }
        return pod;
    }

    internal async Task<HttpResponseMessage> OpenLogsAsync(Request q, LogOptions options, bool follow, CancellationToken ct, int? byteLimit = null)
    {
        var path = Pod(q.Namespace, q.Name);
        await VerifyAsync(path, q.Uid, ct, q.Container, q.Attempt);
        string query = "?container=" + Uri.EscapeDataString(q.Container);
        if (q.Previous || options.Previous) query += "&previous=true";
        if (follow) query += "&follow=true";
        if (options.Timestamps) query += "&timestamps=true";
        if (options.TailLines != null) query += "&tailLines=" + options.TailLines;
        if (byteLimit != null) query += "&limitBytes=" + (byteLimit.Value + 1);
        if (options.SinceSeconds != null) query += "&sinceSeconds=" + options.SinceSeconds;
        return await http.SendAsync(path + "/log" + query, ct, accept: "text/plain");
    }

    internal async Task<Reply> LogsAsync(Request q, LogOptions options, CancellationToken ct, int? byteLimit = null)
    {
        using var response = await OpenLogsAsync(q, options, false, ct, byteLimit);
        ReadOnlyMemory<byte> log;
        if (byteLimit is int limit)
        {
            // Enforce the budget even if a proxy or API server ignores limitBytes.
            var stream = await response.Content.ReadAsStreamAsync(ct);
            var buffer = new byte[limit + 1];
            var count = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct);
            if (count > limit) return new() { State = State.Limit, Diagnostic = $"Log truncated at {limit} bytes" };
            log = buffer.AsMemory(0, count);
        }
        else log = await response.Content.ReadAsByteArrayAsync(ct);
        await VerifyAsync(Pod(q.Namespace, q.Name), q.Uid, ct, q.Container, q.Attempt);
        return new() { State = State.Ok, Log = log };
    }

    internal async Task<ClientWebSocket> ExecAsync(Request q, string[] command, bool tty, CancellationToken ct)
    {
        string path = Pod(q.Namespace, q.Name);
        await VerifyAsync(path, q.Uid, ct, q.Container, q.Attempt);
        var query = $"?container={Uri.EscapeDataString(q.Container)}&stdout=true" +
            (tty ? "&stdin=true&tty=true&stderr=false" : "&stdin=false&tty=false&stderr=true") +
            string.Concat(command.Select(arg => "&command=" + Uri.EscapeDataString(arg)));
        try { return await http.SocketAsync(path + "/exec" + query, ["v5.channel.k8s.io", "v4.channel.k8s.io"], ct); }
        catch (KubeError e) when (e.State is State.Unsupported or State.Invalid)
        {
            return await http.SocketAsync(path + "/exec" + query, ["v4.channel.k8s.io"], ct);
        }
    }
}

internal sealed class KubeChannel : IDisposable
{
    readonly CancellationTokenSource stop;
    readonly CancellationTokenRegistration close;
    readonly SemaphoreSlim send = new(1);
    HttpResponseMessage? response;
    ClientWebSocket? socket;
    Stream? stream;

    internal KubeChannel(CancellationToken lifetime)
    {
        stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        close = stop.Token.Register(() => { socket?.Dispose(); response?.Dispose(); });
    }

    internal async Task OpenAsync(KubeStreams streams, PodStreamOpen open, string[]? command, bool tty, LogOptions options, CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, stop.Token);
        var ct = linked.Token;
        var q = new Request { Namespace = open.Namespace, Name = open.Name, Uid = open.Uid, Container = open.Container };
        if (open.HasRestarts || open.RuntimeId != "")
        {
            q.Attempt = new() { RuntimeId = open.RuntimeId };
            if (open.HasRestarts) q.Attempt.Restarts = open.Restarts;
        }
        if (command == null && open.Mode == PodStreamMode.Follow)
        {
            response = await streams.OpenLogsAsync(q, options, true, ct);
            stream = await response.Content.ReadAsStreamAsync(ct);
        }
        else
        {
            if (command == null)
            {
                tty = true;
                command = open.Mode switch { PodStreamMode.Sh => ["/bin/sh"], PodStreamMode.Bash => ["/bin/bash"],
                    _ => throw new InvalidDataException("Expected shell or command argv") };
            }
            if (command.Length == 0) throw new InvalidDataException("Empty command");
            socket = await streams.ExecAsync(q, command, tty, ct);
            if (tty && open.Size != null) await WriteAsync(default, open.Size, ct);
        }
    }

    internal async ValueTask WriteAsync(ReadOnlyMemory<byte> data, PodStreamSize? size, CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, stop.Token);
        if (socket == null) throw new InvalidOperationException("Log streams do not accept input");
        if (size != null) data = JsonSerializer.SerializeToUtf8Bytes(new TerminalSize(size.Columns, size.Rows), KubeJson.Default.TerminalSize);
        var buffer = new byte[1 + data.Length];
        buffer[0] = size == null ? (byte)0 : (byte)4;
        data.CopyTo(buffer.AsMemory(1));
        await send.WaitAsync(linked.Token);
        try { await socket.SendAsync(buffer.AsMemory(), WebSocketMessageType.Binary, true, linked.Token); }
        finally { send.Release(); }
    }

    internal async ValueTask<PodStreamFrame> ReadAsync(CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, stop.Token);
        var ct = linked.Token;
        var buffer = new byte[PodStreamClient.Chunk];
        try
        {
            if (stream != null)
            {
                int count = await stream.ReadAsync(buffer, ct);
                return count == 0 ? new() { End = State.Ok } : new() { Data = buffer.AsMemory(0, count) };
            }
            while (true)
            {
                using var message = new MemoryStream();
                ValueWebSocketReceiveResult frame;
                do
                {
                    frame = await socket!.ReceiveAsync(buffer.AsMemory(), ct);
                    if (frame.MessageType == WebSocketMessageType.Close) return new() { End = State.Interrupted };
                    message.Write(buffer, 0, frame.Count);
                } while (!frame.EndOfMessage);
                if (message.Length < 2) continue;
                var bytes = message.GetBuffer();
                int length = (int)message.Length - 1;
                if (bytes[0] is 1 or 2) return new() { Data = bytes.AsMemory(1, length), Channel = bytes[0] };
                if (bytes[0] != 3) continue;
                var status = JsonNode.Parse(bytes.AsSpan(1, length));
                if (status.S("status") == "Success") return new() { End = State.Ok, ExitCode = 0 };
                var cause = (status?["details"]).Items("causes").FirstOrDefault(x => x.S("reason") == "ExitCode");
                if (int.TryParse(cause.S("message"), out int exit)) return new() { End = State.Ok, ExitCode = exit };
                return new() { End = State.Unavailable, Diagnostic = status.S("message") };
            }
        }
        catch (Exception e) when (e is IOException or WebSocketException) { return new() { End = State.Interrupted, Diagnostic = e.Message }; }
    }

    public void Dispose()
    {
        stop.Cancel();
        close.Dispose();
        socket?.Dispose();
        response?.Dispose();
        stop.Dispose();
    }
}
