using System.Text.Json;
using System.Text.Json.Nodes;
using Forehold.Application;
using Forehold.Nodes;
using Xunit;

namespace Forehold.Service.Tests;

public sealed partial class WebAuthTests
{
    readonly Dictionary<string, Guid> ids = [];

    ServiceConfig NodeConfig(params (string Key, string Path, string? Scope)[] profiles) =>
        new(profiles.Select(p => new Profile(ids[p.Key] = Guid.NewGuid(), p.Path, null,
            new SocketTarget(p.Key == "cri" ? SocketKind.Node : SocketKind.Containerd), preferredNamespace: p.Scope)).ToArray(),
            TrustLoopback: true, IdleSeconds: 30);

    JsonObject Approval(string path, string kind = "node", string ns = "", string key = "cri") =>
        new() { ["key"] = ids[key].ToString(), ["kind"] = kind, ["namespace"] = ns, ["path"] = path, ["approved"] = true };

    async Task<JsonObject> NodeCall(string action, string? cookie, JsonObject body, int expected = 200, Guid? page = null)
    {
        using var response = await Post("/workspace/node/" + action, expected, cookie, body.ToJsonString(), page);
        var text = await response.Content.ReadAsStringAsync();
        return expected == 200 ? JsonNode.Parse(text)!.AsObject() : new();
    }

    async Task<JsonObject> NodeOpen(string cookie, JsonObject approval)
    {
        var result = await NodeCall("open", cookie, approval);
        Assert.Single(result);
        Assert.True(Guid.TryParse(result["session"]!.GetValue<string>(), out _));
        return result;
    }

    async Task<NodeSnapshot> Snapshot(string cookie, JsonObject session) =>
        (await NodeCall("snapshot", cookie, session))["data"].Deserialize(NodeJson.Default.NodeSnapshot)!;

    [Fact]
    public async Task NodeCriSnapshotAndDetailAreExplicitAndGenerationBound()
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var f = new WebNodeFixture();
        await f.Start();
        await Start(config: NodeConfig(("cri", f.Socket, null)));
        var cookie = await SignIn();
        await Post("/workspace/engine/open", 409, cookie,
            new JsonObject { ["kind"] = "docker", ["path"] = f.Socket }.ToJsonString());
        var session = await NodeOpen(cookie, Approval(f.Socket));
        JsonObject Detail(string id) => new() { ["session"] = session["session"]!.ToString(), ["id"] = id };
        await NodeCall("status", cookie, Detail("cid-full"), 403);
        await NodeCall("snapshot", cookie, session, 409, Guid.NewGuid());
        Assert.Empty(f.Calls);
        var snapshot = await Snapshot(cookie, session);
        Assert.Null(snapshot.Inventory);
        Assert.Null(snapshot.Namespaces);
        var cri = snapshot.Cri!;
        Assert.Equal(new Nodes.Engine("cri-o", "1.2", "v1"), cri.Version.Value);
        Assert.Equal(new Condition("RuntimeReady", true, "Running", "token hidden-marker"), Assert.Single(cri.Conditions.Value!));
        Assert.Equal("uid", Assert.Single(cri.Sandboxes.Value!).PodUid);
        Assert.Equal(new Instance("cid-full", "sandbox", "worker", "repo@sha256:abcd", "ContainerExited"),
            Assert.Single(cri.Containers.Value!));
        var image = Assert.Single(cri.Images.Value!);
        Assert.Equal(999UL, image.Bytes);
        Assert.Equal<string>(["repo:v1", "repo:v2"], image.Tags);
        Assert.Equal("repo@sha256:abcd", Assert.Single(image.Digests));
        Assert.Equal(new Usage("cid-full", 1700000000000000001L, ulong.MaxValue, null, null),
            Assert.Single(cri.Stats.Value!));
        await NodeCall("status", cookie, Detail("cid"), 403);
        await NodeCall("status", cookie, Detail("sandbox"), 403);
        Assert.Equal(6, f.Calls.Count);
        Assert.All(f.Calls, c => Assert.Empty(c.Scope));
        async Task<Read<Nodes.Detail>> Status() =>
            (await NodeCall("status", cookie, Detail("cid-full")))["data"].Deserialize(NodeJson.Default.ReadDetail)!;
        Assert.Equal(new Nodes.Detail("cid-full", "ContainerExited", "OOMKilled", "password=hidden-marker", 42), (await Status()).Value);
        f.WrongStatus = true;
        Assert.Equal(ReadState.InvalidResponse, (await Status()).State);

