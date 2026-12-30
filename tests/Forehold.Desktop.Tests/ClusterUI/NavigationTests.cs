using Forehold.Clusters;
using Forehold.Connections;
using Forehold.Desktop.Cluster;
using Fuju;
using Fuju.Fluent;
using Fuju.Testing;
using Xunit;

namespace Forehold.Desktop.Tests.ClusterUI;

public sealed partial class Interactions
{
    static void ChooseKind(UITest ui, string kind, Shell? workspace = null)
    {
        var tree = workspace == null ? ui.FindByTestId<NavigationViewNode>("k-nav")
            : Assert.IsType<NavigationViewNode>(ui.Within(workspace).FindByTestId("k-nav"));
        var key = $"nav-{kind}";
        if (!tree.IsPaneOpen)
        {
            tree.IsPaneOpen = true;
            ui.RunAnimations();
        }
        tree.BringItemIntoView(key);
        ui.RunUntilIdle();
        ui.Click(ui.Within(tree).FindByTestId(key));
    }

    [Fact]
    public void ResourcePaneResizesAndOverlaysWithoutReloading()
    {
        using var session = new Session();
        var io = Transport(session);
        io.Respond = _ => Task.FromResult(Rows(Item("web")));
        using var ui = Mount(out var shell);
        shell.ActivateBrowser(ClusterBrowser.CreateDirect(io), "demo");
        ui.RunAnimations();
        var tree = ui.FindByTestId<NavigationViewNode>("k-nav");
        Assert.Equal(NavigationViewDisplayMode.Expanded, tree.DisplayMode);
        Assert.NotNull(tree.PaneResizeGrip);
        tree.OpenPaneLength = 304;
        ui.RunUntilIdle();
        ui.Click("nav-Deployment");
        Idle(ui, shell);
        ui.Click(ui.FindByText("web"));
        var selected = shell.CurrentItem;
        Assert.NotNull(selected);
        ui.Window.Resize(new Size(800, 560), 1);
        ui.RunAnimations();
        Assert.Equal(NavigationViewDisplayMode.Compact, tree.DisplayMode);
        Assert.False(tree.IsPaneOpen);
        ChooseKind(ui, "Deployment");
        ui.RunAnimations();
        Assert.False(tree.IsPaneOpen);
        Assert.Same(selected, shell.CurrentItem);
        tree.IsPaneOpen = true;
        ui.RunAnimations();
        ui.Type("find-kind", "deploy");
        ui.Press(Key.Enter);
        ui.RunAnimations();
        Assert.False(tree.IsPaneOpen);
        Assert.Same(selected, shell.CurrentItem);
        ui.Window.Resize(new Size(1320, 820), 1);
        ui.RunAnimations();
        Assert.Same(tree, ui.FindByTestId<NavigationViewNode>("k-nav"));
        Assert.Equal(304, tree.OpenPaneLength);
        Assert.True(tree.IsPaneOpen);
        Assert.Equal(1, io.Reads);
    }

