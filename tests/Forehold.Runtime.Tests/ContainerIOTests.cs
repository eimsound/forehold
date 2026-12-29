using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text;
using Forehold.Connections;
using Xunit;

namespace Forehold.Runtime.Tests;

public class ContainerIOTests
{
    static readonly string Id = new('a', 64), Exec = new('b', 64);
    const string Start = "2026-01-01T00:00:00.123456789Z";
    static readonly ContainerAttempt Target = new(Id, Start);

    sealed class Engine(EngineKind kind) : TimeProvider, IAsyncDisposable
    {
        readonly Socket listener = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(12));
        readonly Session session = new();
        readonly string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        public readonly CancellationTokenSource Permission = new();
        public readonly ConcurrentQueue<string> Requests = new();
        public readonly TaskCompletionSource Disconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Streaming = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
        public string Started = Start, Name = "engine", Status = "running", ExecContainer = Id;
        public bool Tty, Reject, RestartAfterCreate, Hold, RejectUpgrade;
        public string ResizeStatus = kind == EngineKind.Podman ? "201 Created" : "200 OK";
        volatile bool following;
        public byte[] Logs = [];
        public byte[]? ExecOutput;
        public CancellationToken Token => timeout.Token;
        public SessionLease Lease = null!;
        public EnginePin Pin = null!;
        public ExecAuthorization Grant = null!;
        public string Prefix => kind == EngineKind.Docker ? "/v1.47/" : "/v5.0.0/libpod/";
        Task server = Task.CompletedTask;
        public void Listen(bool readOnly = false, bool driverOnly = false)
        {
            listener.Bind(new UnixDomainSocketEndPoint(path));
            listener.Listen();
            var profile = Profile.ForTarget(new SocketTarget(kind == EngineKind.Docker ? SocketKind.Docker : SocketKind.Podman), path);
            Pin = new(kind == EngineKind.Docker ? "docker/engine" : "podman/engine/root/True", RuntimeClient.SocketFingerprint(path));
            Lease = driverOnly
                ? session.Activate(profile, path, kind.ToString(), kind.ToString(), readOnly)
                : session.Activate(profile, path, Pin.Identity, Pin.SocketFingerprint, readOnly);
            Grant = new(Lease, ExecPermission.InteractiveShell, Permission.Token);
            server = Serve();
        }

        public Task<RuntimeClient.Writer> Writer() => RuntimeClient.OpenSocketWriterAsync(Lease, kind, path, Pin.SocketFingerprint, this);
        public Task<RuntimeClient> Reader() => RuntimeClient.OpenAsync(path, kind, Lease.Lifetime);
        public void Revoke() => session.Dispose();
        public void Replace() => File.Move(path, path + ".old");

        async Task Serve()
        {
            var replies = new List<Task>();
            try
            {
                while (true) replies.Add(Reply(await listener.AcceptAsync(Token)));
            }
            catch (OperationCanceledException) { }
            await Task.WhenAll(replies);
        }

        async Task WaitForDisconnect(NetworkStream stream)
        {
            try { Assert.Equal(0, await stream.ReadAsync(new byte[1], Token)); }
            catch (IOException e) when (e.InnerException is SocketException
                { SocketErrorCode: SocketError.ConnectionReset or SocketError.ConnectionAborted })
            {
                // Cancellation can reset the idle stream instead of sending EOF.
            }
            Disconnected.SetResult();
        }

