using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace Forehold.Clusters.Tests;

public class NativeStreamTests
{
    [Theory]
    [InlineData("v5.channel.k8s.io")]
    [InlineData("v4.channel.k8s.io")]
    public async Task RawLogsFollowAndExec(string protocol)
    {
        await using var api = new MockApi();
        await api.ActivateAsync();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = stop.Token;
        const string raw = "secret=abc\n-----BEGIN PRIVATE KEY-----\n中文\n";
        api.Respond = async c =>
        {
            if (c.Request.Url!.AbsolutePath.EndsWith("/log"))
            {
                Assert.Equal("true", c.Request.QueryString["previous"]);
                Assert.Equal("3", c.Request.QueryString["tailLines"]);
                return raw;
            }
            if (!c.Request.IsWebSocketRequest) return NativeTests.Pod;
            Assert.Equal("Bearer plain", c.Request.Headers["Authorization"]);
            Assert.Equal(["echo", "a b"], c.Request.QueryString.GetValues("command")!);
            using var ws = (await c.AcceptWebSocketAsync(protocol)).WebSocket;
            if (c.Request.QueryString["tty"] == "true")
            {
                var resize = await Message(ws, ct);
                Assert.Equal(4, resize[0]);
                Assert.Equal("""{"Width":120,"Height":40}""", Encoding.UTF8.GetString(resize[1..]));
                Assert.Equal(new byte[] { 0, 65 }, await Message(ws, ct));
            }
            await ws.SendAsync(new byte[] { 1, 66 }, WebSocketMessageType.Binary, true, ct);
            var status = Encoding.UTF8.GetBytes("\u0003" + """{"status":"Failure","details":{"causes":[{"reason":"ExitCode","message":"42"}]}}""");
            await ws.SendAsync(status, WebSocketMessageType.Binary, true, ct);
            await ExecWebSocket.CloseAsync(ws, ct);
            return "";
        };
        var q = new Request { Name = "p", Namespace = "n", Uid = "u", Container = "app", Attempt = new() { Restarts = 2 } };
        LogOptions logs = new(3, 30, true, true);
        Assert.Equal(raw, System.Text.Encoding.UTF8.GetString((await api.Client.ReadLogsAsync(q, logs, ct)).Log.Span));
        q.Attempt.Restarts = 5;
        Assert.Equal(State.Changed, (await api.Client.ReadLogsAsync(q, logs, ct)).State);
        PodStreamOpen open = new() { Name = "p", Namespace = "n", Uid = "u", Container = "app", Mode = PodStreamMode.Follow, Restarts = 2 };
        using var follow = PodStreamClient.CreateInProcess(api.Client, logs: logs);
        Assert.Equal(State.Ok, await follow.OpenAsync(open, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => follow.WriteAsync(new byte[] { 1 }, null, ct).AsTask());
        Assert.Equal(raw, System.Text.Encoding.UTF8.GetString((await follow.ReadAsync(ct)).Data.Span));
        Assert.Equal(State.Ok, (await follow.ReadAsync(ct)).End);
        open.Mode = PodStreamMode.NoStream;
        foreach (bool tty in new[] { true, false })
        {
            using var terminal = PodStreamClient.CreateInProcess(api.Client, ["echo", "a b"], tty);
            Assert.True(await terminal.OpenAsync(open, ct) == State.Ok, terminal.Diagnostic);
            if (tty)
            {
                await terminal.WriteAsync(default, PodStreamClient.Size(120, 40), ct);
                await terminal.WriteAsync(new byte[] { 65 }, null, ct);
            }
            Assert.Equal("B", System.Text.Encoding.UTF8.GetString((await terminal.ReadAsync(ct)).Data.Span));
            Assert.Equal(42, (await terminal.ReadAsync(ct)).ExitCode);
        }
    }

    static async Task<byte[]> Message(WebSocket socket, CancellationToken ct)
    {
        byte[] bytes = new byte[65536];
        var frame = await socket.ReceiveAsync(bytes.AsMemory(), ct);
        Assert.True(frame.EndOfMessage);
        return bytes[..frame.Count];
    }

    static async Task<string> Headers(Stream stream, CancellationToken ct)
    {
        var builder = new StringBuilder();
        byte[] one = new byte[1];
        while (true)
        {
            await stream.ReadExactlyAsync(one, ct);
            builder.Append((char)one[0]);
            if (one[0] == 10 && builder.ToString().EndsWith("\r\n\r\n")) return builder.ToString();
        }
    }

    static Task Respond(Stream stream, string text, CancellationToken ct) =>
        stream.WriteAsync(Encoding.UTF8.GetBytes(text), ct).AsTask();

    const string Ok = "HTTP/1.1 200 OK\r\nContent-Length: 12\r\nConnection: close\r\n\r\n{\"items\":[]}";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExplicitProxyAndMutualTls(bool tls)
    {
        await using var api = new MockApi();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = stop.Token;
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        proxy.Start();
        using var key = RSA.Create(2048);
        CertificateRequest request = new("CN=kube.test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        SubjectAlternativeNameBuilder san = new();
        san.AddDnsName("kube.test");
        request.CertificateExtensions.Add(san.Build());
        using var server = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        using var clientKey = ECDsa.Create();
        CertificateRequest csr = new("CN=client", clientKey, HashAlgorithmName.SHA256);
        using var client = csr.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        File.WriteAllText(Path.Combine(api.Dir.FullName, "roots"), client.ExportCertificatePem() + "\n" + server.ExportCertificatePem());
        File.WriteAllText(Path.Combine(api.Dir.FullName, "cert"), client.ExportCertificatePem());
        File.WriteAllText(Path.Combine(api.Dir.FullName, "key"), clientKey.ExportPkcs8PrivateKeyPem());
        await api.ActivateAsync("{client-certificate: cert, client-key: key, token: plain}",
            $"proxy-url: http://{proxy.LocalEndpoint}\n    certificate-authority: roots\n    tls-server-name: kube.test",
            tls ? "https://kube.invalid" : "http://kube.invalid");
        var pending = api.Client.CallAsync(NativeTests.List(), ct);
        using var tcp = await proxy.AcceptTcpClientAsync(ct);
        var network = tcp.GetStream();
        var headers = await Headers(network, ct);
        if (tls)
        {
            Assert.StartsWith("CONNECT kube.invalid:443", headers);
            await Respond(network, "HTTP/1.1 200 Connection established\r\n\r\n", ct);
            using var ssl = new SslStream(network, false, (_, cert, _, _) => cert?.GetCertHashString() == client.Thumbprint);
            await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = server, ClientCertificateRequired = true }, ct);
            Assert.True(ssl.IsMutuallyAuthenticated);
            Assert.Equal("kube.test", ssl.TargetHostName);
            Assert.Contains("Authorization: Bearer plain", await Headers(ssl, ct));
            await Respond(ssl, Ok, ct);
        }
        else
        {
            Assert.StartsWith("GET http://kube.invalid/api/v1/namespaces/n/pods", headers);
            await Respond(network, Ok, ct);
        }
        var result = await pending;
        Assert.True(result.State == State.Ok, result.Diagnostic);
    }

