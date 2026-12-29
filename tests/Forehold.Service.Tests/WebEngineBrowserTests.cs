using System.Net;
using System.Text.Json.Nodes;
using Forehold.Connections;
using Forehold.Hosting;
using Forehold.Runtime;
using ContainerManager = Forehold.Application.ContainerManager;
using Xunit;

namespace Forehold.Desktop;

internal sealed record ResourceRow(string Id, Forehold.Application.EngineRow? Container);
internal sealed class InventoryTooLargeException : Exception;
internal static class Words
{
}

internal static partial class WebApi
{
    internal static Func<Guid, string, JsonObject, CancellationToken, Task<JsonObject>> Handler = null!;
    public static Task<JsonObject> Post(Guid tab, string route, JsonObject request, CancellationToken token) =>
        Handler(tab, route, request, token);
    public static Task<JsonObject> Post(string route, JsonObject request, CancellationToken token) =>
        Handler(Guid.Empty, route, request, token);
    internal static CancellationToken PageLifetime;
    internal static readonly HashSet<string> Registered = [];
    internal static void Open(string tab) => Assert.True(Registered.Add(tab));
    internal static void Forget(string tab) => Assert.True(Registered.Remove(tab));
}

internal sealed partial class WebStream
{
    internal static Func<JsonObject, Guid?, CancellationToken, Task<WebStream>> OpenAsync = null!;
}

public partial class WebEngineBrowserTests : IDisposable
{
    readonly TaskRegistry tasks = new();
    readonly Session selection = new();
    readonly Profile profile = Profile.ForTarget(new SocketTarget(SocketKind.Docker), "/fixture.sock");

    public void Dispose()
    {
        selection.Dispose();
        WebApi.Handler = null!;
        WebStream.OpenAsync = null!;
        WebApi.PageLifetime = default;
        WebApi.Registered.Clear();
    }