        async Task Reply(Socket socket)
        {
            using var stream = new NetworkStream(socket, ownsSocket: true);
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            var line = await reader.ReadLineAsync(Token);
            if (line == null) return;
            var request = line[..line.LastIndexOf(' ')];
            int length = 0;
            bool upgrade = false;
            while (await reader.ReadLineAsync(Token) is { Length: > 0 } header)
            {
                if (header.StartsWith("Content-Length: ")) length = int.Parse(header[16..]);
                if (header == "Upgrade: tcp") upgrade = true;
            }
            var payload = new char[length];
            if (length > 0) Assert.Equal(length, await reader.ReadBlockAsync(payload, Token));
            Requests.Enqueue(request + " " + new string(payload));
            Task Send(string data) => stream.WriteAsync(Encoding.ASCII.GetBytes(data), Token).AsTask();
            var code = "200 OK";
            string body;
            if (request == "HEAD /_ping") body = "";
            else if (request == "GET /version") body = """{"ApiVersion":"1.47"}""";
            else if (request == "GET " + Prefix + "info")
                body = kind == EngineKind.Docker ? $$"""{"ID":"{{Name}}"}""" :
                    $$$"""{"version":{"APIVersion":"5.4.2"},"host":{"hostname":"{{{Name}}}","security":{"rootless":true}},"store":{"graphRoot":"root"}}""";
            else if (request == $"GET {Prefix}containers/{Id}/json")
                body = $$$"""{"Id":"{{{Id}}}","Config":{"Tty":{{{(Tty ? "true" : "false")}}}},"State":{"Status":"{{{Status}}}","Running":true,"StartedAt":"{{{Started}}}"}}""";
            else if (request == $"POST {Prefix}containers/{Id}/exec" && !Reject)
            {
                code = "201 Created";
                body = $$"""{"Id":"{{Exec}}"}""";
                if (RestartAfterCreate) Started = "2026-02-01T00:00:00Z";
            }
            else if (request == $"GET {Prefix}exec/{Exec}/json")
                body = $$"""{"ID":"{{Exec}}","ContainerID":"{{ExecContainer}}","Running":false,"ExitCode":7}""";
            else if (request == $"POST {Prefix}exec/{Exec}/resize?h=25&w=100")
            {
                code = ResizeStatus;
                body = "";
            }
            else if (request == $"POST {Prefix}exec/{Exec}/start" && upgrade && !RejectUpgrade)
            {
                await Send("HTTP/1.1 101 Switching Protocols\r\nConnection: Upgrade\r\nUpgrade: tcp\r\n\r\n");
                if (new string(payload).Contains("\"Tty\":false"))
                {
                    if (ExecOutput != null) await stream.WriteAsync(ExecOutput, Token);
                    else
                    {
                        await stream.WriteAsync(Frame(1, "line1\nline2\n"u8.ToArray()), Token);
                        await stream.WriteAsync(Frame(2, 0, 255), Token);
                    }
                    return;
                }
                byte[] bytes = new byte[3];
                if (!Hold)
                {
                    await stream.ReadExactlyAsync(bytes, Token);
                    await stream.WriteAsync(bytes, Token);
                    return;
                }
                await WaitForDisconnect(stream);
                return;
            }
            else if (request == $"GET {Prefix}containers/{Id}/logs?stdout=true&stderr=true&follow=true&tail=0" && !Reject)
            {
                following = true;
                await Send("HTTP/1.1 200 OK\r\nConnection: close\r\n\r\n");
                if (Logs.Length > 0) await stream.WriteAsync(Logs, Token);
                if (Hold) await WaitForDisconnect(stream);
                return;
            }
            else { code = "403 Forbidden"; body = "secret-response"; }
            bool postInspect = following && request == $"GET {Prefix}containers/{Id}/json";
            await Send($"HTTP/1.1 {code}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}");
            // The client rechecks the attempt after receiving log headers.
            if (postInspect) Streaming.TrySetResult();
        }

