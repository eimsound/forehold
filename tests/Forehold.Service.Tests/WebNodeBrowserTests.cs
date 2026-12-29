using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Forehold.Application;
using Forehold.Connections;
using Forehold.Hosting;
using Forehold.Nodes;
using Xunit;
using static Forehold.Nodes.ReadState;

namespace Forehold.Desktop;

// WebApi is also used by the engine browser fixture.
[CollectionDefinition(nameof(WebNodeBrowserTests), DisableParallelization = true)]
public class NodeBrowserCollection;

[Collection(nameof(WebNodeBrowserTests))]
public class WebNodeBrowserTests : IDisposable
{
    readonly TaskRegistry tasks = new();
    readonly List<string> calls = [];
    readonly string generation = Guid.NewGuid().ToString("D");

    public void Dispose()
    {
        WebApi.Handler = null!;
        WebApi.Registered.Clear();
    }

    static JsonObject Entry(string key, string kind, string scope = "")
    {
        var profile = Profile.ForTarget(new SocketTarget(Enum.Parse<SocketKind>(kind, true)), "/fixture/" + key,
            label: key, preferredNamespace: scope == "" ? null : scope);
        return new() { ["key"] = profile.Id.ToString(), ["profile"] = JsonSerializer.SerializeToNode(profile, WorkspaceJson.Default.Profile) };
    }

    static DesktopFiles Catalog(params JsonObject[] entries) => new(new() { ["profiles"] = new JsonArray(entries) });

    static Profile Alias(Profile p, string name) =>
        new(p.Id, p.LocalPath, p.Context, p.Target, name, true, p.PreferredNamespace);

    [Fact]
    public async Task ProfileEditsKeepTheServerIdAndRefreshNodeBindings()
    {
        var files = Catalog(Entry("cri", "node"), Entry("native", "containerd", "k8s.io"), Entry("engine", "podman"));
        var initial = files.Load();
        Assert.Equal(3, initial.Length);
        Assert.Equal(Access.Cri, files.ReviewNode(initial[0]).Mode);
        Assert.Throws<UnauthorizedAccessException>(() => files.ReviewNode(initial[2]));
        WebApi.Handler = async (_, route, body, token) =>
        {
            await Task.Yield();
            calls.Add(route);
            Assert.Equal(initial[1].Id.ToString(), (string?)(body["key"] ?? body["profile"]?["id"] ?? body["profile"]?["Id"]));
            return new JsonObject();
        };
        var target = initial[1];
        var alias = Alias(target, "cri");
        await files.ChangeAsync(target, alias);
        var binding = files.ReviewNode(alias);
        Assert.Equal(target.Id.ToString(), binding.Key);
        Assert.Equal(Access.Containerd, binding.Mode);
        Assert.Equal("k8s.io", binding.Scope);
        Assert.Equal("cri", files.Catalog[1].Label);
        var other = Catalog(Entry("native", "containerd", "k8s.io"));
        Assert.Equal("native", other.Load().Single().Label);
        Assert.Throws<UnauthorizedAccessException>(() => other.ReviewNode(alias));
        Assert.Throws<UnauthorizedAccessException>(() => files.ReviewNode(target));
        await Assert.ThrowsAsync<InvalidOperationException>(() => files.ChangeAsync(alias, other.Load().Single()));
        var changed = new Profile(alias.Id, "/other", null, alias.Target, preferredNamespace: binding.Scope);
        await files.ChangeAsync(alias, changed);
        Assert.Equal("/other", files.ReviewNode(changed).Profile.LocalPath);
        await files.ChangeAsync(changed, null);
        Assert.Throws<UnauthorizedAccessException>(() => files.ReviewNode(alias));
        await files.ChangeAsync(null, target);
        Assert.Equal(target.Id.ToString(), files.ReviewNode(target).Key);
        Assert.Equal(["profiles/save", "profiles/save", "profiles/remove", "profiles/save"], calls);
        Assert.Empty(WebApi.Registered);
    }

