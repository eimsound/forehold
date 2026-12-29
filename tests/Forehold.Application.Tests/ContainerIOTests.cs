using System.Net.Sockets;
using System.Text;
using Forehold.Connections;
using Forehold.Diagnostics;
using Forehold.Hosting;
using Forehold.Runtime;
using Xunit;

namespace Forehold.Application.Tests;

public class ContainerIOTests : IDisposable
{
    readonly string path = Path.Combine(Path.GetTempPath(), "a " + Guid.NewGuid().ToString("N"));
    public void Dispose() => File.Delete(path);

    [Theory]
    [InlineData(true, EngineKind.Docker, null)]
    [InlineData(false, EngineKind.Docker, EngineProvider.DockerDesktop)]
    [InlineData(true, EngineKind.Docker, EngineProvider.Colima)]
    [InlineData(false, EngineKind.Podman, EngineProvider.PodmanMachine)]
    [InlineData(true, EngineKind.Podman, EngineProvider.Unknown)]
    public async Task OnlyCurrentReviewedAttemptCanStream(bool cancelTask, EngineKind kind, EngineProvider? provider)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;
        var native = kind == EngineKind.Podman;
        var prefix = native ? "/v5.0.0/libpod/" : "/v1.45/";
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(path));
        listener.Listen();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        var id = new string('a', 64);
        const string start = "2026-01-01T00:00:00Z";
        int posts = 0, follows = 0;
        var exec = new string('b', 64);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = Serve();

        async Task Serve()
        {
            var pending = new List<Task>();
            try
            {
                while (true) pending.Add(Reply(await listener.AcceptAsync(ct)));
            }
            finally { await Task.WhenAll(pending); }
        }

        async Task Reply(Socket socket)
        {
            using var stream = new NetworkStream(socket, ownsSocket: true);
            using var reader = new StreamReader(stream);
            var request = await reader.ReadLineAsync(ct);
            if (request == null) return;
            int length = 0;
            while (await reader.ReadLineAsync(ct) is { Length: > 0 } header)
                if (header.StartsWith("Content-Length: ")) length = int.Parse(header[16..]);
            if (length > 0) await reader.ReadBlockAsync(new char[length], ct);
            var url = request.Split(' ')[1];
            if (request.StartsWith("POST ")) posts++;
            if (url.Contains("/logs?")) follows++;
            if (url == $"{prefix}exec/{exec}/start")
            {
                await stream.WriteAsync("HTTP/1.1 101 Switching Protocols\r\nConnection: Upgrade\r\nUpgrade: tcp\r\n\r\n"u8.ToArray(), ct);
                try { Assert.Equal(0, await stream.ReadAsync(new byte[1], ct)); }
                catch (IOException e) when (e.InnerException is SocketException
                    { SocketErrorCode: SocketError.ConnectionReset or SocketError.ConnectionAborted }) { }
                closed.SetResult();
                return;
            }
            var restart = url == $"{prefix}containers/{id}/restart?t=10" && request.StartsWith("POST ");
            var code = restart ? "204 No Content" : url.EndsWith("/exec") ? "201 Created" : "200 OK";
            var body = url switch
            {
                _ when url == $"{prefix}containers/{id}/exec" => $$"""{"Id":"{{exec}}"}""",
                _ when url == $"{prefix}exec/{exec}/json" => $$"""{"ID":"{{exec}}","ContainerID":"{{id}}","Running":false}""",
                _ when restart => "",
                "/_ping" when !native => "",
                "/version" when !native => """{"ApiVersion":"1.45"}""",
                _ when url == prefix + "info" => native
                    ? """{"version":{"APIVersion":"5.2.0"},"host":{"hostname":"vm","security":{"rootless":true}},"store":{"graphRoot":"/data/root"}}"""
                    : """{"ID":"engine"}""",
                _ when url == prefix + "containers/json?all=true" =>
                    $$"""[{"Id":"{{id}}","State":"running","Labels":{},"IsInfra":false}]""",
                _ when url == $"{prefix}containers/{id}/json" =>
                    $$$"""{"Id":"{{{id}}}","State":{"Status":"running","Running":true,"StartedAt":"{{{start}}}"},"Config":{"Tty":true}}""",
                _ when url.StartsWith($"{prefix}containers/{id}/logs?") =>
                    native ? "\u0001\0\0\0\0\0\0\u0006ready\n" : "ready\n",
                _ => throw new InvalidDataException()
            };
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                $"HTTP/1.1 {code}\r\nConnection: close\r\nContent-Length: {body.Length}\r\n\r\n{body}"), ct);
        }

        var tasks = new TaskRegistry();
        await using var slot = new DesktopSlot(tasks);
        await using var owner = new DesktopSlot(tasks);
        var profile = provider == null ? Profile.ForTarget(new SocketTarget(SocketKind.Docker), path) :
            Profile.ForTarget(new DiscoveredTarget(native ? EngineSource.PodmanConnection : EngineSource.DockerContext,
                "vm", "unix://" + new Uri(path).AbsolutePath, provider.Value, EnginePrivilege.Unknown),
                label: "production", production: true);
        var read = provider == null ? await slot.SocketAsync(profile, kind, ct)
            : await slot.OpenEngineAsync(profile, new(profile), ct);
        Assert.True(read.CanOperate);
        Assert.Equal(path, read.Lease.Endpoint);
        var pin = new EnginePin(await read.EngineIdentityAsync(ct), read.OperationFingerprint());
        Assert.Equal(native ? "podman/vm/%2Fdata%2Froot/True" : "docker/engine", pin.Identity);
        Assert.Equal(RuntimeClient.SocketFingerprint(path), pin.SocketFingerprint);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            slot.WritableEngineAsync(read, pin.Identity, pin.SocketFingerprint, ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            owner.WritableEngineAsync(read, native ? "podman/vm/%2Fdata%2Froot/False" : "docker/other", pin.SocketFingerprint, ct));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            owner.WritableEngineAsync(read, pin.Identity, pin.SocketFingerprint, new(true)));
        Assert.Null(owner.Current);
        var row = Assert.Single(await read.ListAsync(ct));
        var source = (await read.OverviewAsync(row.Source, ct)).Evidence.Source;
        using var revoke = new CancellationTokenSource();
        var grant = new ExecAuthorization(read.Lease, ExecPermission.InteractiveShell, revoke.Token);
        var direct = await read.PreviewTerminalAsync(source, ContainerShell.Sh, grant, ct);
        Assert.Equal(read.Lease.Generation, direct.Generation);
        await Assert.ThrowsAsync<ArgumentException>(() => read.FollowLogsAsync(row.Source, pin, ct).ToListAsync().AsTask());
        await Assert.ThrowsAsync<ContainerIOException>(() => read.FollowLogsAsync(source, pin with { Identity = "other" }, ct).ToListAsync().AsTask());
        await Assert.ThrowsAsync<ContainerIOException>(() => read.FollowLogsAsync(source, pin with { SocketFingerprint = "other" }, ct).ToListAsync().AsTask());
        var denied = tasks.Snapshot().Where(t => t.Target == "follow logs").ToArray();
        Assert.Equal(2, denied.Length);
        Assert.All(denied, t => Assert.Equal(Outcome.Rejected, t.State));
        var changed = new Instance(source.Profile, source.Generation, id, id + "/2026-01-02T00:00:00Z");
        await Assert.ThrowsAsync<ContainerIOException>(() => read.FollowLogsAsync(changed, pin, ct).ToListAsync().AsTask());
        var entry = Assert.Single(await read.FollowLogsAsync(source, pin, ct).ToListAsync());
        Assert.Equal(source, entry.Source);
        Assert.Equal(Channel.Combined, entry.Channel);
        Assert.Equal("ready\n", entry.Text);

        var engine = await owner.WritableEngineAsync(read, pin.Identity, pin.SocketFingerprint, ct);
        Assert.True(read.CanOperate);
        Assert.False(engine.CanOperate);
        Assert.True(read.Lease.ReadOnly);
        Assert.False(engine.Lease.ReadOnly);
        Assert.Same(profile, engine.Lease.Profile);
        Assert.Equal(path, engine.Lease.Endpoint);
        Assert.Equal(pin.Identity, engine.Lease.Identity);
        Assert.Equal(pin.SocketFingerprint, engine.Lease.Fingerprint);
        Assert.NotEqual(read.Lease.Generation, engine.Lease.Generation);
        var directPlan = await read.PreviewContainerAsync(RuntimeAction.Restart, row.Source, ct);
        Assert.Equal(read.Lease.Generation, directPlan.Generation);
        Assert.Equal(WriteState.Rejected, (await engine.ConfirmAsync(directPlan, ct)).State);
        await Assert.ThrowsAsync<ArgumentException>(() => engine.FollowLogsAsync(source, pin, ct).ToListAsync().AsTask());
        var fresh = (await engine.OverviewAsync(Assert.Single(await engine.ListAsync(ct)).Source, ct)).Evidence.Source;
        await Assert.ThrowsAsync<ContainerIOException>(() => engine.PreviewTerminalAsync(fresh, ContainerShell.Sh, grant, ct));
        Assert.Equal(Outcome.Rejected, Assert.Single(tasks.Snapshot(), t => t.Target == "preview terminal" && t.Generation == engine.Lease.Generation).State);
        grant = new(engine.Lease, ExecPermission.InteractiveShell, revoke.Token);
        var review = await engine.PreviewTerminalAsync(fresh, ContainerShell.Sh, grant, ct);
        Assert.Equal(new ContainerAttempt(id, start), review.Attempt);
        Assert.Equal(engine.Lease.Generation, review.Generation);
        revoke.Cancel();
        await Assert.ThrowsAsync<ContainerIOException>(() => engine.ConfirmTerminalAsync(review, ct));
        Assert.Equal(Outcome.Rejected, Assert.Single(tasks.Snapshot(), t => t.Target == "container terminal").State);
        Assert.Equal(0, posts);
        var freshGrant = new ExecAuthorization(engine.Lease, ExecPermission.InteractiveShell, ct);
        var next = await engine.PreviewTerminalAsync(fresh, ContainerShell.Sh, freshGrant, ct);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var terminal = await engine.ConfirmTerminalAsync(next, lifetime.Token);
        var active = Assert.Single(tasks.Snapshot(), t => t.State == Outcome.Running);
        if (cancelTask) Assert.True(tasks.Cancel(active.Id));
        else lifetime.Cancel();
        await closed.Task.WaitAsync(ct);
        Assert.True(terminal.Closed.IsCancellationRequested);
        Assert.Equal(Outcome.Canceled, Assert.Single(tasks.Snapshot(), t => t.Id == active.Id).State);
        var current = Assert.Single(await engine.ListAsync(ct));
        var plan = await engine.PreviewContainerAsync(RuntimeAction.Restart, current.Source, ct);
        Assert.Equal(WriteState.Succeeded, (await engine.ConfirmAsync(plan, ct)).State);
        Assert.Equal(WriteState.Rejected, (await engine.ConfirmAsync(plan, ct)).State);

        var pending = await engine.PreviewContainerAsync(RuntimeAction.Restart, current.Source, ct);
        var pendingTerminal = await engine.PreviewTerminalAsync(fresh, ContainerShell.Sh, freshGrant, ct);
        using var replacement = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        File.Delete(path);
        replacement.Bind(new UnixDomainSocketEndPoint(path));
        replacement.Listen();
        Assert.NotEqual(pin.SocketFingerprint, read.OperationFingerprint());
        Assert.Equal(WriteState.Rejected, (await engine.ConfirmAsync(pending, ct)).State);
        Assert.Equal(WriteState.Rejected, (await read.ConfirmAsync(directPlan, ct)).State);
        await Assert.ThrowsAsync<ContainerIOException>(() => engine.ConfirmTerminalAsync(pendingTerminal, ct));
        await Assert.ThrowsAsync<ContainerIOException>(() => read.FollowLogsAsync(source, pin, ct).ToListAsync().AsTask());
        await using var other = new DesktopSlot(tasks);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            other.WritableEngineAsync(read, pin.Identity, pin.SocketFingerprint, ct));
        Assert.False(replacement.Poll(0, SelectMode.SelectRead));

        var retired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = engine.Lease.Lifetime.Register(retired.SetResult);
        await slot.DisconnectAsync(read.Lease);
        await retired.Task.WaitAsync(ct);
        Assert.True(engine.Lease.Lifetime.IsCancellationRequested);
        Assert.False(read.CanOperate);
        Assert.Throws<OperationCanceledException>(() => read.OperationFingerprint());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            other.WritableEngineAsync(read, pin.Identity, pin.SocketFingerprint, ct));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.ConfirmTerminalAsync(review, ct));
        timeout.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => server);
        Assert.Equal(1, follows);
        Assert.Equal(3, posts);
        Assert.DoesNotContain(tasks.Snapshot(), t => t.Target.Contains("ready"));
    }
}
