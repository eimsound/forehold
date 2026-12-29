using System.Buffers.Binary;
using System.Text;
using System.Text.Json.Nodes;
using System.Net.Sockets;
using Xunit;

namespace Forehold.Service.Tests;

public sealed partial class WebAuthTests
{
    sealed class StreamEngine : IAsyncDisposable
    {
        public static readonly string Id = new('a', 64), Exec = new('b', 64);
        public const string Start = "2026-01-01T00:00:00.123456789Z";
        public static string Attempt => Id + "/" + Start;
        readonly DirectoryInfo dir = Directory.CreateTempSubdirectory("engine-stream-");
        readonly Socket listener = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        readonly CancellationTokenSource stop = new(TimeSpan.FromSeconds(30));
        Task server = Task.CompletedTask;
        public string Path => dir.FullName + "/f.sock";
        public string Kind => Native ? "podman" : "docker";
        public bool Native, Hold;
        public string Started = Start, Name = "demo", Identity = "one", State = "running";
        public string? Command, Size;
        public int LogCalls, Starts, Creates;
        volatile bool attached;
        public readonly TaskCompletionSource Streaming = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ServiceConfig Config => new([Profile.ForTarget(new SocketTarget(Native ? SocketKind.Podman : SocketKind.Docker), Path)]);

        public void Listen()
        {
            listener.Bind(new UnixDomainSocketEndPoint(Path));
            listener.Listen();
            server = Serve(stop.Token);
        }

        async Task Serve(CancellationToken ct)
        {
            var tasks = new List<Task>();
            try
            {
                while (true) tasks.Add(Handle(await listener.AcceptAsync(ct), ct));
            }
            catch (OperationCanceledException) { }
            await Task.WhenAll(tasks);
        }

        // Docker upgrades a POST carrying a body. Read its HTTP/1.1 framing
        // directly so the same socket can carry the subsequent terminal bytes.
        async Task Handle(Socket socket, CancellationToken ct)
        {
            using var wire = new NetworkStream(socket, ownsSocket: true);
            using var reader = new StreamReader(wire, Encoding.ASCII, leaveOpen: true);
            if (await reader.ReadLineAsync(ct) is not { } request) return;
            var uri = request.Split(' ')[1].Split('?');
            var path = uri[0].Replace("/v1.47/", "/").Replace("/v5.0.0/libpod/", "/");
            var query = uri.Length == 2 ? "?" + uri[1] : "";
            int length = 0;
            bool upgrade = false;
            while (await reader.ReadLineAsync(ct) is { Length: > 0 } header)
            {
                if (header.StartsWith("Content-Length: ")) length = int.Parse(header[16..]);
                if (header == "Upgrade: tcp") upgrade = true;
            }
            var payload = new char[length];
            if (length > 0) Assert.Equal(length, await reader.ReadBlockAsync(payload, ct));
            Task Send(string text) => wire.WriteAsync(Encoding.ASCII.GetBytes(text), ct).AsTask();
            var status = "200 OK";
            string body;
            if (path == "/_ping") body = "";
            else if (path == "/version") body = """{"ApiVersion":"1.47"}""";
            else if (path == "/info")
                body = Native ? $$$"""
                    {"version":{"APIVersion":"5.4.2"},"host":{"hostname":"{{{Identity}}}","security":{"rootless":true}},"store":{"graphRoot":"root"}}
                    """ : $$"""{"ID":"{{Identity}}"}""";
            else if (path == "/containers/json")
                body = $$"""[{"Id":"{{Id}}","Names":["{{Name}}"],"State":"{{State}}","Labels":{},"IsInfra":false}]""";
            else if (path == $"/containers/{Id}/json")
                body = $$$"""
                    {"Id":"{{{Id}}}","Name":"{{{Name}}}","Config":{"Tty":false},"State":{"Status":"{{{State}}}","Running":true,"StartedAt":"{{{Started}}}"}}
                    """;
            else if (path == $"/containers/{Id}/exec" && request.StartsWith("POST "))
            {
                Interlocked.Increment(ref Creates);
                Command = new string(payload);
                status = "201 Created";
                body = $$"""{"Id":"{{Exec}}"}""";
            }
            else if (path == $"/exec/{Exec}/json")
                body = $$"""{"ID":"{{Exec}}","ContainerID":"{{Id}}","Running":false,"ExitCode":7}""";
            else if (path == $"/exec/{Exec}/resize" && request.StartsWith("POST "))
            {
                Size = query;
                status = Native ? "201 Created" : "204 No Content";
                body = "";
            }
            else if (path == $"/exec/{Exec}/start" && request.StartsWith("POST "))
            {
                Interlocked.Increment(ref Starts);
                Assert.True(upgrade);
                attached = true;
                await Send("HTTP/1.1 101 Switching Protocols\r\nConnection: Upgrade\r\nUpgrade: tcp\r\n\r\n");
                try
                {
                    if (Command!.Contains("\"Tty\":false", StringComparison.Ordinal))
                        await wire.WriteAsync(new byte[] { 1, 0, 0, 0, 0, 0, 0, 3, 97, 98, 99 }, ct);
                    else if (Hold) await Disconnect(wire, ct);
                    else
                    {
                        var input = new byte[3];
                        await wire.ReadExactlyAsync(input, ct);
                        await wire.WriteAsync(input, ct);
                    }
                }
                finally { Closed.TrySetResult(); }
                return;
            }
            else if (path == $"/containers/{Id}/logs")
            {
                Interlocked.Increment(ref LogCalls);
                Assert.Equal("?stdout=true&stderr=true&follow=true&tail=0", query);
                async Task Frame(byte channel, byte[] data)
                {
                    byte[] frame = new byte[8 + data.Length];
                    frame[0] = channel;
                    BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(4), data.Length);
                    data.CopyTo(frame, 8);
                    await wire.WriteAsync(frame, ct);
                }
                attached = true;
                await Send("HTTP/1.1 200 OK\r\nConnection: close\r\n\r\n");
                if (Hold)
                {
                    try { await Disconnect(wire, ct); }
                    finally { Closed.TrySetResult(); }
                    return;
                }
                foreach (var value in Encoding.UTF8.GetBytes("你好\r\npa\e[31mss"))
                    await Frame(1, [value]);
                await Frame(2, "warning\n"u8.ToArray());
                foreach (var text in new[] { "word=leak\n-----BE", "GIN PRIVATE KEY-----\nle", "ak\n-----EN",
                    "D PRIVATE KEY-----\nvisible\n\e]52;c;le", "ak\aok\n", new string('x', 2049), "leak\nleak" })
                {
                    await Frame(1, Encoding.UTF8.GetBytes(text));
                    if (text.StartsWith("GIN")) await Frame(2, "leak\n"u8.ToArray());
                }
                await Frame(2, "unfinished-leak"u8.ToArray());
                return;
            }
            else throw new InvalidOperationException();
            await Send($"HTTP/1.1 {status}\r\nConnection: close\r\nContent-Length: {body.Length}\r\n\r\n{body}");
            // Wait until the runtime's post-upgrade attempt check has its
            // response before testing cancellation of a blocked read.
            if (attached && path == $"/containers/{Id}/json") Streaming.TrySetResult();
        }