    [Fact]
    public async Task DiscoveryAndKubeImportAwaitServerResults()
    {
        var profile = Profile.ForTarget(new KubeconfigTarget(), "/server/config", "east");
        var files = Catalog();
        var posted = new TaskCompletionSource<JsonObject>();
        WebApi.Handler = (_, route, body, _) =>
        {
            calls.Add(route);
            if (route == "profiles/discover")
                return Task.FromResult(new JsonObject { ["profiles"] = new JsonArray(Entry("docker", "docker")) });
            Assert.Equal("/server/config", (string?)body["path"]);
            Assert.Equal("east", (string?)body["contexts"]![0]);
            Assert.Equal("pin", (string?)body["fingerprint"]);
            return posted.Task;
        };
        var result = await DesktopFiles.DiscoverAsync(new(), default);
        Assert.Single(result["profiles"]!.AsArray());
        var pending = files.ImportAsync(new Cluster.KubePreview("/server/config", "pin", [], (_, _, _) => [], true), ["east"]);
        Assert.False(pending.IsCompleted);
        Assert.Empty(files.Load());
        posted.SetResult(new JsonObject { ["profiles"] = new JsonArray(new JsonObject {
            ["key"] = profile.Id.ToString(), ["profile"] = JsonSerializer.SerializeToNode(profile, WorkspaceJson.Default.Profile)
        }) });
        Assert.Equal(profile, Assert.Single((await pending).Added));
        Assert.Equal(profile, Assert.Single(files.Load()));
        Assert.Equal(["profiles/discover", "kube/import"], calls);
    }

    void Route(Func<JsonObject> snapshot, string? statusId = null, string? scope = null)
    {
        WebApi.Handler = (tab, route, body, _) =>
        {
            Assert.Equal(WebChannel.For(tasks).Tab, tab);
            calls.Add(route);
            if (route == "node/open")
            {
                Assert.Equal(5, body.Count);
                Assert.True((bool)body["approved"]!);
                var key = scope == null ? "cri" : "native";
                Assert.True(Guid.TryParse((string?)body["key"], out var parsed));
                Assert.Equal("/fixture/" + key, (string?)body["path"]);
                Assert.Equal(scope == null ? "node" : "containerd", (string?)body["kind"]);
                Assert.Equal(scope ?? "", (string?)body["namespace"]);
                return Task.FromResult<JsonObject>(new() { ["session"] = generation });
            }
            Assert.Equal(generation, (string?)body["session"]);
            Assert.Equal(route == "node/status" ? 2 : 1, body.Count);
            if (route == "node/status") Assert.Equal("cid-full", (string?)body["id"]);
            return Task.FromResult<JsonObject>(route switch
            {
                "node/close" => new(),
                "node/snapshot" => snapshot(),
                "node/status" => new() { ["data"] = JsonSerializer.SerializeToNode(
                    new Read<Nodes.Detail>(Available, new(statusId!, "ContainerExited", "Done", "", 0)),
                    NodeJson.Default.ReadDetail) },
                _ => throw new InvalidOperationException()
            });
        };
    }

    static JsonObject Data(NodeSnapshot snapshot) =>
        new() { ["data"] = JsonSerializer.SerializeToNode(snapshot, NodeJson.Default.NodeSnapshot) };