    [Theory]
    [InlineData("reset")]
    [InlineData("replace")]
    [InlineData("stop")]
    [InlineData("dispose")]
    public async Task PortForwardRoundTripAndTeardown(string action)
    {
        await using var api = new MockApi();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = stop.Token;
        using var remote = new TcpListener(IPAddress.Loopback, 0);
        remote.Start();
        string pod = NativeTests.Pod;
        int upgrades = 0;
        async Task Serve()
        {
            while (!ct.IsCancellationRequested)
            {
                var tcp = await remote.AcceptTcpClientAsync(ct);
                var network = tcp.GetStream();
                var request = await Headers(network, ct);
                if (request.Contains("/portforward?"))
                {
                    _ = ServeUpgrade(tcp, request, ++upgrades, action == "reset", ct);
                }
                else
                {
                    using var dispose = tcp;
                    var body = Volatile.Read(ref pod);
                    await Respond(network, $"HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Length: {body.Length}\r\n\r\n{body}", ct);
                }
            }
        }
        await api.ActivateAsync(url: $"http://{remote.LocalEndpoint}");
        var serverTask = Serve();
        var source = new Reference { Kind = "Pod", Namespace = "n", Name = "p", Uid = "u" };
        var choice = Assert.Single((await api.Client.ResolveAsync(source, 80, ct)).Choices);
        var started = await api.Client.StartForwardAsync(choice, ct: ct);
        Assert.True(started.State == State.Ok, started.Diagnostic);
        Assert.Equal(State.Ok, (await api.Client.MonitorForwardAsync(started.Token, ct)).State);
        await probeClosed.Task.WaitAsync(ct);
        if (action == "reset")
        {
            using (var aborted = new TcpClient())
            {
                await aborted.ConnectAsync(started.Address, (int)started.LocalPort, ct);
                await aborted.GetStream().WriteAsync("abort"u8.ToArray(), ct);
                await firstReceived.Task.WaitAsync(ct);
                aborted.LingerState = new LingerOption(true, 0);
            }
            await firstClosed.Task.WaitAsync(ct);
            Assert.Equal(State.Ok, (await api.Client.MonitorForwardAsync(started.Token, ct)).State);
        }
        using var local = new TcpClient();
        await local.ConnectAsync(started.Address, (int)started.LocalPort, ct);
        await local.GetStream().WriteAsync("hello"u8.ToArray(), ct);
        byte[] data = new byte[5];
        await local.GetStream().ReadExactlyAsync(data, ct);
        Assert.Equal("hello", Encoding.ASCII.GetString(data));
        await sessionEnded.Task.WaitAsync(ct);
        if (action == "dispose") api.Client.Dispose();
        else if (action == "replace") Volatile.Write(ref pod, pod.Replace("\"uid\":\"u\"", "\"uid\":\"other\""));
        else Assert.Equal(State.Stopped, (await api.Client.StopForwardAsync(started.Token, ct)).State);
        if (action == "replace")
        {
            Reply status;
            do
            {
                await Task.Delay(50, ct);
                status = await api.Client.MonitorForwardAsync(started.Token, ct);
            } while (status.State == State.Ok);
            Assert.Equal(State.Changed, status.State);
        }
        using var again = new TcpListener(IPAddress.Loopback, (int)started.LocalPort);
        again.Start();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => serverTask);
    }

    readonly TaskCompletionSource probeClosed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TaskCompletionSource firstReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TaskCompletionSource firstClosed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TaskCompletionSource sessionEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);

    async Task ServeUpgrade(TcpClient tcp, string request, int number, bool reset, CancellationToken ct)
    {
        try
        {
            var stream = tcp.GetStream();
            Assert.Contains(PortTunnel.Protocol, request);
            var key = request.Split("\r\n").Single(s => s.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase)).Split(':')[1].Trim();
            var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
            await Respond(stream, $"HTTP/1.1 101 Switching Protocols\r\nConnection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Accept: {accept}\r\nSec-WebSocket-Protocol: {PortTunnel.Protocol}\r\n\r\n", ct);
            using var ws = WebSocket.CreateFromStream(stream, true, null, Timeout.InfiniteTimeSpan);
            if (number == 1)
            {
                var close = await ws.ReceiveAsync(new byte[32].AsMemory(), ct);
                Assert.Equal(WebSocketMessageType.Close, close.MessageType);
                probeClosed.TrySetResult();
                return;
            }
            using MemoryStream headers = new();
            foreach (uint id in new uint[] { 1, 3 })
            {
                var syn = await Message(ws, ct);
                Assert.Equal(0x80030001u, BinaryPrimitives.ReadUInt32BigEndian(syn));
                Assert.Equal(id, BinaryPrimitives.ReadUInt32BigEndian(syn.AsSpan(8)));
                headers.Write(syn.AsSpan(18));
                if (id == 1) Assert.Equal(new byte[] { 0, 0, 0, 1, 1, 0, 0, 0 }, await Message(ws, ct));
            }
            headers.Position = 0;
            using var z = new ZLibStream(headers, CompressionMode.Decompress);
            using var reader = new StreamReader(z);
            var decoded = await reader.ReadToEndAsync(ct);
            Assert.Contains("error", decoded);
            Assert.Contains("data", decoded);
            Assert.Contains("80", decoded);
            var bytes = await Message(ws, ct);
            Assert.Equal(3u, BinaryPrimitives.ReadUInt32BigEndian(bytes));
            if (number == 2 && reset)
            {
                firstReceived.TrySetResult();
                try { await Message(ws, ct); }
                catch (WebSocketException) { }
                firstClosed.TrySetResult();
                return;
            }
            // The tunnel is a byte stream. A peer can split a frame even inside its header.
            await ws.SendAsync(bytes.AsMemory(0, 5), WebSocketMessageType.Binary, true, ct);
            await ws.SendAsync(bytes.AsMemory(5), WebSocketMessageType.Binary, true, ct);
            sessionEnded.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        }
        catch (Exception e)
        {
            probeClosed.TrySetException(e);
            if (reset)
            {
                firstReceived.TrySetException(e);
                firstClosed.TrySetException(e);
            }
            sessionEnded.TrySetException(e);
        }
        finally { tcp.Dispose(); }
    }

    [Theory]
    [InlineData(Operation.Logs)]
    [InlineData(Operation.CheckedLogs)]
    public async Task LegacyLogReadsAreBoundedEvenIfServerIgnoresLimit(Operation operation)
    {
        await using var api = new MockApi();
        await api.ActivateAsync();
        const int limit = 256 * 1024;
        var body = new string('a', limit);
        api.Respond = c =>
        {
            if (!c.Request.Url!.AbsolutePath.EndsWith("/log")) return Task.FromResult(NativeTests.Pod);
            Assert.Equal("1000", c.Request.QueryString["tailLines"]);
            Assert.Equal("262145", c.Request.QueryString["limitBytes"]);
            return Task.FromResult(body);
        };
        var request = new Request { Operation = operation, Namespace = "n", Name = "p", Uid = "u", Container = "app" };
        if (operation == Operation.CheckedLogs) request.Attempt = new() { Restarts = 2 };
        Assert.Equal(body, System.Text.Encoding.UTF8.GetString((await api.Client.CallAsync(request)).Log.Span));
        body += "overflow";
        var result = await api.Client.CallAsync(request);
        Assert.Equal(State.Limit, result.State);
        Assert.Contains("truncated", result.Diagnostic);
    }

    [Theory]
    [InlineData(403)]
    [InlineData(404)]
    public async Task DirectOwnerLogsDoNotRequireReplicaSetAccess(int code)
    {
        await using var api = new MockApi();
        await api.ActivateAsync();
        api.Respond = c =>
        {
            var path = c.Request.Url!.AbsolutePath;
            if (path.EndsWith("/replicasets")) c.Response.StatusCode = code;
            return Task.FromResult(path.EndsWith("/pods") ? "{\"items\":[" + NativeTests.Pod + "]}" :
                path.EndsWith("/log") ? "direct" : NativeTests.Pod);
        };
        var result = await api.Client.AggregateLogsAsync("n", "app", new(), ownerUid: "parent");
        Assert.Equal("direct", System.Text.Encoding.UTF8.GetString(Assert.Single(result).Result.Log.Span));
    }
}
