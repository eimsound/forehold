using System.Collections.Immutable;
using System.Net.Sockets;
using Xunit;
using Forehold.Connections;
using Forehold.Hosting;
using Forehold.Runtime;
using Forehold.Clusters;

namespace Forehold.Application.Tests;

public class Sessions
{
    static readonly Profile Docker = Profile.ForTarget(new SocketTarget(SocketKind.Docker), "/run/docker.sock");

    sealed class Api(bool block = false, string? inspect = null) : HttpMessageHandler
    {
        public int Calls;
        public TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            var id = new string('a', 64);
            if (path.EndsWith("/containers/json"))
            {
                Calls++;
                Started.TrySetResult();
                if (block) await Task.Delay(Timeout.Infinite, token);
            }
            var body = path switch
            {
                "/_ping" => "",
                "/version" => """{"ApiVersion":"1.45"}""",
                "/v1.45/containers/json" => $$"""[{"Id":"{{id}}","Labels":{"private":"secret"},"Ports":[{"PublicPort":8080,"PrivatePort":80,"Type":"tcp"},{"PublicPort":8081,"PrivatePort":81}]}]""",
                _ when path == $"/v1.45/containers/{id}/json" => inspect ?? $$"""{"Id":"{{id}}","Image":"sha256:{{id}}","Mounts":[{"Type":"volume","Name":"cache","Source":"/private","RW":false,"Destination":"/data"}],"NetworkSettings":{"Ports":{"80/udp":[{"HostIp":"127.0.0.1","HostPort":"9000"}],"42/tcp":null} },"Config":{"Env":["KEY=secret"],"Tty":true}, "State":{"StartedAt":"2025-01-01T00:00:00Z","Health":{"Status":"healthy"} } }""",
                _ when path == $"/v1.45/containers/{id}/logs" => "hello",
                _ => throw new InvalidDataException()
            };
            return new(System.Net.HttpStatusCode.OK) { Content = new StringContent(body) };
        }
    }

    [Fact]
    public async Task ManifestAndCollectionPresence()
    {
        var id = new string('a', 64);
        var json = $$"""
            {"Id":"{{id}}","Mounts":[],"NetworkSettings":{"Ports":{} },
             "ImageManifestDescriptor":{"mediaType":"application/vnd.oci.image.manifest.v1+json",
             "digest":"sha256:{{id}}","platform":{"os":"linux","architecture":"arm","variant":"v7"} } }
            """;
        await using var slot = new DesktopSlot(new());
        var engine = await slot.SocketAsync(Docker, EngineKind.Docker, fixture: () => new Api(inspect: json));
        var info = await engine.OverviewAsync(Assert.Single(await engine.ListAsync()).Source);
        Assert.Equal(new Diagnostics.ImageDigest(Diagnostics.DigestKind.Manifest, "sha256:" + id, "linux/arm/v7"),
            info.Evidence.Digest);
        Assert.Null(info.Evidence.EnvironmentKeys);
        Assert.Empty(info.Evidence.Mounts!);
        Assert.Empty(info.Evidence.Ports!);
    }

    [Fact]
    public async Task ProjectionAndFailedReplacement()
    {
        await using var slot = new DesktopSlot(new());
        var engine = await slot.SocketAsync(Docker, EngineKind.Docker, fixture: () => new Api());
        var row = Assert.Single(await engine.ListAsync());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => engine.PreviewContainerAsync(RuntimeAction.Start, row.Source));
        Assert.True(row.HasHostPort(8080));
        Assert.False(row.HasHostPort(8081));
        var info = await engine.OverviewAsync(row.Source);
        Assert.Equal("KEY", Assert.Single(info.Evidence.EnvironmentKeys!));
        Assert.Equal("healthy", info.Health);
        Assert.Equal(new ExposedPort(42, "tcp", 1), Assert.Single(info.ExposedPorts));
        Assert.Equal(Diagnostics.DigestKind.Configuration, info.Evidence.Digest!.Kind);
        Assert.Null(info.Evidence.Digest.Platform);
        Assert.Equal(new Diagnostics.Mount(row.Source.Profile, "volume", "cache", "/data", true),
            Assert.Single(info.Evidence.Mounts!));
        Assert.Equal(new Diagnostics.Port(row.Source.Profile, "127.0.0.1", 9000, 80, "udp"),
            Assert.Single(info.Evidence.Ports!));
        var line = Assert.Single(await engine.LogsAsync(info.Evidence.Source));
        Assert.NotEqual(info.Evidence.Source, line.Source);
        Assert.Equal(row.Source, line.Source);
        Assert.Equal("hello", line.Text);
        await Assert.ThrowsAsync<ArgumentException>(() => slot.SocketAsync(Docker, EngineKind.Podman));
        Assert.Null(slot.Current);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.ListAsync());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => slot.NodeAsync(Profile.Create("/tmp/node"), Nodes.NodeAuthorization.Denied));
    }

    [Theory]
    [InlineData(SocketKind.Node)]
    [InlineData(SocketKind.Containerd)]
    public async Task MissingNodeDoesNotConfirmReads(SocketKind kind)
    {
        var tasks = new TaskRegistry();
        await using var slot = new DesktopSlot(tasks);
        var profile = Profile.ForTarget(new SocketTarget(kind), "/tmp/" + Guid.NewGuid());
        var node = await slot.NodeAsync(profile, Nodes.NodeAuthorization.ReadDiagnostics);
        var version = await node.VersionAsync();
        Assert.NotEqual(Nodes.ReadState.Available, version.State);
        await node.InventoryAsync("default");
        var reads = tasks.Snapshot().Where(t => !t.Target.StartsWith("open ")).ToArray();
        Assert.Equal(2, reads.Length);
        Assert.All(reads, t => Assert.Contains(t.State, new[] { Outcome.Unknown, Outcome.Rejected }));
    }

    [Fact]
    public async Task TypedRemoteMismatch()
    {
        await using var slot = new DesktopSlot(new());
        await Assert.ThrowsAsync<ArgumentException>(() => slot.PipeAsync(Profile.ForTarget(new PipeTarget("one")), "npipe:////./pipe/two"));
        await Assert.ThrowsAsync<ArgumentException>(() => slot.SshAsync(Profile.ForTarget(new DockerSshTarget("host", "user", 22)), "host", "user", 23));
        var tls = Profile.ForTarget(new TlsTarget("https://localhost", "/ca", "/cert", "/key"));
        await Assert.ThrowsAsync<ArgumentException>(() => slot.TlsAsync(tls, EngineKind.Docker, new("https://localhost"), "/ca", "/cert", "/other"));
        Assert.Null(slot.Current);
    }

    [Fact]
    public async Task SharedCancellation()
    {
        var tasks = new TaskRegistry();
        await using var slot = new DesktopSlot(tasks);
        var api = new Api(true);
        IEngineInventoryReads engine = await slot.SocketAsync(Docker, EngineKind.Docker, fixture: () => api);
        using var stop = new CancellationTokenSource();
        var first = engine.ListAsync(stop.Token);
        var second = engine.ListAsync(default);
        await api.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.False(second.IsCompleted);
        Assert.True(tasks.Cancel(Assert.Single(tasks.Snapshot(), x => x.State == Outcome.Running).Id));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
        Assert.Equal(1, api.Calls);
    }

    [Fact]
    public async Task LastSubscriberCancelsTheHostRead()
    {
        using var selection = new Session();
        var lists = new SharedContainerList(selection.Activate(Docker, Docker.LocalPath, "engine", "pin"));
        using var stop = new CancellationTokenSource();
        CancellationToken host = default;
        var response = new TaskCompletionSource<ImmutableArray<EngineRow>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = lists.ListAsync(token =>
        {
            host = token;
            return response.Task;
        }, stop.Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.True(host.IsCancellationRequested);
        response.SetResult([]);
    }

    [Fact]
    public async Task SharedListRejectsLateSuccessEvenIfTheHostIgnoresCancellation()
    {
        using var selection = new Session();
        var lease = selection.Activate(Docker, Docker.LocalPath, "engine", "pin");
        var lists = new SharedContainerList(lease);
        var response = new TaskCompletionSource<ImmutableArray<EngineRow>>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        Task<ImmutableArray<EngineRow>> Read(CancellationToken token)
        {
            calls++;
            return response.Task;
        }

        var first = lists.ListAsync(Read, default);
        var second = lists.ListAsync(Read, default);
        selection.Invalidate(lease);
        response.SetResult([]);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => lists.ListAsync(Read, default));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task FailedSwitchCancelsInflightList()
    {
        await using var slot = new DesktopSlot(new());
        var api = new Api(true);
        var first = await slot.SocketAsync(Docker, EngineKind.Docker, fixture: () => api);
        var pending = first.ListAsync();
        await api.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await Assert.ThrowsAsync<ArgumentException>(() => slot.SocketAsync(Docker, EngineKind.Podman));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        var next = await slot.SocketAsync(Docker, EngineKind.Docker, fixture: () => new Api());
        await slot.DisconnectAsync(first.Lease);
        Assert.Same(next.Lease, slot.Current);
    }

    [Fact]
    public async Task CandidateImport()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(dir.FullName, "config");
            File.WriteAllText(file, "apiVersion: v1\nkind: Config\ncontexts:\n- name: dev\n  context: {}\n- name: Dev\n  context: {}\n");
            await using var slot = new DesktopSlot(new());
            var session = await slot.CandidatesAsync(Profile.Create(file));
            var store = new ProfileStore(Path.Combine(dir.FullName, "profiles"));
            Assert.Equal(2, store.ImportContexts(file, session.Contexts).Length);
            Assert.False(session.Active);
            await Assert.ThrowsAsync<InvalidOperationException>(() => session.PodsAsync("default"));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task Restricted()
    {
        await using var api = await NativeApi.StartAsync();
        await using var slot = new DesktopSlot(new());
        var profile = api.Limited;
        var session = await slot.CandidatesAsync(profile);
        Assert.Equal(State.Ok, await session.ApproveAsync());
        var pods = await session.PodsAsync("forehold");
        Assert.Equal(State.Ok, pods.State);
        Assert.NotEmpty(pods.Items);
        var denied = await session.ReadAsync(new() { Operation = Operation.List, Scope = Scope.Cluster, Version = "v1", Resource = "namespaces" });
        Assert.Equal(State.Denied, denied.State);
        var pin = Convert.ToHexString(session.Candidates.Fingerprint.Span);
        var ns = "forehold";
        var target = new Reference { Namespace = ns, Name = "web", Kind = "Deployment" };
        Assert.Throws<UnauthorizedAccessException>(() => { _ = session.PreviewScaleAsync(target, 3); });
        var tasks = new TaskRegistry();
        await using var actions = new DesktopSlot(tasks);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            actions.PinnedCandidatesAsync(profile, "", "", "00", scale: true));
        var active = await actions.PinnedCandidatesAsync(profile, "", "", pin, scale: true);
        Assert.Equal(State.Ok, await active.ApproveAsync());
        var deployments = await active.ReadAsync(new() { Operation = Operation.List, Group = "apps", Version = "v1",
            Resource = "deployments", Scope = Scope.Namespace, Namespace = ns });
        target.Uid = deployments.Rows.Single(r => r.Name == "web").Uid;
        var pending = active.PreviewScaleAsync(target, 3);
        target.Uid = "wrong";
        var preview = await pending;
        Assert.Equal(State.Ok, preview.State);
        Assert.Equal(3, preview.Plan!.Server);
        Assert.Equal(State.Conflict, (await active.PreviewScaleAsync(target, 3)).State);
        Assert.Contains(tasks.Snapshot(), t => t.Generation == active.Lease.Generation &&
            t.Target.StartsWith("PreviewScale") && t.State == Outcome.Rejected);
        await actions.DisconnectAsync(active.Lease);
        Assert.Throws<OperationCanceledException>(() => { _ = active.ConfirmScaleAsync(preview.Plan.Token); });
    }

    [Fact]
    public async Task EngineSmoke()
    {
        await using var slot = new DesktopSlot(new());
        if (Environment.GetEnvironmentVariable("FOREHOLD_DOCKER_LIST") == "1")
            await (await slot.SocketAsync(Docker, EngineKind.Docker)).ListAsync();
        if (Environment.GetEnvironmentVariable("FOREHOLD_PODMAN_SOCKET") is string socket)
            await (await slot.SocketAsync(Profile.ForTarget(new SocketTarget(SocketKind.Podman), socket), EngineKind.Podman)).ListAsync();
    }

    [Fact]
    public async Task PinnedEngineRecordsFailedDispatch()
    {
        if (!OperatingSystem.IsLinux()) return;
        var path = "/tmp/" + Guid.NewGuid().ToString("N");
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(path));
        listener.Listen();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        async Task Serve()
        {
            while (true)
            {
                using var socket = await listener.AcceptAsync(timeout.Token);
                using var stream = new NetworkStream(socket);
                using var reader = new StreamReader(stream);
                var request = await reader.ReadLineAsync(timeout.Token);
                while (await reader.ReadLineAsync(timeout.Token) is { Length: > 0 }) { }
                var body = request!.Split(' ')[1] switch
                {
                    "/_ping" => "",
                    "/version" => """{"ApiVersion":"1.45"}""",
                    "/v1.45/info" => """{"ID":"engine"}""",
                    _ => ""
                };
                var post = request.StartsWith("POST ");
                var status = post ? "403 Forbidden" : "200 OK";
                await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 {status}\r\nConnection: close\r\nContent-Length: {body.Length}\r\n\r\n{body}"));
                if (post) return;
            }
        }
        var tasks = new TaskRegistry();
        await using var slot = new DesktopSlot(tasks);
        var pin = RuntimeClient.SocketFingerprint(path);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            slot.WritableSocketAsync(Docker, EngineKind.Podman, "docker/engine", pin));
        var server = Serve();
        var profile = Profile.ForTarget(new SocketTarget(SocketKind.Docker), path);
        var engine = await slot.WritableSocketAsync(profile, EngineKind.Docker, "docker/engine", pin, token: timeout.Token);
        var plan = await engine.PreviewPullAsync("demo", "v1");
        Assert.Equal(WriteState.Failed, (await engine.ConfirmAsync(plan)).State);
        await server;
        Assert.Contains(tasks.Snapshot(), t => t.Target == "confirm Pull" && t.State == Outcome.Rejected);
        Assert.Equal(WriteState.Rejected, (await engine.ConfirmAsync(plan)).State);
        await slot.DisconnectAsync(engine.Lease);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.PreviewPullAsync("demo", "v2"));
    }
}