        public async ValueTask DisposeAsync()
        {
            session.Dispose();
            timeout.Cancel();
            listener.Dispose();
            Permission.Dispose();
            File.Delete(path);
            File.Delete(path + ".old");
            try { await server; }
            finally { timeout.Dispose(); }
        }
    }

    static byte[] Frame(byte channel, params byte[] bytes)
    {
        byte[] header = new byte[8];
        header[0] = channel;
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), bytes.Length);
        return [.. header, .. bytes];
    }

    [Fact]
    public async Task ProviderCannotOverrideResolvedSocketKindOrEndpoint()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;
        await using var api = new Engine(EngineKind.Docker);
        api.Listen(readOnly: true);
        using var reader = await api.Reader();
        api.Requests.Clear();
        var path = api.Lease.Endpoint;
        var entry = new DiscoveredTarget(EngineSource.DockerContext, "desktop",
            "unix://" + path, EngineProvider.DockerDesktop, EnginePrivilege.Unknown);
        using var session = new Session();
        foreach (var target in new ProfileTarget[] {
            entry with { Source = EngineSource.PodmanConnection },
            entry with { Endpoint = entry.Endpoint + ".other" },
            entry with { Endpoint = "ssh://user@vm:22" },
            new PipeTarget("desktop")
        })
        {
            var lease = session.Activate(Profile.ForTarget(target), path, api.Pin.Identity, api.Pin.SocketFingerprint, false);
            var error = await Assert.ThrowsAsync<ContainerIOException>(() =>
                reader.FollowLogsAsync(lease, api.Pin, Target, api.Token).ToListAsync().AsTask());
            Assert.Equal(ContainerIOFailure.Denied, error.Reason);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                RuntimeClient.OpenSocketWriterAsync(lease, EngineKind.Docker, path, api.Pin.SocketFingerprint));
        }
        var untyped = session.Activate(Profile.Create(path), path, api.Pin.Identity, api.Pin.SocketFingerprint);
        Assert.False(reader.MatchesSocket(untyped));
        var otherPath = path + ".other";
        var other = session.Activate(Profile.ForTarget(entry with { Endpoint = "unix://" + otherPath }),
            otherPath, api.Pin.Identity, api.Pin.SocketFingerprint);
        Assert.False(reader.MatchesSocket(other));
        Assert.Empty(api.Requests);
    }

    [Theory]
    [InlineData(EngineKind.Docker, false)]
    [InlineData(EngineKind.Docker, true)]
    [InlineData(EngineKind.Podman, true)]
    [InlineData(EngineKind.Podman, false)]
    public async Task FollowsBeforeEofAndClosesIdleReader(EngineKind kind, bool tty)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;
        await using var api = new Engine(kind) { Hold = true, Tty = tty };
        api.Listen(readOnly: true);
        using var client = await api.Reader();
        byte[] text = "ready\e[31m\e]52;x;secret\a\0\u009b31m\u202e\n"u8.ToArray();
        api.Logs = tty && kind == EngineKind.Docker ? text : Frame(2, text);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(api.Token);
        await using var reader = client.FollowLogsAsync(api.Lease, api.Pin, Target, stop.Token).GetAsyncEnumerator();
        Assert.True(await reader.MoveNextAsync());
        Assert.Equal(new LogChunk(tty ? LogStream.Combined : LogStream.Stderr, "ready\n"), reader.Current);
        stop.Cancel();
        await api.Disconnected.Task.WaitAsync(api.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.MoveNextAsync().AsTask());
        Assert.Single(api.Requests, x => x.Contains("/logs?"));
        Assert.DoesNotContain(api.Requests, x => x.StartsWith("POST"));
    }

    [Theory]
    [InlineData(EngineKind.Docker)]
    [InlineData(EngineKind.Podman)]
    public async Task CancelWhileWaitingForFirstFrame(EngineKind kind)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;
        await using var api = new Engine(kind) { Hold = true };
        api.Listen(true);
        using var client = await api.Reader();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(api.Token);
        var pending = client.FollowLogsAsync(api.Lease, api.Pin, Target, stop.Token).ToListAsync().AsTask();
        await api.Streaming.Task.WaitAsync(api.Token);
        Assert.Equal(2, api.Requests.Count(r => r.Contains($"/containers/{Id}/json")));
        Assert.False(pending.IsCompleted);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await api.Disconnected.Task.WaitAsync(api.Token);
    }

    [Fact]
    public async Task SplitUtf8AndControlsRemainPerStream()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;
        await using var api = new Engine(EngineKind.Docker);
        api.Listen(true);
        using var client = await api.Reader();
        api.Logs = [.. Frame(1, 0xe4), .. Frame(2, "err\r"u8.ToArray()), .. Frame(1, 0xb8, 0xad, 27, 93),
            .. Frame(1, "52;secret\e"u8.ToArray()), .. Frame(2, "\nend"u8.ToArray()), .. Frame(1, 92, 65),
            .. Frame(1, new byte[20_000].Select(_ => (byte)'z').ToArray())];
        var chunks = await client.FollowLogsAsync(api.Lease, api.Pin, Target, api.Token).ToListAsync();
        Assert.All(chunks, c => Assert.InRange(c.Text.Length, 1, 8200));
        Assert.Equal("中A" + new string('z', 20_000), string.Concat(chunks.Where(c => c.Channel == LogStream.Stdout).Select(c => c.Text)));
        Assert.Equal("err\r\nend", string.Concat(chunks.Where(c => c.Channel == LogStream.Stderr).Select(c => c.Text)));
    }

    [Theory]
    [InlineData("0100000001000001")]
    [InlineData("0300000000000001")]
    [InlineData("0100000000000002ff")]
    [InlineData("0100")]
    [InlineData("")]
    public async Task MalformedOrDeniedLogsStop(string frame)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;
        await using var api = new Engine(EngineKind.Docker) { Logs = Convert.FromHexString(frame), Reject = frame == "" };
        api.Listen(true);
        using var client = await api.Reader();
        var error = await Assert.ThrowsAsync<ContainerIOException>(() =>
            client.FollowLogsAsync(api.Lease, api.Pin, Target, api.Token).ToListAsync().AsTask());
        Assert.DoesNotContain("secret", error.ToString());
        Assert.Equal(api.Reject ? ContainerIOFailure.Denied : ContainerIOFailure.Protocol, error.Reason);
    }

    [Theory]
    [InlineData(EngineKind.Docker)]
    [InlineData(EngineKind.Podman)]
    public async Task OnlyConfirmedFixedShellGetsDuplexAndExit(EngineKind kind)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;
        await using var api = new Engine(kind);
        api.Listen();
        using var writer = await api.Writer();
        var review = await writer.PreviewTerminalAsync(Target, ContainerShell.Sh, api.Grant, api.Token);
        Assert.DoesNotContain(api.Requests, r => r.StartsWith("POST"));
        using var terminal = await writer.ConfirmTerminalAsync(review, api.Lease, api.Token);
        await Assert.ThrowsAsync<ContainerIOException>(() => writer.ConfirmTerminalAsync(review, api.Lease));
        var create = Assert.Single(api.Requests, r => r.Contains("/exec "));
        Assert.EndsWith("""{"AttachStdin":true,"AttachStdout":true,"AttachStderr":true,"Tty":true,"Cmd":["/bin/sh"]}""", create);
        Assert.EndsWith("""{"Detach":false,"Tty":true}""", Assert.Single(api.Requests, r => r.Contains("/start ")));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => terminal.ResizeAsync(0, 25));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => terminal.WriteAsync(new byte[16385]).AsTask());
        byte[] output = new byte[3], input = [0, 27, 255];
        var read = terminal.ReadAsync(output, api.Token);
        await terminal.ResizeAsync(100, 25, api.Token);
        await terminal.WriteAsync(input, api.Token);
        int n = await read;
        while (n < 3) n += await terminal.ReadAsync(output.AsMemory(n), api.Token);
        Assert.Equal(input, output);
        Assert.Equal(0, await terminal.ReadAsync(output, api.Token));
        Assert.Equal(7, terminal.ExitCode);
        Assert.True(terminal.Closed.IsCancellationRequested);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => terminal.ReadAsync(output).AsTask());
    }

    [Theory]
    [InlineData(EngineKind.Docker, "201 Created")]
    [InlineData(EngineKind.Podman, "202 Accepted")]
    public async Task UnexpectedResizeStatusClosesTerminal(EngineKind kind, string status)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;
        await using var api = new Engine(kind) { Hold = true, ResizeStatus = status };
        api.Listen();
        using var writer = await api.Writer();
        var review = await writer.PreviewTerminalAsync(Target, ContainerShell.Sh, api.Grant, api.Token);
        using var terminal = await writer.ConfirmTerminalAsync(review, api.Lease, api.Token);
        var error = await Assert.ThrowsAsync<ContainerIOException>(() => terminal.ResizeAsync(100, 25, api.Token));
        Assert.Equal(ContainerIOFailure.Protocol, error.Reason);
        await api.Disconnected.Task.WaitAsync(api.Token);
        Assert.True(terminal.Closed.IsCancellationRequested);
    }

    [Theory]
    [InlineData("lease")]
    [InlineData("permission")]
    [InlineData("confirmation")]
    [InlineData("read")]
    public async Task RevocationClosesPendingDuplex(string reason)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;
        await using var api = new Engine(EngineKind.Docker) { Hold = true };
        api.Listen();
        using var writer = await api.Writer();
        var review = await writer.PreviewTerminalAsync(Target, ContainerShell.Bash, api.Grant);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(api.Token);
        using var terminal = await writer.ConfirmTerminalAsync(review, api.Lease, lifetime.Token);
        using var stop = new CancellationTokenSource();
        var pending = terminal.ReadAsync(new byte[4], stop.Token).AsTask();
        await Assert.ThrowsAsync<InvalidOperationException>(() => terminal.ReadAsync(new byte[4]).AsTask());
        if (reason == "lease") api.Revoke();
        else if (reason == "permission") api.Permission.Cancel();
        else if (reason == "confirmation") lifetime.Cancel();
        else stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await api.Disconnected.Task.WaitAsync(api.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => terminal.WriteAsync(new byte[1]).AsTask());
    }

    [Theory]
    [InlineData("expired", 0)]
    [InlineData("stopped", 0)]
    [InlineData("revoked", 0)]
    [InlineData("engine", 0)]
    [InlineData("socket", 0)]
    [InlineData("restart", 1)]
    [InlineData("retarget", 1)]
    [InlineData("deny", 1)]
    [InlineData("upgrade", 2)]
    public async Task RejectsWithoutRetry(string reason, int posts)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;
        await using var api = new Engine(EngineKind.Docker);
        api.Listen();
        using var writer = await api.Writer();
        await Assert.ThrowsAsync<ContainerIOException>(() => writer.PreviewTerminalAsync(Target, ContainerShell.Sh,
            new(api.Lease, ExecPermission.None, api.Permission.Token)));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => writer.PreviewTerminalAsync(Target, (ContainerShell)100, api.Grant));
        var review = await writer.PreviewTerminalAsync(Target, ContainerShell.Sh, api.Grant);
        switch (reason)
        {
            case "expired": api.Now = review.ExpiresAt; break;
            case "stopped": api.Status = "exited"; break;
            case "revoked": api.Permission.Cancel(); break;
            case "engine": api.Name = "other"; break;
            case "socket": api.Replace(); break;
            case "restart": api.RestartAfterCreate = true; break;
            case "retarget": api.ExecContainer = new('f', 64); break;
            case "deny": api.Reject = true; break;
            case "upgrade": api.RejectUpgrade = true; break;
        }
        var error = await Assert.ThrowsAsync<ContainerIOException>(() => writer.ConfirmTerminalAsync(review, api.Lease, api.Token));
        Assert.DoesNotContain("secret", error.ToString());
        Assert.Null(error.InnerException);
        await Assert.ThrowsAsync<ContainerIOException>(() => writer.ConfirmTerminalAsync(review, api.Lease));
        Assert.Equal(posts, api.Requests.Count(r => r.StartsWith("POST")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DirectDriverLabelsAllowPinnedLogsAndPreviews(bool readOnly)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;
        await using var api = new Engine(EngineKind.Docker) { Logs = Frame(1, "ready"u8.ToArray()) };
        api.Listen(readOnly, driverOnly: true);
        var lease = api.Lease;
        using var reader = await api.Reader();
        var logs = await reader.FollowLogsAsync(lease, api.Pin, Target, api.Token).ToListAsync();
        Assert.Equal(new LogChunk(LogStream.Stdout, "ready"), Assert.Single(logs));
        using var writer = await reader.OpenDirectWriterAsync(lease);
        var terminal = await writer.PreviewTerminalAsync(Target, ContainerShell.Sh, api.Grant, api.Token);
        var exec = await writer.PreviewExecAsync(Target, ["ls"], api.Grant, token: api.Token);
        Assert.Equal(lease.Generation, terminal.Generation);
        Assert.Equal(lease.Generation, exec.Generation);
        Assert.DoesNotContain(api.Requests, r => r.StartsWith("POST"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            reader.OpenDirectWriterAsync(lease, api.Pin with { SocketFingerprint = "different" }));
        api.Name = "replacement";
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => reader.OpenDirectWriterAsync(lease, api.Pin));
    }

    [Theory]
    [InlineData("0100")]
    [InlineData("0100000000000002ff")]
    [InlineData("0300000000000000")]
    [InlineData("0101000000000000")]
    [InlineData("01000000ffffffff")]
    public async Task MalformedExecFramesReportProtocolFailure(string frame)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;
        await using var api = new Engine(EngineKind.Docker) { ExecOutput = Convert.FromHexString(frame) };
        api.Listen();
        using var reader = await api.Reader();
        using var writer = await reader.OpenDirectWriterAsync(api.Lease);
        var review = await writer.PreviewExecAsync(Target, ["ls"], api.Grant, token: api.Token);
        var error = await Assert.ThrowsAsync<ContainerIOException>(() =>
            writer.ConfirmExecAsync(review, api.Lease, Stream.Null, Stream.Null, api.Token));
        Assert.Equal(ContainerIOFailure.Protocol, error.Reason);
    }

    [Theory]
    [InlineData(EngineKind.Docker, true)]
    [InlineData(EngineKind.Podman, true)]
    [InlineData(EngineKind.Docker, false)]
    [InlineData(EngineKind.Podman, false)]
    public async Task DirectWriterCustomExec(EngineKind kind, bool tty)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;
        await using var api = new Engine(kind);
        api.Listen(readOnly: true);
        using var reader = await api.Reader();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            reader.OpenDirectWriterAsync(api.Lease, api.Pin with { Identity = "different" }));
        using var writer = await reader.OpenDirectWriterAsync(api.Lease);
        var args = new[] { "/usr/bin/custom", "-c", "echo \"x\"\necho y", "" };
        var review = tty
            ? await writer.PreviewTerminalAsync(Target, args, api.Grant, "1000:1001", "/a b", api.Token)
            : await writer.PreviewExecAsync(Target, args, api.Grant, "1000:1001", "/a b", api.Token);
        Assert.Equal(api.Lease.Generation, review.Generation);
        args[2] = "changed";
        Assert.Equal("echo \"x\"\necho y", review.Argv[2]);
        if (tty)
        {
            using var terminal = await writer.ConfirmTerminalAsync(review, api.Lease, api.Token);
            await terminal.WriteAsync("a\nb"u8.ToArray(), api.Token);
            var buffer = new byte[3];
            int n = 0;
            while (n < 3) n += await terminal.ReadAsync(buffer.AsMemory(n), api.Token);
            Assert.Equal("a\nb", Encoding.UTF8.GetString(buffer));
            Assert.Equal(0, await terminal.ReadAsync(buffer, api.Token));
        }
        else
        {
            using var stdout = new MemoryStream();
            using var stderr = new MemoryStream();
            await Assert.ThrowsAsync<ContainerIOException>(() => writer.ConfirmTerminalAsync(review, api.Lease));
            Assert.Equal(7, await writer.ConfirmExecAsync(review, api.Lease, stdout, stderr, api.Token));
            Assert.Equal("line1\nline2\n", Encoding.UTF8.GetString(stdout.ToArray()));
            Assert.Equal(new byte[] { 0, 255 }, stderr.ToArray());
        }
        var request = Assert.Single(api.Requests, r => r.Contains("/exec "));
        using var json = System.Text.Json.JsonDocument.Parse(request[request.IndexOf('{')..]);
        var body = json.RootElement;
        Assert.Equal("1000:1001", body.GetProperty("User").GetString());
        Assert.Equal("/a b", body.GetProperty("WorkingDir").GetString());
        Assert.Equal(review.Argv[2], body.GetProperty("Cmd")[2].GetString());
        Assert.Equal(tty, body.GetProperty("AttachStdin").GetBoolean());
        Assert.Equal(tty, body.GetProperty("Tty").GetBoolean());
        var plan = writer.PlanPull("demo", "latest");
        api.Revoke();
        Assert.Equal(WriteState.Rejected, (await writer.ConfirmAsync(plan, api.Lease)).State);
    }
}