    [Fact]
    public void ResourceTreeArrowsMoveFocusAndExpandWithoutSelecting()
    {
        using var session = new Session();
        var io = Transport(session);
        io.Respond = _ => Task.FromResult(Rows(Item("web")));
        using var ui = Mount(out var shell);
        shell.ActivateBrowser(ClusterBrowser.CreateDirect(io), "demo");
        ui.RunAnimations();
        ui.Focus("nav-Deployment");
        ui.Press(Key.ArrowLeft);
        ui.Expect("section-Workloads").IsFocused();
        ui.Press(Key.ArrowLeft);
        ui.RunAnimations();
        ui.Expect("nav-Deployment").IsAbsent();
        ui.Press(Key.ArrowRight);
        ui.RunAnimations();
        ui.Press(Key.ArrowRight);
        ui.Expect("nav-Pod").IsFocused();
        ui.Press(Key.ArrowDown);
        ui.Expect("nav-Deployment").IsFocused();
        ui.Press(Key.Home);
        ui.Expect("section-Cluster").IsFocused();
        ui.Type("find-kind", "deploy");
        ui.Press(Key.ArrowDown);
        ui.Expect("nav-Deployment").IsFocused();
        Assert.Equal(0, io.Reads);
        ui.Press(Key.Enter);
        Idle(ui, shell);
        Assert.Equal(ResourceType.Deployments, shell.View!.Type);
        Assert.Equal(1, io.Reads);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void KindSearchFindsCollapsedResourcesWithoutDiscovery(bool keyboard)
    {
        using var session = new Session();
        var io = Transport(session);
        io.Respond = _ => Task.FromResult(Rows(Item("web")));
        using var ui = Mount(out var shell);
        shell.ActivateBrowser(ClusterBrowser.CreateDirect(io), "demo");
        ui.RunUntilIdle();
        ui.Click("section-Workloads");
        ui.RunAnimations();
        ui.Expect("nav-Deployment").IsAbsent();
        ui.Type("find-kind", "nomatch");
        Assert.Empty(shell.SidebarRows);
        ui.Press(Key.Escape);
        ui.Expect("section-Workloads").IsVisible();
        ui.Type("find-kind", "deploy");
        Assert.Equal("Deployment", Assert.Single(shell.SidebarRows).Label);
        Assert.Equal(0, io.Reads);
        if (keyboard) ui.Press(Key.Enter);
        else
        {
            ui.RunAnimations();
            ui.Click("nav-Deployment");
        }
        Idle(ui, shell);
        ui.RunAnimations();
        Assert.Equal(ResourceType.Deployments, shell.View!.Type);
        Assert.Single(shell.KPage);
        Assert.Equal(1, io.Reads);
        ui.Expect("nav-Pod").IsVisible();
        ui.Type("find-kind", "deploy");
        ui.RunAnimations();
        ui.Click("nav-Deployment");
        ui.RunAnimations();
        ui.Expect("nav-Pod").IsVisible();
        Assert.Equal(1, io.Reads);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ApiTreeRediscoversOnReconnectOrReturnToEvictedVersion(bool reconnect)
    {
        using var session = new Session();
        var io = Transport(session);
        var versions = Enumerable.Range(1, 64).Select(i => $"v{i}").ToArray();
        io.Respond = request =>
        {
            var reply = Rows();
            if (request.Operation != Operation.Discover) return Task.FromResult(reply);
            if (request.Version == "")
            {
                reply.GroupVersions.AddRange(["demo.test/v1", "demo.test/v2"]);
                reply.GroupVersions.AddRange(versions.Select(v => $"other.test/{v}"));
            }
            else if (request.Group == "demo.test")
                reply.Resources.Add(new Clusters.Resource { Name = "widgets", Kind = "Widget", Namespaced = true });
            return Task.FromResult(reply);
        };
        using var ui = Mount(out var shell);
        ui.Window.Resize(new Size(1350, 1600), 1);
        var browser = ClusterBrowser.CreateDirect(io);
        shell.ActivateBrowser(browser, "demo");
        ui.RunAnimations();
        var tree = ui.FindByTestId<NavigationViewNode>("k-nav");
        const string section = "section-ApiGroups", group = "group-demo.test", version = "version-demo.test/v2";
        const string widget = "nav-api-demo.test/v2/widgets";
        void Expand()
        {
            ui.Click(section);
            Wait(ui, () => Shell.FindEntry(shell.SidebarRows, group) != null);
            ui.RunAnimations();
            ui.Click(group);
            ui.RunAnimations();
            ui.Click(version);
            Wait(ui, () => Shell.FindEntry(shell.SidebarRows, widget) != null);
            ui.RunAnimations();
        }
        Expand();
        if (reconnect)
        {
            var next = new Fixture(session.Reconnect(io.Lease, "fixture", "lab", "pin")) { Respond = io.Respond };
            Wait(ui, () => shell.Browser == null);
            shell.ActivateBrowser(ClusterBrowser.CreateDirect(next), "demo");
            ui.RunAnimations();
            Assert.Same(tree, ui.FindByTestId<NavigationViewNode>("k-nav"));
            Assert.False(tree.IsItemExpanded(section));
            Assert.False(tree.IsItemExpanded(group));
            Assert.False(tree.IsItemExpanded(version));
            Expand();
            Assert.Equal(2, next.Reads);
        }
        else
        {
            ui.Click(widget);
            Idle(ui, shell);
            ui.Click("nav-overview");
            ui.Click(section);
            ui.RunAnimations();
            async Task Evict()
            {
                foreach (var v in versions) await browser.DiscoverAsync("other.test", v).ConfigureAwait(false);
            }
            var evict = Evict();
            Wait(ui, () => evict.IsCompleted);
            Assert.True(evict.IsCompletedSuccessfully);
            var original = Shell.FindEntry(shell.SidebarRows, widget)!.Type;
            ui.Window.Resize(new Size(1350, 560), 1);
            ui.RunAnimations();
            Assert.False(tree.IsItemExpanded(section));
            ui.Click("back");
            Idle(ui, shell);
            Wait(ui, () => Shell.FindEntry(shell.SidebarRows, widget)?.Type is { } loaded &&
                !ReferenceEquals(original, loaded));
            ui.RunAnimations();
            Assert.Equal("v2", shell.View!.Type.Version);
            Assert.True(tree.IsItemExpanded(section));
            Assert.True(tree.IsItemExpanded(group));
            Assert.True(tree.IsItemExpanded(version));
        }
        ui.Expect(widget).IsVisible();
    }

    [Fact]
    public void ResourceIndicatorTravelsBetweenOverviewAndWorkloads()
    {
        using var session = new Session();
        var io = Transport(session);
        io.Respond = _ => Task.FromResult(Rows(Item("web")));
        using var ui = Mount(out var shell);
        shell.ActivateBrowser(ClusterBrowser.CreateDirect(io), "demo");
        ui.RunAnimations();
        var start = ui.FindByTestId("nav-overview");
        var end = ui.FindByTestId("nav-Deployment");
        int Center() => WorkspaceTests.IndicatorCenter(ui, start, end);
        var before = Center();
        ui.Click(end);
        ui.AdvanceTime(TimeSpan.FromMilliseconds(80));
        var during = Center();
        Idle(ui, shell);
        ui.RunAnimations();
        Assert.InRange(during, before + 1, Center() - 1);
        Assert.Equal(ResourceType.Deployments, shell.View!.Type);
    }
}
