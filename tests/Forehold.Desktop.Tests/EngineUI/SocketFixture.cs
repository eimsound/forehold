using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text;

namespace Forehold.Desktop.Tests.EngineUI;

sealed class SocketFixture : IDisposable
{
    internal static readonly string Id = new('a', 64);
    internal static readonly string ImageId = "sha256:" + new string('b', 64);
    readonly Socket? listener;
    readonly CancellationTokenSource close = new();
    readonly Task serving;
    internal readonly ConcurrentQueue<string> Requests = new();
    internal IEnumerable<string> Writes => Requests.Where(r => r.StartsWith("POST ") || r.StartsWith("DELETE "));
    internal Func<string, string?>? Response;
    internal volatile string State = "running";
    internal volatile string Engine = "local-fixture";
    internal volatile string Tag = "public/api:v1";
    internal volatile bool MissingImage, Managed;
    internal volatile int WriteError;
    internal string? Created;
    internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal volatile bool HoldWrite;
    internal volatile string StartedAt = "2026-01-01T00:00:00Z";
    internal volatile string? ExecBody;
    internal volatile string Keys = "";
    internal volatile bool TerminalClosed;
    static readonly string ExecId = new('e', 64);
    Task? terminal, follow;
    internal volatile bool FollowClosed;

    async Task Follow(Stream stream, bool native, CancellationToken token)
    {
        try
        {
            await stream.WriteAsync("HTTP/1.1 200 OK\r\nConnection: close\r\n\r\n"u8.ToArray(), token);
            await stream.WriteAsync(native ? "\u0001\0\0\0\0\0\0\u0006ready\n"u8.ToArray() : "ready\n"u8.ToArray(), token);
            if (await stream.ReadAsync(new byte[1], token) != 0) throw new InvalidDataException();
        }
        catch (IOException) { }
        finally { stream.Dispose(); FollowClosed = true; }
    }

    async Task Terminal(Stream stream, CancellationToken token)
    {
        try
        {
            await stream.WriteAsync("HTTP/1.1 101 Switching Protocols\r\nConnection: Upgrade\r\nUpgrade: tcp\r\n\r\nfixture output"u8.ToArray(), token);
            var buffer = new byte[256];
            while (await stream.ReadAsync(buffer, token) is var count && count > 0)
                Keys += Encoding.UTF8.GetString(buffer, 0, count);
        }
        catch (IOException) { }
        finally { stream.Dispose(); TerminalClosed = true; }
    }