        static async Task Disconnect(Stream wire, CancellationToken ct)
        {
            try { Assert.Equal(0, await wire.ReadAsync(new byte[1], ct)); }
            catch (IOException e) when (e.InnerException is SocketException
                { SocketErrorCode: SocketError.ConnectionReset or SocketError.ConnectionAborted }) { }
        }

        public async ValueTask DisposeAsync()
        {
            stop.Cancel();
            listener.Dispose();
            await server.WaitAsync(Bound);
            stop.Dispose();
            dir.Delete(true);
        }
    }

    sealed class StreamCalls(Func<string, JsonObject, int, Task<JsonObject>> send, StreamEngine fixture)
    {
        public string Session = "";
        public Task<JsonObject> Call(string action, JsonObject? body = null, int status = 200)
        {
            body ??= new();
            if (action != "open") body["session"] = Session;
            return send(action, body, status);
        }

        public async Task<JsonArray> Select()
        {
            var open = await Call("open", new() { ["kind"] = fixture.Kind, ["path"] = fixture.Path });
            Session = open["session"]!.ToString();
            await Call("containers");
            var overview = await Call("overview", new() { ["id"] = StreamEngine.Id });
            Assert.Contains(StreamEngine.Attempt, overview.ToString());
            return open["scopes"]!.AsArray();
        }

        public Task<JsonObject> Follow(int status = 200) =>
            Call("follow", new() { ["attempt"] = StreamEngine.Attempt }, status);

        public Task<JsonObject> Review(int status = 200, string shell = "/bin/bash") =>
            Call("exec-review", new() { ["attempt"] = StreamEngine.Attempt, ["shell"] = shell }, status);

        public Task<JsonObject> Confirm(JsonObject preview, int status = 200) =>
            Call("exec-confirm", new() { ["review"] = preview["review"]!.ToString(),
                ["confirmation"] = preview["confirmation"]!.ToString() }, status);
    }

    StreamCalls BrowserEngine(string cookie, StreamEngine fixture) => new(async (action, body, status) =>
    {
        using var result = await Post("/workspace/engine/" + action, status, cookie, body.ToJsonString());
        return status == 200 ? JsonNode.Parse(await result.Content.ReadAsStringAsync())!.AsObject() : new();
    }, fixture);
}