    [Fact]
    public async Task OnlyUniqueCurrentRowsCanRequestStatusAndNoReadsOnOpen()
    {
        var files = Catalog(Entry("cri", "node"));
        var p = files.Load().Single();
        var alias = Alias(p, "different");
        WebApi.Handler = (_, _, _, _) => Task.FromResult(new JsonObject());
        await files.ChangeAsync(p, alias);
        var session = new NativeSession(files.ReviewNode(alias), tasks);
        var row = new Instance("cid-full", "pod", "test", "image", "ContainerExited");
        bool duplicate = false;
        JsonObject Snapshot() => Data(new(Cri: new(new(Denied), new(Unsupported), new(Available, []),
            new(Available, duplicate ? [row, row] : [row]), new(Available, []),
            new(Available, [new(row.Id, long.MaxValue, ulong.MaxValue, null, null)]))));
        Route(Snapshot, row.Id);
        Assert.Empty(WebApi.Registered);
        await session.OpenAsync(default);
        Assert.True(session.Lease.ReadOnly);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => session.DetailAsync(row, default));
        Assert.Equal(["node/open"], calls);
        var cri = (await session.SnapshotAsync(default)).Cri!;
        Assert.Equal(ulong.MaxValue, cri.Stats.Value![0].CpuCoreNs);
        Assert.Equal(Outcome.Partial, tasks.Snapshot().Last().State);
        var actual = Assert.Single(cri.Containers.Value!);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => session.DetailAsync(row, default));
        Assert.Equal(0, (await session.DetailAsync(actual, default)).Value!.ExitCode);
        Route(Snapshot, "other");
        await Assert.ThrowsAsync<InvalidDataException>(() => session.DetailAsync(actual, default));
        duplicate = true;
        var next = (await session.SnapshotAsync(default)).Cri!;
        Assert.False(session.CanInspect(actual));
        Assert.All(next.Containers.Value!, c => Assert.False(session.CanInspect(c)));
        await session.CloseAsync();
        await session.CloseAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.SnapshotAsync(default));
        Assert.Equal(["node/open", "node/snapshot", "node/status", "node/status", "node/snapshot", "node/close"], calls);
    }

    [Theory]
    [InlineData("")]
    [InlineData("k8s.io")]
    public async Task ContainerdRejectsOtherScopesMixedBranchesAndStatus(string scope)
    {
        var files = Catalog(Entry("native", "containerd", scope));
        var session = new NativeSession(files.ReviewNode(files.Load().Single()), tasks);
        var names = new Read<IReadOnlyList<string>>(Available, ["k8s.io"]);
        var inventory = new Nodes.Inventory("k8s.io", new(Available, []), new(Available, []), new(Denied));
        var response = scope == "" ? new NodeSnapshot(Namespaces: names) : new NodeSnapshot(Inventory: inventory);
        Route(() => Data(response), scope: scope);
        await session.OpenAsync(default);
        var result = await session.SnapshotAsync(default);
        Assert.Equal(scope, result.Inventory?.Namespace ?? "");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            session.DetailAsync(new("forged", "", null, "", ""), default));
        response = new(Inventory: inventory with { Namespace = "other" });
        await Assert.ThrowsAsync<InvalidDataException>(() => session.SnapshotAsync(default));
        response = new(Namespaces: names, Inventory: inventory);
        await Assert.ThrowsAsync<InvalidDataException>(() => session.SnapshotAsync(default));
        await session.CloseAsync();
        Assert.Equal(["node/open", "node/snapshot", "node/snapshot", "node/snapshot", "node/close"], calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.Conflict)]
    public async Task LostGrantOrExpiredSessionRequiresNewApproval(HttpStatusCode code)
    {
        var files = Catalog(Entry("cri", "node"));
        var session = new NativeSession(files.ReviewNode(files.Load().Single()), tasks);
        Route(() => throw new HttpRequestException(null, null, code));
        await session.OpenAsync(default);
        if (code == HttpStatusCode.Forbidden)
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => session.SnapshotAsync(default));
        else
            await Assert.ThrowsAsync<InvalidOperationException>(() => session.SnapshotAsync(default));
        Assert.True(session.Lease.Lifetime.IsCancellationRequested);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.SnapshotAsync(default));
        await session.CloseAsync();
        Assert.Equal(["node/open", "node/snapshot", "node/close"], calls);
    }

    [Fact]
    public async Task DelayedOpenClosesOnlyItsReturnedGeneration()
    {
        var files = Catalog(Entry("cri", "node"));
        var session = new NativeSession(files.ReviewNode(files.Load().Single()), tasks);
        var pending = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        WebApi.Handler = (_, route, body, _) =>
        {
            calls.Add(route);
            if (route == "node/open") return pending.Task;
            Assert.Equal(generation, (string?)body["session"]);
            return Task.FromResult(new JsonObject());
        };
        var opening = session.OpenAsync(default);
        await session.CloseAsync();
        pending.SetResult(new() { ["session"] = generation });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening);
        Assert.Equal(["node/open", "node/close"], calls);
    }
}
