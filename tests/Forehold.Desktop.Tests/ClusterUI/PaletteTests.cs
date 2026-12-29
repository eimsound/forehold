using Forehold.Clusters;
using Forehold.Connections;
using Forehold.Desktop.Cluster;
using Fuju;
using Fuju.Testing;
using Xunit;

namespace Forehold.Desktop.Tests.ClusterUI;

public sealed partial class Interactions
{
    static void Search(UITest ui, string text)
    {
        ui.PressShortcut('k');
        ui.Type("command-query", text);
        Wait(ui, () => ui.FindAll(n => n.TestIdentifier == "cached-0").Count > 0);
    }

    [Fact]
    public void PaletteAliasesSurviveClusterMetadataEdits()
    {
        using var session = new Session();
        var io = Transport(session);
        using var ui = Mount(out var shell);
        shell.ActivateBrowser(new ClusterBrowser(io, default, null, TimeProvider.System), "demo");
        ui.RunUntilIdle();
        ui.Click("manage");
        ui.Fill("cluster-name", "renamed");
        ui.Click("cluster-production");
        ui.Fill("cluster-namespace", "blue");
        ui.Click("save");
        Wait(ui, () => !shell.Saving);
        Assert.Equal("renamed", shell.Target!.Label);
        Assert.True(shell.Target.Production);
        Assert.Same(io.Lease, shell.Browser!.Lease);
        ui.PressShortcut('k');
        ui.Type("command-query", ":deploy");
        ui.Press(Key.Enter);
        Assert.Same(ResourceType.Deployments, shell.PendingType);
        ui.Press(Key.Escape);
        ui.PressShortcut('k');
        ui.Type("command-query", ":pods");
        var p = shell.Target;
        shell.Target = new(p.Id, p.LocalPath, p.Context, p.Target, "updated", true, "blue");
        ui.Press(Key.Enter);
        Assert.Same(ResourceType.Pods, shell.PendingType);
        Assert.Equal(0, io.Reads);
    }

    [Fact]
    public void PaletteSelectsOnlyCurrentUidAndNeverReplaysAnAction()
    {
        using var session = new Session();
        var io = Transport(session);
        var time = new TestTime();
        using var ui = Mount(out var s);
        s.ActivateBrowser(new ClusterBrowser(io, default, null, time), "demo");
        ui.RunUntilIdle();
        ui.PressShortcut('k');
        ui.Type("command-query", ":deploy");
        ui.Press(Key.Enter);
        Assert.Same(ResourceType.Deployments, s.PendingType);
        ui.Press(Key.Escape);
        ui.PressShortcut('k');
        ui.Type("command-query", ":pods");
        ui.Press(Key.Enter);
        Assert.Same(ResourceType.Pods, s.PendingType);
        Assert.Equal(0, io.Reads);
        ui.Click("use-ns");
        Idle(ui, s);
        ui.Type("k-filter", "test-00001");
        Idle(ui, s);
        ui.Click(ui.FindByText("test-00001"));
        Search(ui, "uid-29000");
        ui.Press(Key.Enter);
        Assert.Equal("uid-29000", s.CurrentItem?.Uid);
        Assert.Same(s.CurrentItem, Assert.Single(s.KSelection));
        Assert.Contains(s.CurrentItem, s.KPage);
        Assert.Equal("demo", s.ScopeName);
        Assert.Null(s.DetailResult);
        ui.Press(Key.ArrowLeft, KeyModifiers.Alt);
        Idle(ui, s);
        Assert.Equal("test-00001", s.Query);
        Assert.Equal("uid-1", s.CurrentItem?.Uid);
        ui.Press(Key.ArrowRight, KeyModifiers.Alt);
        Idle(ui, s);
        Assert.Equal("uid-29000", s.CurrentItem?.Uid);
        Search(ui, "test-00002");
        time.Ticks = 31;
        ui.Click("cached-0");
        ui.Expect("cached-0").IsAbsent();
        Assert.NotEmpty(ui.FindAllContainingText(Expected("expired or unavailable", "已过期或不可用")));
        Assert.Equal("uid-29000", s.CurrentItem?.Uid);
        Assert.Equal(1, io.Reads);
        Assert.Equal(0, io.Tails + io.Confirms + io.Stops);
    }