public class PodLogs
{
    [Theory]
    [InlineData("containerd://A")]
    [InlineData("")]
    public async Task PreviousExecutionAcrossRestart(string id)
    {
        using var session = new Session();
        var lease = session.Activate(Profile.Create("/config"), "endpoint", "identity", "fingerprint");
        var container = new Clusters.Container { Name = "app", RuntimeId = id, Restarts = 2, Init = true };
        var detail = new Reply { State = State.Ok, Rows = { new Row { Namespace = "ns", Uid = "uid", Name = "pod", Containers = { container } } } };
        PodSnapshot Snapshot() => Assert.Single(ClusterSession.ProjectPods(detail, lease));
        int calls = 0;
        Task<Reply> Read(Request request, CancellationToken token)
        {
            calls++;
            Assert.Equal(Operation.CheckedLogs, request.Operation);
            Assert.Equal(("", "v1", "pods", Scope.Namespace), (request.Group, request.Version, request.Resource, request.Scope));
            Assert.Equal(("ns", "pod", "uid", "app"), (request.Namespace, request.Name, request.Uid, request.Container));
            Assert.Equal(container.Restarts == 3, request.Previous);
            Assert.True(request.Attempt!.Init);
            Assert.True(request.Attempt.HasRestarts);
            Assert.Equal(container.Restarts, request.Attempt.Restarts);
            Assert.Equal(container.RuntimeId, request.Attempt.RuntimeId);
            Assert.Equal(container.LastRuntimeId, request.Attempt.LastRuntimeId);
            return Task.FromResult(new Reply { State = State.Ok });
        }

        var first = Snapshot();
        var selection = new Diagnostics.Logs([first.Overview.Evidence.Source], 2, 100);
        var current = await ClusterSession.ReadLogsAsync(first, false, lease, Read);
        Assert.Equal(1, calls);
        Assert.True(selection.Append(current.Entry!));

        container.Restarts = 3;
        container.RuntimeId = "containerd://B";
        container.LastRuntimeId = id;
        var next = Snapshot();
        Assert.Equal(id == "" ? null : id, next.LastRuntimeId);
        var previous = await ClusterSession.ReadLogsAsync(next, true, lease, Read);
        Assert.Equal(id == "" ? "app/2" : id, previous.Entry!.Source.ContainerInstanceId);
        Assert.True(selection.Append(previous.Entry));

        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task CheckedReadNeverFallsBackOrPublishesAfterRevocation()
    {
        using var session = new Session();
        var lease = session.Activate(Profile.Create("/config"), "endpoint", "identity", "fingerprint");
        var row = new Row { Namespace = "ns", Uid = "uid", Name = "pod",
            Containers = { new Clusters.Container { Name = "app", Restarts = 0 } } };
        var pod = Assert.Single(ClusterSession.ProjectPods(new Reply { State = State.Ok, Rows = { row } }, lease));
        int calls = 0;
        Task<Reply> UncheckedLogs(Request request, CancellationToken token)
        {
            calls++;
            // Unchecked logs must never substitute for an attempt-bound read.
            return Task.FromResult(request.Operation == Operation.Logs
                ? new Reply { State = State.Ok, Log = System.Text.Encoding.UTF8.GetBytes("unchecked") }
                : new Reply { State = State.Invalid });
        }

        await Assert.ThrowsAsync<ArgumentException>(() => ClusterSession.ReadLogsAsync(pod, true, lease, UncheckedLogs));
        Assert.Equal(0, calls);
        var stale = await ClusterSession.ReadLogsAsync(pod, false, lease, UncheckedLogs);
        Assert.Equal(State.Invalid, stale.State);
        Assert.Null(stale.Entry);
        Assert.Equal(1, calls);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ClusterSession.ReadLogsAsync(pod, false, lease, (request, _) =>
            {
                Assert.True(request.Attempt!.HasRestarts);
                Assert.Equal(0, request.Attempt.Restarts);
                session.Invalidate(lease);
                return Task.FromResult(new Reply { State = State.Ok, Log = System.Text.Encoding.UTF8.GetBytes("discard") });
            }));
    }
}