    internal SocketFixture(string path)
    {
        listener = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(path));
        listener.Listen();
        serving = Serve(async token => new NetworkStream(await listener.AcceptAsync(token), true), close.Token);
    }

    internal SocketFixture(Func<CancellationToken, Task<Stream>> accept) => serving = Serve(accept, close.Token);

    async Task Serve(Func<CancellationToken, Task<Stream>> accept, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            var stream = await accept(token);
            bool upgraded = false;
            using var input = new StreamReader(stream, leaveOpen: true);
            try
            {
                if (await input.ReadLineAsync(token) is not { } line) continue;
                var request = line.Split(' ');
                Requests.Enqueue(request[0] + " " + request[1]);
                int length = 0;
                bool chunked = false;
                while (await input.ReadLineAsync(token) is { Length: > 0 } header)
                    if (header.StartsWith("Content-Length: ")) length = int.Parse(header[16..]);
                    else chunked |= header.Contains("chunked", StringComparison.OrdinalIgnoreCase);
                if (request[1].Contains("follow=true"))
                {
                    upgraded = true;
                    follow = Follow(stream, request[1].Contains("/libpod/"), token);
                    continue;
                }
                if (request[1].EndsWith("/exec"))
                {
                    var data = new char[length];
                    await input.ReadBlockAsync(data, token);
                    ExecBody = new(data);
                }
                if (request[1].EndsWith($"/exec/{ExecId}/start"))
                {
                    upgraded = true;
                    terminal = Terminal(stream, token);
                    continue;
                }
                if (chunked)
                {
                    var text = new StringBuilder();
                    while (await input.ReadLineAsync(token) is { } size && size != "0")
                    {
                        var buffer = new char[Convert.ToInt32(size, 16)];
                        await input.ReadBlockAsync(buffer, token);
                        text.Append(buffer);
                        await input.ReadLineAsync(token);
                    }
                    Created = text.ToString();
                }
                var (code, body) = Reply(request[0], request[1]);
                if (HoldWrite && request[0] == "POST") await Release.Task.WaitAsync(token);
                var response = $"HTTP/1.1 {code} Fixture\r\nConnection: close\r\nContent-Length: {body.Length}\r\n\r\n{body}";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(response), token);
            }
            catch (IOException) { /* The UI can cancel a pending request. */ }
            finally { if (!upgraded) stream.Dispose(); }
        }
    }

    (int, string) Reply(string method, string path)
    {
        if (Response?.Invoke(path.Split('?')[0]) is { } data) return (200, data);
        if (path.EndsWith($"/containers/{Id}/json"))
            return (200, $$$"""{"Id":"{{{Id}}}","State":{"Status":"{{{State}}}","Running":true,"StartedAt":"{{{StartedAt}}}"},"Config":{"Tty":true}}""");
        if (path.EndsWith($"/containers/{Id}/exec")) return (201, $$"""{"Id":"{{ExecId}}"}""");
        if (path.EndsWith($"/exec/{ExecId}/json")) return (200, $$"""{"ID":"{{ExecId}}","ContainerID":"{{Id}}","Running":false}""");
        if (path.Contains("/logs?")) return (200, path.Contains("/libpod/") ? "\u0001\0\0\0\0\0\0\u0005hello" : "hello");
        if (method is "DELETE" or "POST")
        {
            if (WriteError != 0) return (WriteError, "private-engine-error");
            if (method == "DELETE" && path.Contains("/images/"))
            {
                MissingImage = true;
                return (200, "[]");
            }
            if (path.Contains("images/create")) return (200, """{"status":"Status: Image is up to date for public/api:v1"}""");
            if (path.Contains("containers/create"))
            {
                State = "created";
                return (201, $$$"""{"Id":"{{{Id}}}","Warnings":["private warning"]}""");
            }
            State = method == "DELETE" ? "" : path.Contains("/stop?") ? "exited" : "running";
            return (204, "");
        }

        var labels = Managed ? """{"PODMAN_SYSTEMD_UNIT":"managed.service"}""" : "{}";
        return path switch
        {
            "/_ping" => (200, ""),
            "/version" => (200, """{"ApiVersion":"1.45"}"""),
            "/v1.45/info" => (200, $$"""{"ID":"{{Engine}}"}"""),
            "/v5.0.0/libpod/info" => (200, $$$"""
                {"version":{"APIVersion":"5.0.0"},"store":{"graphRoot":"/fixture"},
                 "host":{"hostname":"{{{Engine}}}","security":{"rootless":true}} }
                """),
            "/v5.0.0/libpod/images/json?all=true" or "/v1.45/images/json?all=true" => (200, MissingImage ? "[]" : $$"""[{"Id":"{{ImageId}}","RepoTags":["{{Tag}}"]}]"""),
            "/v5.0.0/libpod/containers/json?all=true" or "/v1.45/containers/json?all=true" =>
                (200, State == "" ? "[]" : $$$"""
                    [{"Id":"{{{Id}}}","Names":["/api-gateway"],"Image":"public/api:v1","ImageID":"{{{ImageId}}}","State":"{{{State}}}",
                    "IsInfra":false,"Labels":{{{labels}}}}]
                    """),
            _ => (404, "")
        };
    }

    public void Dispose()
    {
        close.Cancel();
        try { serving.GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { }
        try { terminal?.GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { }
        try { follow?.GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { }
        listener?.Dispose();
        close.Dispose();
    }
}
