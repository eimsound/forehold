using Forehold.Application;
using Forehold.Connections;
using Forehold.Nodes;
using Xunit;
using static Forehold.Desktop.Shell;
using static Forehold.Nodes.ReadState;

namespace Forehold.Desktop.Tests.NodeUI;

public sealed class Snapshots
{
    [Fact]
    public void NoImplicitLegacyOrCrossDriverGrant()
    {
        if (OperatingSystem.IsWindows()) return;
        const string path = "/fixture/container";
        Assert.False(IsNative(Profile.Create(path)));
        Assert.False(IsNative(Profile.Create(path, "apple")));
        Assert.False(IsNative(Profile.ForTarget(new KubeconfigTarget(), path, "apple")));
        Assert.False(IsNative(Profile.ForTarget(new SocketTarget(SocketKind.Docker), path)));
        var a = NativeProfile(null, Access.Apple, "dev", path, "", false);
        var n = NativeProfile(null, Access.Cri, "dev", "/fixture/node", "", false);
        var c = NativeProfile(null, Access.Containerd, "dev", "/fixture/node", "selected", true);
        Assert.True(IsNative(a) && IsNative(n) && IsNative(c));
        Assert.True(new NativeBinding(a, Access.Apple).Valid());
        Assert.False(new NativeBinding(a, Access.Cri).Valid());
        Assert.False(new NativeBinding(n, Access.Containerd).Valid());
        Assert.False(new NativeBinding(c, Access.Cri).Valid());
        Assert.False(new NativeBinding(c, Access.Nerdctl, "", "/fixture/nerdctl").Valid());
        Assert.False(new NativeBinding(c, Access.Nerdctl, "--flag", "/fixture/nerdctl").Valid());
        Assert.False(new NativeBinding(c, Access.Nerdctl, "selected", "/fixture/nerdctl.lima").Valid());
        Assert.False(new NativeBinding(c, Access.Nerdctl, "selected", "nerdctl").Valid());
        Assert.False(new NativeBinding(c, Access.Nerdctl, "selected", "/fixture/../nerdctl").Valid());
        Assert.True(new NativeBinding(c, Access.Nerdctl, "k8s.io", "/fixture/nerdctl").Valid());
        Assert.Throws<ArgumentException>(() => NativeProfile(a, Access.Cri, "oops", path, "", false));
        Assert.Throws<ArgumentException>(() => NativeProfile(null, Access.Apple, "bad", "/fixture/other", "", false));
        Assert.Throws<ArgumentException>(() => NativeProfile(null, Access.Cri, "bad", "/fixture/\u202ehost", "", false));
    }

    [Fact]
    public void PartialCriPreservesAbsenceExitAndExactIdentity()
    {
        var snapshot = NativeSnapshot.Cri(new(Available, new("cri-o", "test", "v1")), new(Denied),
            new(Available, [new("pod-full", "uid", "team", "web", "SandboxReady")]),
            new(Available, [new("id", "pod", "short", "image", "ContainerExited"),
                new("id-full", "pod-full", "long", "image", "ContainerRunning")]),
            new(Unsupported), new(Available, [new("id", null, null, null, null)]));
        NativeTable Table(Sheet kind) => snapshot.Tables.Single(t => t.Kind == kind);
        Assert.Equal(Denied, Table(Sheet.Conditions).State);
        Assert.Equal(Unsupported, Table(Sheet.Images).State);
        Assert.Equal("pod", Assert.Single(Table(Sheet.Exited).Rows).Subtitle);
        Assert.Equal("web", Table(Sheet.Containers).Rows[1].Subtitle);
        Assert.Single(Table(Sheet.Sandboxes).Filter("UID", default));
        Assert.Equal(Inventory.Unknown, Assert.Single(Table(Sheet.Metrics).Rows).Metric);
        Assert.Throws<OperationCanceledException>(() => Table(Sheet.Containers).Filter("web", new(true)));
    }

    [Fact]
    public void ContainerdCannotJoinAcrossScopesOrGuessMissingTask()
    {
        Nodes.Inventory inventory = new("blue", new(Available,
            [new("id", "image", null), new("id-full", "image", "runc")]),
            new(Available, [new("id-full", "task", 123, "Running")]), new(Denied));
        Assert.Throws<InvalidDataException>(() => NativeSnapshot.Containerd(inventory, "red"));
        var snapshot = NativeSnapshot.Containerd(inventory, "blue");
        Assert.Null(snapshot.Tables[0].Rows[0].State);
        Assert.Equal("Running", snapshot.Tables[0].Rows[1].State);
        Assert.Equal(Denied, snapshot.Tables[2].State);
        Assert.False(NativeSnapshot.Names(new(Denied)).Available);
        Assert.True(NativeSnapshot.Names(new(Available, [])).Available);
    }

    [Fact]
    public async Task AppleUsesSelectedExecutableAndRejectsStaleOrIncompatibleResults()
    {
        if (OperatingSystem.IsWindows()) return;
        var apple = NativeProfile(null, Access.Apple, "fixture", "/fixture/container", "", false);
        int calls = 0;
        await using var owner = new DesktopSlot(new());
        var cli = await owner.CliAsync(apple, (path, dir, args, _) =>
        {
            Assert.Equal(apple.LocalPath, path);
            Assert.Equal(["list", "--all", "--format", "json"], args);
            return Task.FromResult((0, ++calls == 1 ? """[{"configuration":{"id":"machine"},"state":"running"}]""" : "[{}]"));
        });
        Assert.Equal(0, calls);
        var result = await cli.AppleAsync();
        Assert.Throws<OperationCanceledException>(() => NativeSnapshot.Cli(result, Guid.NewGuid(), false));
        var snapshot = NativeSnapshot.Cli(result, cli.Lease.Generation, false);
        Assert.Equal("machine", Assert.Single(Assert.Single(snapshot.Tables).Rows).Id);
        Assert.Equal(Unsupported, NativeSnapshot.Cli(await cli.AppleAsync(), cli.Lease.Generation, false).Tables[0].State);
        await owner.DisconnectAsync(cli.Lease);
        Assert.True(cli.Lease.Lifetime.IsCancellationRequested);
    }
}