    [Fact]
    public void PaletteSeparatesPodDeclarationsFromLoopbackAndPublishedPorts()
    {
        using var session = new Session();
        var io = Transport(session);
        var pod = Item("worker");
        pod.Node = "test-node";
        pod.Containers.Add(new Container { Name = "main", PortsKnown = true, HostPorts =
            { new HostPort { Address = "::1", Published = 8080, Target = 80, Protocol = "tcp" } } });
        io.Respond = _ => Task.FromResult(Rows(pod));
        using var ui = Mount(out var s);
        s.ActivateBrowser(new ClusterBrowser(io, default, null, TimeProvider.System), "demo");
        ui.RunUntilIdle();
        ui.Click("nav-Pod");
        ui.Click("use-ns");
        Idle(ui, s);
        var id = new ObjectIdentity("Pod", "demo", "worker", "worker");
        s.Forwards = [new(new(id, 80, id, 80, null),
            new Reply { Address = "127.0.0.1", LocalPort = 18080, Token = "private" }, io.Lease.Generation)];
        Search(ui, "8080");
        Assert.NotEmpty(ui.FindAllContainingText("[::1]:8080"));
        Assert.NotEmpty(ui.FindAllContainingText("test-node"));
        ui.Fill("command-query", "host:8080");
        Wait(ui, () => ui.FindAllContainingText(Expected("No cached matches", "缓存中无匹配项")).Count > 0);
        ui.Expect("cached-0").IsAbsent();
        ui.Fill("command-query", "18080");
        Wait(ui, () => ui.FindAllContainingText("127.0.0.1:18080").Count > 0);
        Assert.NotEmpty(ui.FindAllContainingText(Expected("Local loopback", "本机回环")));
        Assert.Empty(ui.FindAllContainingText("private"));
        ui.Press(Key.Enter);
        Assert.Equal("worker", s.CurrentItem?.Uid);
        Assert.Equal(1, io.Reads);
        Search(ui, "18080");
        s.Forwards = [];
        ui.Press(Key.Enter);
        Assert.Equal(Surface.Commands, s.Screen);
        Assert.Equal(1, io.Reads);
        Assert.Equal(0, io.Stops);
    }

    [Fact]
    public void PaletteUsesGetOnlyPodDetailWithoutASecondLookup()
    {
        using var session = new Session();
        var io = Transport(session);
        var pod = Item("by-name");
        pod.Containers.Add(new Container { Name = "http", PortsKnown = true, HostPorts =
            { new HostPort { Published = 8722, Target = 80, Protocol = "tcp" } } });
        io.Respond = r => Task.FromResult(r.Operation == Operation.Lookup ? Rows(pod) : Rows());
        using var ui = Mount(out var s);
        s.ActivateBrowser(new ClusterBrowser(io, default, null, TimeProvider.System), "demo");
        ui.RunUntilIdle();
        ui.Click("nav-Pod");
        ui.Click("use-ns");
        Idle(ui, s);
        ui.Type("k-filter", "by-name");
        Idle(ui, s);
        ui.Click("lookup");
        Wait(ui, () => !s.Inspecting);
        var detail = s.DetailResult;
        Assert.NotNull(detail);
        Search(ui, "8722");
        ui.Press(Key.Enter);
        Assert.Same(detail, s.DetailResult);
        Assert.Same(detail.Value, s.CurrentItem);
        Assert.Equal(2, io.Reads);
    }

    [Fact]
    public void PaletteHonorsFamilyMembershipHostVetoAndSnapshotReplacement()
    {
        using var session = new Session();
        var io = Transport(session);
        io.Respond = _ => Task.FromResult(Rows(Item("same")));
        Shell? a = null, b = null;
        using var ui = UITest.Mount(new Window("Fixture", new Size(1600, 800), () =>
            UI.Row((a = new Shell(Files, null, new(), Language)).Grow(),
                (b = new Shell(Files, null, new(), Language)).Grow())));
        Wait(ui, () => a!.Ready && b!.Ready);
        var browser = new ClusterBrowser(io, default, null, TimeProvider.System);
        b!.ActivateBrowser(browser, "demo");
        ui.RunUntilIdle();
        ui.Click("nav-Pod");
        ui.Click("use-ns");
        Idle(ui, b);
        using var other = new Session();
        var otherIo = new Fixture(other.Activate(io.Lease.Profile, "fixture", "lab", "pin"));
        otherIo.Respond = _ => Task.FromResult(Rows(Item("same")));
        var sibling = new ClusterBrowser(otherIo, default, null, TimeProvider.System);
        a!.ActivateBrowser(sibling, "demo");
        a.ScopeName = "demo";
        a.View = sibling.Select(ResourceType.Pods, "demo");
        a.Snapshot = ui.Await(a.View.RowsAsync());
        Shell[] both = [a, b];
        var sources = both.SelectMany((s, i) => s.Sources($"workspace {i}")).ToArray();
        var index = ui.Await(Task.Run(() => PaletteIndex.Build(Shell.PaletteEntries(sources, default), default)));
        var results = ui.Await(index.Find("same", default)).Matches;
        Assert.Equal(2, results.Length);
        var hit = results[1];
        Assert.Contains("workspace 1", hit.Hint);
        Shell? switched = null;
        bool Activate(Shell owner) { switched = owner; return true; }
        Assert.False(a!.OpenResult(hit, [a], Activate));
        Assert.Null(switched);
        Assert.False(a.OpenResult(hit, both, _ => false));
        Assert.Null(b.CurrentItem);
        Assert.True(a.OpenResult(hit, both, Activate));
        Assert.Same(b, switched);
        Assert.Null(a.CurrentItem);
        Assert.Same(hit.Item, b.CurrentItem);
        var replaced = Item("same");
        replaced.Uid = "different";
        io.Respond = _ => Task.FromResult(Rows(replaced));
        b.Snapshot = ui.Await(b.View!.RowsAsync(true));
        Assert.Equal(1, otherIo.Reads);
        switched = null;
        Assert.False(a.OpenResult(hit, both, Activate));
        Assert.Null(switched);
        Assert.Equal(2, io.Reads);
    }
}