        f.Duplicate = true;
        await Snapshot(cookie, session);
        await NodeCall("status", cookie, Detail("cid-full"), 403);
        f.DenyContainers = true;
        var partial = (await Snapshot(cookie, session)).Cri!;
        Assert.Equal(ReadState.Denied, partial.Containers.State);
        Assert.Null(partial.Containers.Value);
        Assert.Equal(ReadState.Available, partial.Stats.State);
        await NodeCall("status", cookie, Detail("cid-full"), 403);
        var old = session;
        session = await NodeOpen(cookie, Approval(f.Socket));
        await NodeCall("snapshot", cookie, old, 409);
        await NodeCall("close", cookie, old, 409);
        await NodeCall("status", cookie, Detail("cid-full"), 403);
        await NodeCall("close", cookie, session);
        await NodeCall("snapshot", cookie, session, 409);
        session = await NodeOpen(cookie, Approval(f.Socket));
        clock.Advance(TimeSpan.FromSeconds(31));
        await Host.Sweep();
        await NodeCall("snapshot", cookie, session, 409);
        Assert.Equal(20, f.Calls.Count);
    }

    [Fact]
    public async Task NodeProjectionRejectsRegistryUserInfoWithNumericPort()
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var f = new WebNodeFixture { ImageRef = "user:hidden-marker@10.0.0.1:5000" };
        await f.Start();
        await Start(config: NodeConfig(("cri", f.Socket, null)));
        var cookie = await SignIn();
        var session = await NodeOpen(cookie, Approval(f.Socket));
        var cri = (await Snapshot(cookie, session)).Cri!;
        Assert.Equal(ReadState.InvalidResponse, cri.Containers.State);
        Assert.Null(cri.Containers.Value);
        Assert.Equal("repo@sha256:abcd", Assert.Single(Assert.Single(cri.Images.Value!).Digests));
        Assert.Equal(6, f.Calls.Count);
    }

    [Fact]
    public async Task NodeContainerdRequiresPinnedScopeOrNamesOnly()
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var names = new WebNodeFixture();
        await using var pinned = new WebNodeFixture();
        await names.Start();
        await pinned.Start();
        await Start(config: NodeConfig(("list", names.Socket, null), ("native", pinned.Socket, "k8s.io")));
        var cookie = await SignIn();
        await NodeCall("open", cookie, Approval(names.Socket, "containerd", "k8s.io", "list"), 409);
        var session = await NodeOpen(cookie, Approval(names.Socket, "containerd", "", "list"));
        Assert.Empty(names.Calls);
        var list = await Snapshot(cookie, session);
        Assert.Null(list.Inventory);
        Assert.Equal("k8s.io", Assert.Single(list.Namespaces!.Value!));
        Assert.Single(names.Calls);
        session["namespace"] = "k8s.io";
        await NodeCall("snapshot", cookie, session, 400);
        await NodeCall("open", cookie, Approval(pinned.Socket, "containerd", "", "native"), 409);
        await NodeCall("open", cookie, Approval(pinned.Socket, "containerd", "other", "native"), 409);
        session = await NodeOpen(cookie, Approval(pinned.Socket, "containerd", "k8s.io", "native"));
        Assert.Empty(pinned.Calls);
        var snapshot = await Snapshot(cookie, session);
        Assert.Null(snapshot.Namespaces);
        Assert.Null(snapshot.Cri);
        var inventory = snapshot.Inventory!;
        Assert.Equal("k8s.io", inventory.Namespace);
        Assert.Equal(new StoredContainer("stored", "repo", "runc"), Assert.Single(inventory.Containers.Value!));
        Assert.Equal(new TaskInfo("stored", "exec", 123, "Running"), Assert.Single(inventory.Tasks.Value!));
        Assert.Equal(ReadState.Unsupported, inventory.Images.State);
        session["id"] = "stored";
        await NodeCall("status", cookie, session, 403);
        Assert.Equal(3, pinned.Calls.Count);
        Assert.All(pinned.Calls, c => Assert.Equal("k8s.io", c.Scope));
    }

    [Fact]
    public async Task NodeRejectsSocketReplacement()
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var f = new WebNodeFixture();
        await using var replacement = new WebNodeFixture();
        await f.Start();
        await replacement.Start();
        await using var gateway = new NodeGateway(new(NodeConfig(("cri", f.Socket, null))));
        Task<JsonObject> Call(string action, JsonObject body) => gateway.Handle(action, body, default);
        var approval = Approval(f.Socket);
        var session = await Call("open", approval);
        f.OnVersion = () => File.Move(replacement.Socket, f.Socket, overwrite: true);
        Assert.Equal(403, (await Assert.ThrowsAsync<Failure>(() => Call("snapshot", session))).Status);
        Assert.Equal(409, (await Assert.ThrowsAsync<Failure>(() => Call("snapshot", session))).Status);
        Assert.Empty(replacement.Calls);
    }
}
