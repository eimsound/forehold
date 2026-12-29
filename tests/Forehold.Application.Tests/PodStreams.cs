using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Forehold.Clusters;
using Forehold.Connections;
using Forehold.Hosting;
using Xunit;

namespace Forehold.Application.Tests;

public class PodStreams
{

    static PodSnapshot Selected(ClusterSession session) => ClusterSession.ProjectPods(new Reply
    {
        Rows = { new Row { Namespace = "ns", Name = "web", Uid = "uid", Phase = "Running",
            Containers = { new Container { Name = "app", Restarts = 0, RuntimeId = "cri://one" } } } }
    }, session.Lease).Single();

    [Fact]
    public async Task SeparateGrantsAndFrozenAttempt()
    {
        await using var api = new Fixture();
        await using var slot = new DesktopSlot(new());
        var session = await slot.PinnedCandidatesAsync(api.Profile, "", "", await api.PinAsync(), true, true);
        Assert.Equal(State.Ok, await session.ApproveAsync());
        var old = Selected(session);
        Assert.Throws<UnauthorizedAccessException>(() => session.PrepareFollow(old));
        Assert.Throws<UnauthorizedAccessException>(() => session.PrepareTerminal(old, PodShell.Sh, 80, 24));
        session = await slot.PinnedPodStreamCandidatesAsync(api.Profile, "", "", await api.PinAsync(), new("ns", Exec: true));
        var pod = Selected(session);
        Assert.Throws<UnauthorizedAccessException>(() => session.PrepareTerminal(pod, PodShell.Sh, 80, 24));
        Assert.Equal(State.Ok, await session.ApproveAsync());
        Assert.False(session.Lease.ReadOnly);
        Assert.Throws<UnauthorizedAccessException>(() => session.PrepareFollow(pod));
        Assert.Throws<UnauthorizedAccessException>(() => session.PrepareTerminal(old, PodShell.Sh, 80, 24));
        Assert.Throws<UnauthorizedAccessException>(() => session.PrepareTerminal(pod with { Namespace = "other" }, PodShell.Sh, 80, 24));
        Assert.Throws<ArgumentException>(() => session.PrepareTerminal(pod with { Init = true }, PodShell.Sh, 80, 24));
        Assert.Throws<ArgumentException>(() => session.PrepareTerminal(pod with { RuntimeId = null }, PodShell.Sh, 80, 24));
        Assert.Throws<ArgumentOutOfRangeException>(() => session.PrepareTerminal(pod, (PodShell)3, 80, 24));
        Assert.Throws<ArgumentOutOfRangeException>(() => session.PrepareTerminal(pod, PodShell.Sh, 513, 24));
        var plan = session.PrepareTerminal(pod, PodShell.Sh, 80, 24);
        Assert.Equal(State.Denied, (await plan.StartAsync(false)).State);
        Assert.Equal(State.Expired, (await plan.StartAsync(true)).State);
        var next = session.PrepareTerminal(pod, PodShell.Bash, 80, 24);
        await File.AppendAllTextAsync(api.Profile.LocalPath, "\n# changed");
        Assert.Equal(State.Changed, (await next.StartAsync(true)).State);
        Assert.Equal(0, api.Requests);
    }

    [Fact]
    public async Task StreamUsesActivatedSessionWithoutReopeningConfiguration()
    {
        await using var api = new Fixture();
        await using var slot = new DesktopSlot(new());
        var session = await slot.OpenClusterAsync(api.Profile);
        Assert.Equal(State.Ok, await session.ApproveAsync());
        File.Delete(api.Profile.LocalPath);
        var result = await session.PrepareFollow(Selected(session)).StartAsync(true);
        Assert.Equal(State.Ok, result.State);
        await using var stream = result.Stream!;
        Assert.Equal(4, await stream.ReadAsync(new byte[8]));
    }