    [Fact]
    public async Task IndependentReadersRejectForeignReviewAndKeepTheirIdsAcrossReconnect()
    {
        var other = new TaskRegistry();
        var first = WebChannel.For(tasks);
        var second = WebChannel.For(other);
        Assert.NotEqual(Guid.Empty, first.Tab);
        Assert.NotEqual(first.Tab, second.Tab);
        Assert.Empty(WebApi.Registered);

        var calls = new List<(Guid, string)>();
        WebApi.Handler = (tab, route, request, _) =>
        {
            calls.Add((tab, route));
            Assert.Contains(tab.ToString("D"), WebApi.Registered);
            if (route == "engine/open")
                return Task.FromResult<JsonObject>(new()
                {
                    ["session"] = "reader", ["api"] = "1.47", ["actions"] = new JsonArray("Pull")
                });
            Assert.Equal("reader", (string?)request["session"]);
            return Task.FromResult<JsonObject>(new() { ["identity"] = tab.ToString("D") });
        };
        await using var left = new DesktopSlot(tasks);
        await using var right = new DesktopSlot(other);
        var a = await left.SocketAsync(profile, EngineKind.Docker, default, null);
        var b = await right.SocketAsync(profile, EngineKind.Docker, default, null);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => a.BindWriteAsync(other, RuntimeAction.Pull, null, default));
        Assert.Same(b.Lease, right.Current);
        await left.DisconnectAsync(a.Lease);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => a.EngineIdentityAsync(default));
        var next = await left.SocketAsync(profile, EngineKind.Docker, default, null);
        Assert.NotEqual(a.Lease.Generation, next.Lease.Generation);
        Assert.Equal(second.Tab.ToString("D"), await b.EngineIdentityAsync(default));
        Assert.Equal(first.Tab.ToString("D"), await next.EngineIdentityAsync(default));
        Assert.Equal([(first.Tab, "engine/open"), (second.Tab, "engine/open"), (first.Tab, "engine/close"),
            (first.Tab, "engine/open"), (second.Tab, "engine/identity"), (first.Tab, "engine/identity")], calls);
    }

    [Fact]
    public async Task RetiredReaderCannotDispatchEvenDuringDisposal()
    {
        var calls = new List<string>();
        WebApi.Handler = (_, route, _, _) =>
        {
            calls.Add(route);
            return Task.FromResult<JsonObject>(new()
            {
                ["session"] = "reader", ["api"] = "1.47", ["actions"] = new JsonArray()
            });
        };
        var slot = new DesktopSlot(tasks);
        var reader = await slot.SocketAsync(profile, EngineKind.Docker, default, null);
        await WebApi.CloseWorkspaceAsync(tasks);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.EngineIdentityAsync(default));
        await slot.DisposeAsync();
        Assert.Null(slot.Current);
        Assert.Equal(["engine/open", "close"], calls);
    }

    [Fact]
    public async Task RetirementCancelsOnlyItsOwnRequestsAndCannotResurrect()
    {
        var first = WebChannel.For(tasks);
        var second = WebChannel.For(new());
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = new List<Guid>();
        WebApi.Handler = async (tab, route, _, token) =>
        {
            if (route == "close")
            {
                closed.Add(tab);
                await finish.Task.WaitAsync(token);
            }
            else if (tab == first.Tab) await Task.Delay(Timeout.Infinite, token);
            return new();
        };
        var pending = first.Post("kube/review", new());
        await second.Post("compose/open", new());
        var close = WebApi.CloseWorkspaceAsync(tasks);
        Assert.Same(close, WebApi.CloseWorkspaceAsync(tasks));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(3)));
        await second.Post("compose/save", new());
        finish.SetResult();
        await close;
        Assert.Equal(first.Tab, Assert.Single(closed));
        Assert.Equal(second.Tab.ToString("D"), Assert.Single(WebApi.Registered));
        Assert.Same(first, WebChannel.For(tasks));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.Post("compose/close", new()));
        await WebApi.CloseWorkspaceAsync(tasks);
        Assert.Single(closed);
    }

    [Fact]
    public async Task FailedCloseLeavesPagehideFallbackAndRejectsLateResponse()
    {
        var channel = WebChannel.For(tasks);
        var response = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        WebApi.Handler = (_, route, _, _) => route == "close" ? throw new HttpRequestException() : response.Task;
        var pending = channel.Post("kube/read-yaml", new());
        await WebApi.CloseWorkspaceAsync(tasks);
        response.SetResult(new());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(channel.Tab.ToString("D"), Assert.Single(WebApi.Registered));
    }

    [Fact]
    public async Task UnusedOrCanceledWorkspaceNeverPosts()
    {
        WebApi.Handler = (_, _, _, _) => throw new InvalidOperationException();
        var channel = WebChannel.For(tasks);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => channel.Post("engine/open", new(), new(true)));
        await WebApi.CloseWorkspaceAsync(tasks);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WebChannel.For(tasks).Post("engine/open", new()));
        Assert.Empty(WebApi.Registered);
    }

    [Fact]
    public async Task PageCancellationStopsAllChannelsWithoutCleanupRequests()
    {
        using var page = new CancellationTokenSource();
        WebApi.PageLifetime = page.Token;
        WebApi.Handler = async (_, route, _, token) =>
        {
            Assert.NotEqual("close", route);
            await Task.Delay(Timeout.Infinite, token);
            return new();
        };
        var a = WebChannel.For(tasks).Post("engine/open", new());
        var b = WebChannel.For(new()).Post("kube/review", new());
        page.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => a.WaitAsync(TimeSpan.FromSeconds(3)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => b.WaitAsync(TimeSpan.FromSeconds(3)));
        await WebApi.CloseWorkspaceAsync(tasks);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContainerListSharesOneRequestAndTaskUntilTheLastReaderLeaves(bool expire)
    {
        var response = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        WebApi.Handler = (_, route, _, _) =>
        {
            if (route == "engine/open")
                return Task.FromResult<JsonObject>(new()
                {
                    ["session"] = "reader", ["api"] = "1.47", ["actions"] = new JsonArray()
                });
            if (route == "engine/close") return Task.FromResult(new JsonObject());
            Assert.Equal("engine/containers", route);
            calls++;
            return response.Task;
        };
        await using var slot = new DesktopSlot(tasks);
        Forehold.Application.IEngineInventoryReads reader = await slot.SocketAsync(profile, EngineKind.Docker, default, null);
        int changes = 0;
        tasks.ActiveChanged += () => Interlocked.Increment(ref changes);
        using var stop = new CancellationTokenSource();
        var first = reader.ListAsync(stop.Token);
        var second = reader.ListAsync(default);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.False(second.IsCompleted);
        Assert.Equal(Outcome.Running, Assert.Single(tasks.Snapshot(), t => t.Target == "containers").State);
        Assert.Equal(1, changes);
        if (expire) await slot.DisconnectAsync(slot.Current!);
        response.SetResult(new() { ["data"] = new JsonArray() });
        if (expire) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
        else Assert.Empty(await second);
        Assert.Equal(expire ? Outcome.Canceled : Outcome.Confirmed,
            Assert.Single(tasks.Snapshot(), t => t.Target == "containers").State);
        Assert.Equal(2, changes);
        Assert.Equal(1, calls);

        if (expire) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.ListAsync(default));
        else Assert.Empty(await reader.ListAsync(default));
        Assert.Equal(expire ? 1 : 2, calls);
    }

    [Fact]
    public async Task OlderContainerProjectionHasNoInventedHints()
    {
        var id = new string('a', 64);
        WebApi.Handler = (_, route, _, _) => Task.FromResult(route switch
        {
            "engine/open" => new JsonObject { ["session"] = "reader", ["api"] = "1.47", ["actions"] = new JsonArray() },
            "engine/containers" => JsonNode.Parse($$"""
                {"data":[{"Id":"{{id}}","Names":["web"],"Ports":[],"Project":"shop","Service":"web"}]}
                """)!.AsObject(),
            "engine/close" => new JsonObject(),
            _ => throw new InvalidOperationException()
        });
        await using var slot = new DesktopSlot(tasks);
        var reader = await slot.SocketAsync(profile, EngineKind.Docker, default, null);
        var row = Assert.Single(await reader.ListAsync(default));
        Assert.Equal("shop", row.Project);
        Assert.Empty(row.ExposedPorts);
        Assert.Null(row.OneOff);
        Assert.Null(row.Ordinal);
        Assert.Null(row.Infrastructure);
        Assert.False(row.HasHostPort(80));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InventoryAndInspectRoundTrip(bool podman)
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var fixture = new Forehold.Service.Tests.WebEngineTests.Fixture(podman);
        await fixture.Start();
        var id = new string('a', 64);
        var pod = new string('b', 64);
        var fields = podman
            ? $$"""
                "Pod":"{{pod}}","PodName":"group","IsInfra":false,
                "Ports":[{"host_port":9000,"container_port":80},{"container_port":81,"protocol":"udp"}]
                """
            : """
                "Ports":[{"PublicPort":9000,"PrivatePort":80,"Type":"tcp"},{"PrivatePort":81,"Type":"udp"}]
                """;
        fixture.ContainerBody = $$"""
            [{"Id":"{{id}}","Names":["web"],"Labels":{
              "com.docker.compose.project":"shop","com.docker.compose.service":"web",
              "com.docker.compose.oneoff":"True","com.docker.compose.container-number":"2",
              "com.docker.compose.project.working_dir":"/hidden","com.docker.compose.project.config_files":"hidden.yml",
              "PODMAN_SYSTEMD_UNIT":"hidden.service","com.docker.swarm.service.id":"hidden",
              "io.kubernetes.pod.name":"hidden","arbitrary":"hidden"},{{fields}}}]
            """;
        fixture.InspectBody = $$$"""
            {"Id":"{{{id}}}","Name":"web","State":{"StartedAt":"time1"},
             "Config":{"Env":["KEY=hidden"],"Labels":{"hidden":"hidden"},"Tty":true,
               "ExposedPorts":{"80/tcp":{},"82/tcp":{} } },
             "NetworkSettings":{"Ports":{"80/tcp":[{"HostIp":"127.0.0.1","HostPort":"9000"}],"81/udp":null} },
             "Mounts":[{"Type":"bind","Source":"/hidden","Destination":"/target","RW":true}]}
            """;
        WebApi.Handler = async (tab, route, request, ct) =>
        {
            Assert.Equal(WebChannel.For(tasks).Tab, tab);
            var result = await fixture.Gateway.Handle(route["engine/".Length..], request, ct);
            var json = result.ToJsonString();
            if (route == "engine/containers") Assert.Contains("arbitrary", json);
            return JsonNode.Parse(json)!.AsObject();
        };
        await using var slot = new DesktopSlot(tasks);
        var target = fixture.Config.Profiles![0];
        var reader = await slot.SocketAsync(target, podman ? EngineKind.Podman : EngineKind.Docker, default, null);
        var calls = fixture.Calls;
        var row = Assert.Single(await reader.ListAsync(default));
        Assert.Equal(id, row.Source.WorkloadId);
        Assert.Equal(reader.Lease.Generation, row.Source.Generation);
        Assert.Equal("shop", row.Project);
        Assert.Equal("web", row.Service);
        Assert.Equal(2, row.Ordinal);
        Assert.True(row.OneOff);
        Assert.Equal(podman ? pod : null, row.PodId);
        Assert.Equal(podman ? "group" : null, row.PodName);
        Assert.Equal(podman ? false : (bool?)null, row.Infrastructure);
        Assert.Equal(ContainerManager.Compose | ContainerManager.Systemd | ContainerManager.Swarm |
            ContainerManager.Cluster | (podman ? ContainerManager.Pod : ContainerManager.None), row.ManagedBy);
        Assert.Equal(new ExposedPort(81, "udp", 1), Assert.Single(row.ExposedPorts));
        Assert.False(row.HasHostPort(81, "udp"));
        Assert.True(row.HasHostPort(9000));
        Assert.Equal(++calls, fixture.Calls);

        var overview = await reader.OverviewAsync(row.Source, default);
        Assert.Equal("web", overview.Name);
        Assert.True(overview.Tty);
        Assert.Equal(2, overview.ExposedPorts.Length);
        Assert.Contains(new ExposedPort(81, "udp", 1), overview.ExposedPorts);
        Assert.Contains(new ExposedPort(82, "tcp", 1), overview.ExposedPorts);
        Assert.Equal(row.Source.Profile, Assert.Single(overview.Evidence.Ports!).HostScope);
        Assert.Equal(row.Source.Profile, Assert.Single(overview.Evidence.Mounts!).HostScope);
        Assert.Equal("KEY", Assert.Single(overview.Evidence.EnvironmentKeys!));
        Assert.Equal(++calls, fixture.Calls);
        if (!podman)
        {
            var volume = (await reader.VolumesAsync(default))["data"];
            Assert.Equal("shop", volume.Project);
            Assert.NotNull(volume.Labels);
            Assert.Equal("hidden", volume.Mountpoint);
            var network = (await reader.NetworksAsync(default))["net"];
            Assert.Equal("shop", network.Project);
            Assert.NotNull(network.Labels);
            Assert.Equal(calls + 2, fixture.Calls);
        }
    }

    [Theory]
    [InlineData(RuntimeAction.Create)]
    [InlineData(RuntimeAction.RemoveImage)]
    public async Task SelectedImageRoundTrip(RuntimeAction action)
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var fixture = new Forehold.Service.Tests.WebEngineTests.Fixture();
        fixture.State = "";
        await fixture.Start();
        WebApi.Handler = async (tab, route, request, ct) =>
        {
            Assert.Equal(WebChannel.For(tasks).Tab, tab);
            var result = await fixture.Gateway.Handle(route["engine/".Length..],
                JsonNode.Parse(request.ToJsonString())!.AsObject(), ct);
            return JsonNode.Parse(result.ToJsonString())!.AsObject();
        };
        await using var slot = new DesktopSlot(tasks);
        var target = fixture.Config.Profiles![0];
        var reader = await slot.SocketAsync(target, EngineKind.Docker, default, null);
        Assert.True(reader.CanConfigureCreate);
        Assert.True(reader.Allows(action));
        var image = Assert.Single(await reader.ImagesAsync(default)).Key;
        var (session, _) = await reader.BindWriteAsync(tasks, action, new ResourceRow(image, null), default);
        var options = new CreateOptions("demo", image, ["serve", "hello world"],
            new Dictionary<string, string> { ["MODE"] = "hidden" },
            new Dictionary<int, int> { [8080] = 80 }, new Dictionary<string, string> { ["data"] = "/data" },
            "unless-stopped", 500000000, 33554432);
        if (action == RuntimeAction.Create)
        {
            await Assert.ThrowsAsync<ArgumentException>(() =>
                session.PreviewAsync("demo", "", default, options with { ImageId = "other" }));
        }
        var plan = await session.PreviewAsync("demo", "", default, action == RuntimeAction.Create ? options : null);
        Assert.Equal(0, fixture.Writes);
        Assert.False(reader.Lease.ReadOnly);
        Assert.False(session.Lease.ReadOnly);
        Assert.Same(reader.Lease, session.Lease);
        Assert.Equal(reader.Lease.Generation, plan.Generation);
        Assert.Contains(image, plan.Preview);
        Assert.Equal(WriteState.Succeeded, (await session.ConfirmAsync(plan, default)).State);
        Assert.Equal(1, fixture.Writes);
        if (action == RuntimeAction.RemoveImage) Assert.Contains("force=false&noprune=true", fixture.Removed);
        else
        {
            Assert.Contains("MODE=hidden", plan.Preview);
            Assert.Contains("hello world", plan.Preview);
            var body = JsonNode.Parse(fixture.Body!)!;
            Assert.Equal("MODE=hidden", (string?)body["Env"]![0]);
            var host = body["HostConfig"]!;
            Assert.Equal(500000000, (long?)host["NanoCpus"]);
            Assert.Equal(33554432, (long?)host["Memory"]);
            Assert.Equal("unless-stopped", (string?)host["RestartPolicy"]!["Name"]);
            Assert.Equal("127.0.0.1", (string?)host["PortBindings"]!["80/tcp"]![0]!["HostIp"]);
            Assert.Equal("data", (string?)host["Mounts"]![0]!["Source"]);
        }
    }

    Task<WriteResult> Confirm(CancellationToken token = default)
    {
        var lease = selection.Activate(profile, profile.LocalPath, "identity", "pin", false);
        var writer = new EngineSession(tasks, lease, EngineKind.Docker,
            new("session", "review", RuntimeAction.Create, "identity", "pin"));
        return writer.ConfirmAsync(new(lease.Generation, RuntimeAction.Create, "demo", "preview",
            DateTimeOffset.UtcNow.AddMinutes(1), "ticket"), token);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(409)]
    public async Task CreateDeniedBeforeDispatchIsRejected(int status)
    {
        WebApi.Handler = (_, route, request, _) =>
        {
            Assert.Equal("engine/confirm", route);
            Assert.Equal("ticket", request["confirmation"]!.GetValue<string>());
            throw new HttpRequestException(null, null, (HttpStatusCode)status);
        };
        var result = await Confirm();
        Assert.Equal(WriteState.Rejected, result.State);
        Assert.Equal(status, result.HttpStatus);
        Assert.Equal(Outcome.Rejected, Assert.Single(tasks.Snapshot()).State);
    }

    [Theory]
    [InlineData(408)]
    [InlineData(502)]
    [InlineData(null)]
    public async Task LostConfirmationRemainsUncertain(int? status)
    {
        WebApi.Handler = (_, _, _, _) => throw new HttpRequestException(null, null, (HttpStatusCode?)status);
        if (status == 408) await Assert.ThrowsAsync<TimeoutException>(() => Confirm());
        else await Assert.ThrowsAsync<HttpRequestException>(() => Confirm());
        Assert.Equal(Outcome.Unknown, Assert.Single(tasks.Snapshot()).State);
    }

    [Fact]
    public async Task CompletedEngineFailureSurvivesConcurrentCancellation()
    {
        using var stop = new CancellationTokenSource();
        WebApi.Handler = (_, _, _, _) =>
        {
            stop.Cancel();
            return Task.FromResult<JsonObject>(new() { ["state"] = "Failed", ["status"] = 409 });
        };
        var result = await Confirm(stop.Token);
        Assert.Equal(WriteState.Failed, result.State);
        Assert.Equal(409, result.HttpStatus);
    }

    [Fact]
    public async Task CancellationBeforeConfirmationNeverPosts()
    {
        WebApi.Handler = (_, _, _, _) => throw new InvalidOperationException();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Confirm(new(true)));
        Assert.Equal(Outcome.Canceled, Assert.Single(tasks.Snapshot()).State);
    }

    [Fact]
    public async Task CancellationAfterSubmissionRemainsUncertain()
    {
        using var stop = new CancellationTokenSource();
        WebApi.Handler = (_, _, _, ct) =>
        {
            stop.Cancel();
            return Task.FromCanceled<JsonObject>(ct);
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Confirm(stop.Token));
        Assert.Equal(Outcome.Unknown, Assert.Single(tasks.Snapshot()).State);
    }

    [Theory]
    [InlineData(408, typeof(TimeoutException), Outcome.Canceled)]
    [InlineData(501, typeof(NotSupportedException), Outcome.Rejected)]
    public async Task ReadErrorsMatchDesktop(int status, Type error, Outcome outcome)
    {
        var calls = new List<string>();
        WebApi.Handler = (_, route, _, _) =>
        {
            calls.Add(route);
            throw new HttpRequestException(null, null, (HttpStatusCode)status);
        };
        await using var slot = new DesktopSlot(tasks);
        await Assert.ThrowsAsync(error, () => slot.SocketAsync(profile, EngineKind.Docker, default, null));
        Assert.Equal(["engine/open"], calls);
        Assert.Equal(outcome, Assert.Single(tasks.Snapshot()).State);
        Assert.Null(slot.Current);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CanceledOpenClosesReturnedSessionAndPreservesCancellation(bool closeFails)
    {
        await using var slot = new DesktopSlot(tasks);
        using var stop = new CancellationTokenSource();
        var calls = new List<string>();
        string? closed = null;
        WebApi.Handler = (_, route, request, ct) =>
        {
            calls.Add(route);
            if (route == "engine/open")
            {
                stop.Cancel();
                return Task.FromResult<JsonObject>(new() { ["session"] = "reader", ["api"] = "1.47", ["actions"] = new JsonArray() });
            }
            ct.ThrowIfCancellationRequested();
            closed = request["session"]!.GetValue<string>();
            if (closeFails) throw new HttpRequestException();
            return Task.FromResult(new JsonObject());
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => slot.SocketAsync(profile, EngineKind.Docker, stop.Token, null));
        Assert.Null(slot.Current);
        Assert.Equal(["engine/open", "engine/close"], calls);
        Assert.Equal("reader", closed);
        Assert.Equal(Outcome.Canceled, Assert.Single(tasks.Snapshot()).State);
    }
}
