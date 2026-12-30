using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Forehold.Connections;
using Xunit;

namespace Forehold.Desktop.Tests.ClusterUI;

// The in-process client talks only to this disposable TLS loopback API.
sealed class PodStreamFixture : IDisposable
{
    const string Pods = "/api/v1/namespaces/demo/pods";
    const string Pod = """
        {"apiVersion":"v1","kind":"Pod","metadata":{"namespace":"demo","name":"web-0","uid":"uid-a","resourceVersion":"7"},
         "spec":{"containers":[{"name":"app"}]},"status":{"phase":"Running","containerStatuses":[
         {"name":"app","containerID":"cri://current","restartCount":2,"state":{"running":{}},
          "lastState":{"terminated":{"containerID":"cri://previous"}}}]}}
        """;
    readonly TcpListener listener = new(IPAddress.Loopback, 0);
    readonly CancellationTokenSource stop = new();
    readonly X509Certificate2 cert;
    readonly Task server;
    internal readonly ConcurrentQueue<string> Requests = new();
    internal readonly Profile Profile;
    internal volatile bool Changed, Closed, Hold;
    internal volatile string Input = "", Eviction = "";
    internal int Watching;
    internal Func<string, string, string, (int Status, string Body)>? Workloads;
    internal readonly TaskCompletionSource PushReplacement = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal PodStreamFixture(string path)
    {
        using var key = ECDsa.Create();
        var csr = new CertificateRequest("CN=fixture", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        csr.CertificateExtensions.Add(names.Build());
        cert = csr.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        listener.Start();
        Profile = Profile.ForTarget(new KubeconfigTarget(), path, "dev");
        var ca = Convert.ToBase64String(Encoding.ASCII.GetBytes(cert.ExportCertificatePem()));
        File.WriteAllText(path, $$"""
            apiVersion: v1
            kind: Config
            clusters:
            - name: fixture
              cluster: {server: 'https://{{listener.LocalEndpoint}}', certificate-authority-data: '{{ca}}'}
            users:
            - name: example
              user: {token: synthetic-fixture}
            contexts:
            - name: dev
              context: {cluster: fixture, user: example, namespace: demo}
            """);
        server = Serve(stop.Token);
    }

    async Task Serve(CancellationToken token)
    {
        List<Task> clients = [];
        try
        {
            while (true) clients.Add(Respond(await listener.AcceptTcpClientAsync(token), token));
        }
        catch (OperationCanceledException) { }
        await Task.WhenAll(clients);
    }

    async Task Respond(TcpClient client, CancellationToken token)
    {
        using var socket = client;
        await using var tls = new SslStream(client.GetStream());
        // A workspace can be retired before its lazy Watch has completed TLS.
        try { await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = cert }, token); }
        catch (IOException) { return; }
        using var reader = new StreamReader(tls, Encoding.ASCII, leaveOpen: true);
        string? line1;
        try { line1 = await reader.ReadLineAsync(token); }
        // The read-only lease can end between TLS setup and the first Watch request.
        catch (IOException e) when (e.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionReset })
        { return; }
        if (line1 == null) return;
        var request = line1.Split(' ')[1];
        Requests.Enqueue(request);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        while (await reader.ReadLineAsync(token) is { Length: > 0 } line)
        {
            var parts = line.Split(':', 2);
            headers[parts[0]] = parts[1].Trim();
        }
        var payload = new char[headers.TryGetValue("Content-Length", out var length) ? int.Parse(length) : 0];
        if (payload.Length > 0) await reader.ReadBlockAsync(payload, token);
        if (request == Pods + "/web-0/eviction")
        {
            Eviction = new string(payload);
            await tls.WriteAsync("HTTP/1.1 201 Created\r\nConnection: close\r\n\r\n{}"u8.ToArray(), token);
            return;
        }
        if (Workloads != null && request.StartsWith("/apis/apps/v1"))
        {
            var (status, json) = Workloads(line1.Split(' ')[0], request, new string(payload));
            try
            {
                await tls.WriteAsync(Encoding.UTF8.GetBytes($"HTTP/1.1 {status} Fixture\r\nConnection: close\r\nContent-Type: application/json\r\n\r\n{json}"), token);
            }
            catch (IOException) when (request.Contains("watch=true")) { }
            return;
        }
        if (request.StartsWith("/api/v1/namespaces?"))
        {
            await tls.WriteAsync("HTTP/1.1 403 Forbidden\r\nConnection: close\r\n\r\n{}"u8.ToArray(), token);
            return;
        }
        if (request.Contains("/pods?") && request.Contains("watch=true"))
        {
            Interlocked.Increment(ref Watching);
            try
            {
                await tls.WriteAsync("HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Type: application/json\r\n\r\n"u8.ToArray(), token);
                var eof = tls.ReadAsync(new byte[1], token).AsTask();
                if (await Task.WhenAny(eof, PushReplacement.Task) == PushReplacement.Task)
                {
                    var replaced = Pod.Replace("uid-a", "uid-b").Replace("cri://current", "cri://next")
                        .Replace("\"resourceVersion\":\"7\"", "\"resourceVersion\":\"8\"");
                    var message = $$"""{"type":"MODIFIED","object":{{replaced}}}""";
                    await tls.WriteAsync(Encoding.UTF8.GetBytes(message + "\n"), token);
                }
                Assert.Equal(0, await eof);
            }
            catch (IOException) { }
            finally { Interlocked.Decrement(ref Watching); }
            return;
        }
        if (Hold && request == Pods + "/web-0")
        {
            await UntilClosed(tls, token);
            return;
        }
        if (request.StartsWith(Pods + "/web-0/exec?"))
        {
            bool tty = request.Contains("tty=true");
            Assert.Contains(tty ? "command=%2Fbin%2Fbash" : "command=echo&command=session%20key", request);
            Assert.Contains("container=app", request);
            if (!tty) Assert.Contains("stderr=true", request);
            var key = headers["Sec-WebSocket-Key"] + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
            var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key)));
            await tls.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 101 Switching Protocols\r\nConnection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Accept: {accept}\r\nSec-WebSocket-Protocol: v5.channel.k8s.io\r\n\r\n"), token);
            using var ws = WebSocket.CreateFromStream(tls, true, "v5.channel.k8s.io", Timeout.InfiniteTimeSpan);
            if (!tty)
            {
                await ws.SendAsync("\u0001token=value"u8.ToArray(), WebSocketMessageType.Binary, true, token);
                await ws.SendAsync("\u0002secret=error"u8.ToArray(), WebSocketMessageType.Binary, true, token);
                await ws.SendAsync("\u0003{\"status\":\"Failure\",\"details\":{\"causes\":[{\"reason\":\"ExitCode\",\"message\":\"7\"}]}}"u8.ToArray(), WebSocketMessageType.Binary, true, token);
                await ExecWebSocket.CloseAsync(ws, token);
                return;
            }
            var buf = new byte[256];
            async Task<string> Next() => Encoding.ASCII.GetString(buf, 0, (await ws.ReceiveAsync(buf.AsMemory(), token)).Count);
            Assert.Equal("\u0004{\"Width\":80,\"Height\":24}", await Next());
            await ws.SendAsync("\u0001fixture output"u8.ToArray(), WebSocketMessageType.Binary, true, token);
            try
            {
                while (await Next() is { Length: > 0 } frame)
                    if (frame[0] == 0) Input += frame[1..];
            }
            catch (WebSocketException) { }
            finally { Closed = true; }
            return;
        }
        var follow = request.StartsWith(Pods + "/web-0/log?") && request.Contains("follow=true");
        var body = request.Split('?')[0] switch
        {
            "/api/v1" => """{"groupVersion":"v1","resources":[{"name":"pods","kind":"Pod","namespaced":true}]}""",
            "/api/v1/namespaces/other/pods" => """{"kind":"PodList","apiVersion":"v1","metadata":{"resourceVersion":"7"},"items":[]}""",
            "/apis/apps/v1/namespaces/demo/deployments" => """{"kind":"DeploymentList","apiVersion":"apps/v1","metadata":{"resourceVersion":"7"},"items":[]}""",
            "/api/v1/namespaces/demo/events" => """{"kind":"EventList","apiVersion":"v1","metadata":{"resourceVersion":"7"},"items":[]}""",
            Pods or "/api/v1/pods" => $$"""{"kind":"PodList","apiVersion":"v1","metadata":{"resourceVersion":"7"},"items":[{{Pod}}]}""",
            Pods + "/web-0" => Changed ? Pod.Replace("cri://current", "cri://next") : Pod,
            Pods + "/web-0/log" => follow ? "消息\npassword=tiny\n" + new string('界', 1500) + "\n" : "snapshot\n",
            _ => throw new InvalidOperationException(request)
        };
        await tls.WriteAsync(Encoding.UTF8.GetBytes($"HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Type: application/json\r\n\r\n{body}"), token);
        if (follow) await UntilClosed(tls, token);
    }

    async Task UntilClosed(SslStream tls, CancellationToken token)
    {
        try { Assert.Equal(0, await tls.ReadAsync(new byte[1], token)); }
        catch (IOException) { }
        finally { Closed = true; }
    }

    public void Dispose()
    {
        stop.Cancel();
        try { server.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { }
        finally
        {
            listener.Stop();
            cert.Dispose();
            stop.Dispose();
        }
    }
}