    [Fact]
    public async Task BoundStreamsAndCancelOnlyOne()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        await using var api = new Fixture();
        var tasks = new TaskRegistry();
        await using var slot = new DesktopSlot(tasks);
        var session = await slot.PinnedPodStreamCandidatesAsync(api.Profile, "", "", await api.PinAsync(), new("ns", Follow: true));
        Assert.Equal(State.Ok, await session.ApproveAsync(token));
        var pod = Selected(session);
        await using var first = (await session.PrepareFollow(pod).StartAsync(true, token)).Stream!;
        var id = tasks.Snapshot().Single(t => t.State == Outcome.Running).Id;
        await Task.Delay(1050, token);
        await using var second = (await session.PrepareFollow(pod).StartAsync(true, token)).Stream!;
        Assert.Equal(State.Limit, (await session.PrepareFollow(pod).StartAsync(true, token)).State);
        Assert.Equal(4, api.Requests);
        Assert.True(tasks.Cancel(id));
        Assert.Equal(State.Stopped, (await first.Completion.WaitAsync(token)).State);
        Assert.Equal(0, await first.ReadAsync(new byte[1], token));
        Assert.Equal(4, await second.ReadAsync(new byte[8], token));
        Assert.True(session.Active);
    }

    [Fact]
    public async Task LogLeaseAndIndependentRpc()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        await using var api = new Fixture();
        var tasks = new TaskRegistry();
        await using var slot = new DesktopSlot(tasks);
        var session = await slot.PinnedPodStreamCandidatesAsync(api.Profile, "", "", await api.PinAsync(), new("ns", Follow: true));
        Assert.Equal(State.Ok, await session.ApproveAsync(token));
        Assert.True(session.Lease.ReadOnly);
        var pod = Selected(session);
        Assert.Throws<UnauthorizedAccessException>(() => session.PrepareTerminal(pod, PodShell.Sh, 80, 24));
        var (state, stream) = await session.PrepareFollow(pod).StartAsync(true, token);
        Assert.Equal(State.Ok, state);
        await using var logs = stream!;
        var bytes = new byte[8];
        Assert.Equal(4, await logs.ReadAsync(bytes, token));
        Assert.Equal("live", Encoding.UTF8.GetString(bytes, 0, 4));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await logs.WriteAsync(bytes, token));
        var waiting = logs.ReadAsync(bytes, token).AsTask();
        Assert.Equal(State.Ok, (await session.ReadAsync(new() { Operation = Operation.Discover, Version = "v1" }, token)).State);
        Assert.Equal(3, api.Requests);
        await slot.DisconnectAsync(session.Lease);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Equal(State.Stopped, (await logs.Completion).State);
        Assert.DoesNotContain(tasks.Snapshot(), t => t.State == Outcome.Running || t.Target.Contains("live"));
    }

    [Fact]
    public async Task DuplexTerminal()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        await using var api = new Fixture();
        await using var slot = new DesktopSlot(new());
        var session = await slot.PinnedPodStreamCandidatesAsync(api.Profile, "", "", await api.PinAsync(), new("ns", Exec: true));
        Assert.Equal(State.Ok, await session.ApproveAsync(token));
        var attempt = session.PrepareTerminal(Selected(session), PodShell.Bash, 80, 24);
        var (state, stream) = await attempt.StartAsync(true, token);
        Assert.Equal(State.Ok, state);
        await using var terminal = stream!;
        Assert.Equal(State.Expired, (await attempt.StartAsync(true)).State);
        var buffer = new byte[2];
        var pending = terminal.ReadAsync(buffer, token);
        await terminal.ResizeAsync(100, 42, token);
        await terminal.WriteAsync("abc"u8.ToArray(), token);
        Assert.Equal(2, await pending);
        Assert.Equal("ab"u8.ToArray(), buffer);
        Assert.Equal(1, await terminal.ReadAsync(buffer, token));
        Assert.Equal((byte)'c', buffer[0]);
        Assert.Equal(0, await terminal.ReadAsync(buffer, token));
        Assert.Equal(new PodStreamResult(State.Ok, 7), await terminal.Completion);
        Assert.Equal(2, api.Requests);
    }

    [Theory]
    [InlineData(1024 * 1024, 1)]
    [InlineData(0, 1024 * 1024 + 1)]
    public async Task TerminalInputLimitRejectsTask(int accepted, int rejected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        await using var api = new Fixture { ExpectedInputBytes = accepted };
        var tasks = new TaskRegistry();
        await using var slot = new DesktopSlot(tasks);
        var session = await slot.PinnedPodStreamCandidatesAsync(api.Profile, "", "", await api.PinAsync(), new("ns", Exec: true));
        Assert.Equal(State.Ok, await session.ApproveAsync(token));
        var attempt = session.PrepareTerminal(Selected(session), PodShell.Bash, 80, 24);
        await using var terminal = (await attempt.StartAsync(true, token)).Stream!;
        var id = tasks.Snapshot().Single(t => t.State == Outcome.Running).Id;
        await terminal.WriteAsync(new byte[accepted], token);
        Assert.Equal(1, await terminal.ReadAsync(new byte[1], token));
        await Assert.ThrowsAsync<IOException>(async () => await terminal.WriteAsync(new byte[rejected], token));
        Assert.Equal(new PodStreamResult(State.Limit, null), await terminal.Completion.WaitAsync(token));
        Assert.Equal(Outcome.Rejected, tasks.Snapshot().Single(t => t.Id == id).State);
        Assert.Equal(2, api.Requests);
        Assert.True(session.Active);
    }

    // TLS loopback fixture with one request per socket. Never loads ambient kubeconfig.
    sealed class Fixture : IAsyncDisposable
    {
        readonly TcpListener listener = new(IPAddress.Loopback, 0);
        readonly CancellationTokenSource stopped = new();
        readonly X509Certificate2 cert;
        readonly Task server;
        public Profile Profile { get; }
        public async Task<string> PinAsync()
        {
            await using var slot = new DesktopSlot(new());
            return Convert.ToHexString((await slot.CandidatesAsync(Profile)).Candidates.Fingerprint.Span);
        }
        public int Requests;
        public int? ExpectedInputBytes { get; init; }
        public Fixture()
        {
            listener.Start();
            using var key = RSA.Create(2048);
            var csr = new CertificateRequest("CN=fixture", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var san = new SubjectAlternativeNameBuilder();
            san.AddIpAddress(IPAddress.Loopback);
            csr.CertificateExtensions.Add(san.Build());
            cert = csr.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
            var file = Path.GetTempFileName();
            Profile = Profile.ForTarget(new KubeconfigTarget(), file, "dev");
            var ca = Convert.ToBase64String(Encoding.ASCII.GetBytes(cert.ExportCertificatePem()));
            var config = $$"""
                apiVersion: v1
                kind: Config
                clusters:
                - name: local
                  cluster: {server: 'https://{{listener.LocalEndpoint}}', certificate-authority-data: '{{ca}}'}
                users:
                - name: fixture
                  user: {token: placeholder}
                contexts:
                - name: dev
                  context: {cluster: local, user: fixture}
                """;
            File.WriteAllText(file, config);
            server = Serve(stopped.Token);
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
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = cert }, token);
            using var reader = new StreamReader(tls, Encoding.ASCII, leaveOpen: true);
            var request = (await reader.ReadLineAsync(token))!.Split(' ')[1];
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            while (await reader.ReadLineAsync(token) is { Length: > 0 } line)
            {
                var pair = line.Split(':', 2);
                headers[pair[0]] = pair[1].Trim();
            }
            Assert.Equal("Bearer placeholder", headers["Authorization"]);
            if (headers.TryGetValue("Content-Length", out var length))
                await reader.ReadBlockAsync(new char[int.Parse(length)], token);
            Interlocked.Increment(ref Requests);
            if (request.Contains("/exec?"))
            {
                Assert.Equal("/api/v1/namespaces/ns/pods/web/exec?container=app&stdout=true&stdin=true&tty=true&stderr=false&command=%2Fbin%2Fbash", request);
                var key = headers["Sec-WebSocket-Key"] + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
                var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key)));
                await tls.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 101 Switching Protocols\r\nConnection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Accept: {accept}\r\nSec-WebSocket-Protocol: v5.channel.k8s.io\r\n\r\n"), token);
                using var ws = WebSocket.CreateFromStream(tls, true, "v5.channel.k8s.io", Timeout.InfiniteTimeSpan);
                var buf = new byte[256];
                async Task<string> Next() => Encoding.ASCII.GetString(buf, 0, (await ws.ReceiveAsync(buf.AsMemory(), token)).Count);
                Assert.Equal("\u0004{\"Width\":80,\"Height\":24}", await Next());
                if (ExpectedInputBytes is int expected)
                {
                    int bytes = 0;
                    while (bytes < expected)
                    {
                        var frame = await ws.ReceiveAsync(buf.AsMemory(), token);
                        Assert.Equal(WebSocketMessageType.Binary, frame.MessageType);
                        Assert.Equal(0, buf[0]);
                        bytes += frame.Count - 1;
                        while (!frame.EndOfMessage)
                        {
                            frame = await ws.ReceiveAsync(buf.AsMemory(), token);
                            bytes += frame.Count;
                        }
                    }
                    Assert.Equal(expected, bytes);
                    await ws.SendAsync("\u0001!"u8.ToArray(), WebSocketMessageType.Binary, true, token);
                    await Task.Delay(Timeout.Infinite, token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    return;
                }
                Assert.Equal("\u0004{\"Width\":100,\"Height\":42}", await Next());
                Assert.Equal("\0abc", await Next());
                await ws.SendAsync("\u0001abc"u8.ToArray(), WebSocketMessageType.Binary, true, token);
                await ws.SendAsync("\u0003{\"status\":\"Failure\",\"reason\":\"NonZeroExitCode\",\"details\":{\"causes\":[{\"reason\":\"ExitCode\",\"message\":\"7\"}]}}"u8.ToArray(), WebSocketMessageType.Binary, true, token);
                await ExecWebSocket.CloseAsync(ws, token);
                return;
            }
            bool follow = request.Contains("/log?");
            string body = request switch
            {
                "/api/v1/namespaces/ns/pods/web" => """{"kind":"Pod","apiVersion":"v1","metadata":{"name":"web","namespace":"ns","uid":"uid"},"spec":{"containers":[{"name":"app"}]},"status":{"phase":"Running","containerStatuses":[{"name":"app","containerID":"cri://one","restartCount":0,"state":{"running":{}}}]}}""",
                "/api/v1/namespaces/ns/pods/web/log?container=app&follow=true&tailLines=0" => "live",
                "/api/v1" => """{"groupVersion":"v1","resources":[{"name":"pods","kind":"Pod","namespaced":true}]}""",
                _ => throw new InvalidOperationException()
            };
            await tls.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Type: application/json\r\n\r\n{body}"), token);
            if (follow) await Task.Delay(Timeout.Infinite, token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        public async ValueTask DisposeAsync()
        {
            await stopped.CancelAsync();
            listener.Stop();
            File.Delete(Profile.LocalPath);
            await server;
            cert.Dispose();
            stopped.Dispose();
        }
    }
}
