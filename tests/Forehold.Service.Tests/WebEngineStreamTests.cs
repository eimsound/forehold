using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using Forehold.Runtime;
using Xunit;
using Browser = Forehold.Desktop.WebStream;

namespace Forehold.Service.Tests;

public sealed partial class WebAuthTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EngineStreamHttpsDuplexAndRawFollow(bool native)
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var engine = new StreamEngine { Native = native };
        engine.Listen();
        await Start(tls: true, config: engine.Config);
        var cookie = await SignIn();
        var calls = BrowserEngine(cookie, engine);
        Assert.Equal(["follow", "exec"], (await calls.Select()).Select(n => n!.ToString()));
        var preview = await calls.Call("exec-review", new()
        {
            ["attempt"] = StreamEngine.Attempt, ["argv"] = new JsonArray("/bin/bash", "-l"), ["tty"] = true
        });
        Assert.Equal("/bin/bash", preview["shell"]!.ToString());
        Assert.Equal(RuntimeClient.SocketFingerprint(engine.Path), preview["fingerprint"]!.ToString());
        Assert.Equal(StreamEngine.Attempt, preview["attempt"]!.ToString());
        var grant = await calls.Confirm(preview);
        await calls.Confirm(preview, 409);
        Assert.Equal(0, engine.Creates);
        using var socket = await Connect(cookie);
        await using var terminal = await Browser.AttachFixture(socket, grant, tab);
        Assert.True(terminal.Duplex);
        await terminal.ResizeAsync(100, 25);
        await terminal.WriteAsync(new byte[] { 1, 0, 255 });
        var buffer = new byte[Browser.MaxChunk];
        int count = 0;
        while (count < 3)
        {
            var read = await terminal.ReadAsync(buffer.AsMemory(count)).AsTask().WaitAsync(Bound);
            Assert.True(read.Count > 0);
            count += read.Count;
        }
        Assert.Equal(new byte[] { 1, 0, 255 }, buffer[..3]);
        Assert.Equal(7, (await terminal.ReadAsync(buffer).AsTask().WaitAsync(Bound)).ExitCode);
        Assert.Equal(1, engine.Starts);
        Assert.Equal(1, engine.Creates);
        Assert.Equal("?h=25&w=100", engine.Size);
        Assert.Contains("\"Cmd\":[\"/bin/bash\",\"-l\"]", engine.Command);

        var once = await calls.Confirm(await calls.Call("exec-review", new()
        {
            ["attempt"] = StreamEngine.Attempt, ["argv"] = new JsonArray("printf", "abc"), ["tty"] = false
        }));
        Assert.Equal(7, (int)once["exitCode"]!);
        Assert.Equal("YWJj", (string?)once["stdout"]);
        Assert.Contains("\"Cmd\":[\"printf\",\"abc\"]", engine.Command);

        var log = await calls.Follow();
        Assert.Equal(0, engine.LogCalls);
        using var other = await Connect(cookie);
        await using var follow = await Browser.AttachFixture(other, log, tab);
        Assert.False(follow.Duplex);
        var text = new StringBuilder();
        while (true)
        {
            var read = await follow.ReadAsync(buffer).AsTask().WaitAsync(Bound);
            if (read.Count == 0) break;
            var chunk = new UTF8Encoding(false, true).GetString(buffer, 0, read.Count);
            text.Append(chunk);
        }
        Assert.Contains("你好", text.ToString());
        Assert.Contains("warning\n", text.ToString());
        Assert.Contains("PRIVATE KEY", text.ToString());
        Assert.EndsWith("leak\nleakunfinished-leak", text.ToString());
        Assert.Equal(1, engine.LogCalls);
    }

    [Theory]
    [InlineData("reopen", true)]
    [InlineData("logout", true)]
    [InlineData("client", false)]
    [InlineData("lease", false)]
    [InlineData("attempt", false)]
    [InlineData("socket", false)]
    public async Task EngineStreamStopsBlockedIo(string reason, bool exec)
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var engine = new StreamEngine { Hold = true };
        engine.Listen();
        await Start(tls: true, config: engine.Config);
        var cookie = await SignIn();
        var calls = BrowserEngine(cookie, engine);
        await calls.Select();
        var grant = exec ? await calls.Confirm(await calls.Review(shell: "/bin/sh")) : await calls.Follow();
        using var socket = await Connect(cookie);
        await using var stream = await Browser.AttachFixture(socket, grant, tab);
        await engine.Streaming.Task.WaitAsync(Bound);
        switch (reason)
        {
            case "reopen": await calls.Select(); break;
            case "logout": await Post(Logout, 200, cookie); break;
            case "lease": await calls.Call("close"); break;
            case "client": await stream.CloseAsync(); break;
            case "socket": File.Move(engine.Path, engine.Path + ".old"); break;
            case "attempt":
                engine.Started = "2026-01-02T00:00:00Z";
                await calls.Call("overview", new() { ["id"] = StreamEngine.Id });
                break;
        }
        await engine.Closed.Task.WaitAsync(Bound);
    }

    [Fact]
    public async Task EngineStreamDenyBeforeIoAndPendingExpiry()
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var engine = new StreamEngine();
        engine.Listen();
        await Start(tls: true, config: engine.Config);
        var cookie = await SignIn();
        var calls = BrowserEngine(cookie, engine);
        await calls.Select();
        foreach (var tty in new[] { true, false })
            foreach (var argv in new[] { new JsonArray("sh", null), new JsonArray("sh", 1) })
                await calls.Call("exec-review", new()
                {
                    ["attempt"] = StreamEngine.Attempt, ["argv"] = argv, ["tty"] = tty
                }, 400);
        await calls.Call("follow", new() { ["attempt"] = "stale" }, 409);
        var review = await calls.Review();
        var wrong = review.DeepClone().AsObject();
        wrong["confirmation"] = "wrong";
        await calls.Confirm(wrong, 409);
        await calls.Confirm(review);
        await calls.Follow();
        await calls.Follow();
        await calls.Follow();
        await calls.Confirm(await calls.Review(), 429);
        clock.Advance(TimeSpan.FromSeconds(16));
        await Host.Sweep();
        await Assert.ThrowsAsync<WebSocketException>(() => Connect(cookie));
        Assert.Equal(0, engine.LogCalls);
        Assert.Equal(0, engine.Creates);
    }

    [Fact]
    public async Task EngineStreamRechecksTargetBeforeOneShotApproval()
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var engine = new StreamEngine();
        engine.Listen();
        var config = engine.Config;
        await using var gateway = new EngineGateway(new(config), clock, new RejectIssuer());
        var calls = new StreamCalls(async (action, data, status) =>
        {
            if (status == 200) return await gateway.Handle(action, data, default);
            var failure = await Assert.ThrowsAsync<Failure>(() => gateway.Handle(action, data, default));
            Assert.Equal(status, failure.Status);
            return new();
        }, engine);
        await calls.Select();
        var first = await calls.Review();
        var pending = await calls.Review();
        await calls.Confirm(first, 409);
        engine.Started = "2026-02-02T00:00:00Z";
        await calls.Confirm(pending, 409);
        await calls.Follow(409);
        await calls.Review(409);
        engine.Started = StreamEngine.Start;
        await calls.Confirm(pending, 409);
        pending = await calls.Review();
        engine.Name = "renamed";
        await calls.Confirm(pending, 409);
        engine.Name = "demo";
        pending = await calls.Review();
        engine.Identity = "other";
        await calls.Confirm(pending, 403);
        engine.Identity = "one";
        pending = await calls.Review();
        await calls.Call("discard", new() { ["review"] = pending["review"]!.ToString() });
        await calls.Confirm(pending, 409);
        pending = await calls.Review();
        clock.Advance(TimeSpan.FromMinutes(2));
        await calls.Confirm(pending, 409);
        Assert.Equal(0, engine.Creates);
        Assert.Equal(0, engine.LogCalls);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task EngineStreamIndependentLifetimeAndLastAttemptCheck(bool exec, bool restart)
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var engine = new StreamEngine();
        engine.Listen();
        var config = engine.Config;
        var issuer = new CaptureIssuer();
        await using var gateway = new EngineGateway(new(config), issuer: issuer);
        using var post = new CancellationTokenSource();
        var calls = new StreamCalls((action, data, _) => gateway.Handle(action, data, post.Token), engine);
        await calls.Select();
        if (exec) await calls.Confirm(await calls.Review(shell: "/bin/sh"));
        else await calls.Follow();
        await using var source = issuer.Source;
        post.Cancel();
        Assert.False(issuer.Lease.IsCancellationRequested);
        Assert.Equal(0, engine.Creates);
        Assert.Equal(0, engine.LogCalls);
        var bytes = new byte[Browser.MaxChunk];
        using var deadline = new CancellationTokenSource(Bound);
        if (restart)
        {
            engine.Started = "2026-02-01T00:00:00Z";
            var error = await Assert.ThrowsAsync<ContainerIOException>(() => source.ReadAsync(bytes, deadline.Token).AsTask());
            Assert.Equal(ContainerIOFailure.AttemptChanged, error.Reason);
            Assert.Equal(0, engine.Creates);
            Assert.Equal(0, engine.LogCalls);
            return;
        }
        var terminal = Assert.IsAssignableFrom<IWebDuplexStream>(source);
        await terminal.WriteAsync(new byte[] { 1, 2, 3 }, deadline.Token);
        Assert.Equal(3, (await terminal.ReadAsync(bytes, deadline.Token)).Count);
        Assert.Contains("\"Cmd\":[\"/bin/sh\"]", engine.Command);
        await gateway.Handle("close", new() { ["session"] = calls.Session }, default);
        Assert.True(issuer.Lease.IsCancellationRequested);
    }

    sealed class CaptureIssuer : IWebStreamIssuer
    {
        public IWebStreamSource Source = null!;
        public CancellationToken Lease;
        public ValueTask<JsonObject> IssueAsync(IWebStreamSource source, CancellationToken lease, CancellationToken request)
        {
            (Source, Lease) = (source, lease);
            return ValueTask.FromResult(new JsonObject());
        }
    }

    sealed class RejectIssuer : IWebStreamIssuer
    {
        public async ValueTask<JsonObject> IssueAsync(IWebStreamSource source, CancellationToken lease, CancellationToken request)
        {
            await source.DisposeAsync();
            throw new InvalidOperationException("Unexpected approval");
        }
    }

}
