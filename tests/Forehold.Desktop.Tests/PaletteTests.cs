using Forehold.Connections;
using Forehold.Runtime;
using Fuju;
using Fuju.Theming;
using Xunit;

namespace Forehold.Desktop.Tests;

public sealed partial class WorkspaceTests
{
    [Fact]
    public void PaletteExpandsCollapsedComposeProjectAndSelectsGroupedPage()
    {
        Seed();
        using var ui = Mount(Inventory.PageSize);
        var shell = Ready(ui);
        ViewContainers(ui, shell);
        var last = shell.Data!.Rows.Single(r => r.Cells[0] == "api-04095");
        ui.Click("toggle-project");
        Loaded(ui, shell);
        Assert.Contains("store", shell.Data.Collapsed!);
        Assert.Single(shell.Page);
        int reads = calls.Count;

        ui.PressShortcut('k');
        ui.Fill("command-query", last.Cells[0]);
        ui.RunUntil(() => ui.FindAll(n => n.TestIdentifier == "cached-0").Count > 0);
        ui.Press(Key.Enter);
        Loaded(ui, shell);
        Assert.Empty(shell.Data.Collapsed!);
        Assert.Same(last, shell.Selected);
        Assert.Same(last, Assert.Single(shell.Page));
        Assert.Equal(Inventory.PageSize, shell.Offset);
        Assert.Equal(Inventory.PageSize + 1, shell.Count);
        ChooseSection(ui, Section.Overview);
        ViewContainers(ui, shell);
        Assert.Empty(shell.Data!.Collapsed!);
        ui.Expect("project-heading").IsVisible();
        Assert.Equal(reads, calls.Count);
    }

    [Fact]
    public async Task PaletteRangeIndexDoesNotExpandMappingsOrReenumerateRows()
    {
        using var session = new Session();
        var lease = session.Activate(Seed(), "fixture", "dev", "pin");
        Shell.SearchSource source = new(new Shell(Files, null, new()), lease, "lab",
            Section.Containers, null, null, null, "", []);
        int built = 0;
        IEnumerable<PaletteEntry> Entries()
        {
            built++;
            yield return new(source, 0, "web", "", "api-one shop", new("::1", 51, 9001, "tcp,udp", 3)) { Item = this };
            yield return new(source, 1, "dns", "", "other", Target: 53) { Item = this };
            yield return new(source, 2, "huge", "", "range", new(null, 1, 1, "sctp", 65535)) { Item = this };
            for (int i = 0; i < 25000; i++)
                yield return new(source, i, "test", "", $"pod-{i:D6}") { Item = this };
        }
        var index = await PaletteIndex.Build(Entries(), default);
        async Task<string[]> Find(string q) => (await index.Find(q, default)).Matches.Select(m => m.Title).ToArray();
        Assert.Equal(["web"], await Find("HOST:53/UDP"));
        Assert.Equal(["web"], await Find("host:51/tcp"));
        Assert.Equal(["web", "huge"], (await Find("host:52")).OrderDescending());
        Assert.Equal(["huge"], await Find("host:65535"));
        Assert.Equal(["dns", "huge", "web"], (await Find("53")).Where(t => t != "test").Order());
        Assert.Contains("web", await Find("9002"));
        Assert.Equal(["web"], await Find("I-On"));
        foreach (string invalid in new[] { "host:54/tcp", "host:0", "host:9001/tcp", "host:53/", "host:65536", "host:53/xyz" })
            Assert.Empty(await Find(invalid));
        var many = await index.Find("pod", default);
        Assert.True(many.Truncated);
        Assert.Equal(40, many.Matches.Length);
        for (int i = 24900; i < 25000; i++)
            Assert.Equal(i, Assert.Single((await index.Find($"pod-{i:D6}", default)).Matches).Position);
        Assert.Equal(1, built);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => index.Find("dns", new(true)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PaletteIndex.Build(Entries(), new(true)));
    }

    [Fact]
    public async Task PaletteEngineProjectionKeepsPublicationAndExposureSeparate()
    {
        using var session = new Session();
        var lease = session.Activate(Seed(), "fixture", "dev", "pin");
        var container = new Application.EngineRow(new(lease.ProfileId.ToString(), lease.Generation, "unique-id", "unique-id"),
            ["api-1"], "nginx", "running", null, "shop", "gateway", [new("::1", 8080, 80, "tcp", 3)])
            { ExposedPorts = [new(53, "udp", 1)] };
        var row = new ResourceRow("unique-id", ["api-1"], container: container);
        Shell.SearchSource source = new(new Shell(Files, null, new()), lease, "lab",
            Section.Containers, new([row], DateTime.UnixEpoch), null, null, "", []);
        var index = await PaletteIndex.Build(source.Entries(default), default);
        var hit = Assert.Single((await index.Find("host:8081/tcp", default)).Matches);
        Assert.Same(row, hit.Item);
        Assert.Contains("lab", hit.Hint);
        Assert.Contains("[::1]:8080–8082 → 80–82/tcp", hit.Hint);
        Assert.Contains(Expected("Exposed only", "仅容器内"), Assert.Single((await index.Find("53", default)).Matches).Hint);
        Assert.Empty((await index.Find("host:53/udp", default)).Matches);
        Assert.Empty((await index.Find("host:81", default)).Matches);
        Assert.Equal(2, (await index.Find("gateway", default)).Matches.Length);
        Assert.Equal(2, (await index.Find("unique-ID", default)).Matches.Length);
    }

    [Fact]
    public void PaletteScopeUsesOnlyEndpointMetadata()
    {
        Assert.Contains(Expected("Local endpoint", "本地端点"), Shell.EndpointScope(new SocketTarget(SocketKind.Docker)));
        Assert.Contains(Expected("Remote", "远程"), Shell.EndpointScope(new DockerSshTarget("fake", "test", 22)));
        Assert.Contains(Expected("VM", "虚拟机"), Shell.EndpointScope(new DiscoveredTarget(EngineSource.LocalDocker,
            "demo", "unix:///fixture", EngineProvider.Lima, EnginePrivilege.Unknown)));
        Assert.Contains(Expected("Unknown", "未知"), Shell.EndpointScope(null));
    }

    [Fact]
    public void PaletteShowsOnlyCachedMatchesFromAnUnconnectedWorkspace()
    {
        Seed("lab");
        var node = Profile.ForTarget(new SocketTarget(SocketKind.Node), Path.Combine(directory.FullName, "unused"), label: "CRI-O");
        Files.Change(null, node);
        using var ui = Mount(3);
        var owner = Ready(ui);
        ViewContainers(ui, owner);
        Loaded(ui, owner);
        var row = owner.Data!.Rows[1];
        int reads = calls.Count;
        var other = OpenSibling(ui, owner, node);
        owner.Screen = Surface.Workspace;
        ui.RunUntilIdle();
        Assert.Equal(node, other.Target);

        ui.PressShortcut('k');
        string Status() => Assert.IsType<TextNode>(ui.FindByTestId("command-status")).Content;
        void Cached(int count)
        {
            ui.RunUntil(() => ui.FindAll(n => n.TestIdentifier?.StartsWith("cached-") == true).Count == count);
            ui.RunUntilIdle();
            ui.Expect("command").IsAbsent();
            Assert.Empty(Status());
        }

        ui.Fill("command-query", "host:8080");
        Cached(1);
        Assert.NotEmpty(ui.Within("cached-0").FindAllContainingText("api-00000"));
        ui.Fill("command-query", "host:8083");
        ui.RunUntil(() => Status() == Expected("No cached matches", "缓存中无匹配项"));
        ui.Expect("cached-0").IsAbsent();
        ui.Press(Key.ArrowDown);
        ui.Press(Key.Enter);
        Assert.Equal(Surface.Commands, other.Screen);

        ui.PressShortcut('k');
        Assert.Empty(other.CommandQuery);
        Assert.Empty(Status());
        Assert.NotEmpty(ui.FindAll(n => n.TestIdentifier == "command"));
        ui.Fill("command-query", "host:8082");
        ui.Press(Key.Escape);
        ui.PressShortcut('k');
        ui.Fill("command-query", "host:8081");
        ui.Fill("command-query", "store");
        Cached(3);
        Assert.NotEmpty(ui.Within("cached-1").FindAllContainingText(row.Cells[0]));
        ui.Press(Key.ArrowDown);
        ui.Press(Key.ArrowDown);
        ui.Press(Key.ArrowUp);
        ui.Press(Key.Enter);
        ui.RunUntilIdle();
        Assert.True(owner.IsActiveWorkspace);
        Assert.Same(row, owner.Selected);
        Assert.Null(other.Engine);
        Assert.Equal(reads, calls.Count);
    }

    [Fact]
    public void PaletteResetsToFirstCommandAcrossOverlappingQueries()
    {
        for (int i = 0; i < 40; i++)
            Seed($"lab-{i:D2}" + (i < 25 ? "-east" : "") + (i is >= 10 and < 35 ? "-west" : ""));
        using var ui = Mount();
        var owner = Ready(ui);
        Loaded(ui, owner);
        ui.PressShortcut('k');
        ui.Fill("command-query", "lab-");
        var list = ui.FindByTestId<ListNode>("command-list");
        Assert.Equal(41, list.Count);

        foreach (string query in new[] { "-east", "-west" })
        {
            list.ScrollToIndex(15);
            ui.RunUntilIdle();
            Assert.True(list.FirstVisibleIndex > 0);
            ui.Fill("command-query", query);
            Assert.Equal(26, list.Count);
            Assert.Equal(0, list.FirstVisibleIndex);
        }
        ui.RunUntil(() => ui.FindByTestId<TextNode>("command-status").Content ==
            Expected("No cached matches", "缓存中无匹配项"));
        list.ScrollToIndex(15);
        ui.RunUntilIdle();
        Assert.True(list.FirstVisibleIndex > 0);
        ui.Press(Key.ArrowUp);
        Assert.Equal(0, list.FirstVisibleIndex);
        Assert.Equal(3, calls.Count);
    }

    [Fact]
    public void PaletteRevealsFirstHitEvenWhenScrolledCommandSurvives()
    {
        for (int i = 0; i < 25; i++) Seed($"store-{i:D2}");
        using var ui = Mount(40);
        var shell = Ready(ui);
        ViewContainers(ui, shell);
        Loaded(ui, shell);
        int reads = calls.Count;
        ui.PressShortcut('k');
        ui.Fill("command-query", "store");
        var list = ui.FindByTestId<ListNode>("command-list");
        Assert.Equal(26, list.Count);

        // Scroll without moving the cursor while the search is pending.
        list.ScrollToIndex(15);
        ui.RunUntilIdle();
        Assert.True(list.FirstVisibleIndex > 0);
        ui.RunUntil(() => list.Count == 66);
        Assert.Equal(0, list.FirstVisibleIndex);
        ui.Expect("cached-0").IsVisible();
        ui.Press(Key.Enter);
        Assert.NotNull(shell.Selected);
        Assert.Equal(reads, calls.Count);
    }

    [Fact]
    public void PaletteRevealsSelectedFilterAfterHitsAreInsertedBeforeIt()
    {
        Seed("store");
        using var ui = Mount(40);
        var shell = Ready(ui);
        ViewContainers(ui, shell);
        Loaded(ui, shell);
        int reads = calls.Count;
        ui.PressShortcut('k');
        ui.Fill("command-query", "store");
        var list = ui.FindByTestId<ListNode>("command-list");
        Assert.Equal(2, list.Count);
        ui.Press(Key.ArrowDown);
        ui.RunUntil(() => list.Count == 42);
        Assert.Equal(41, list.LastVisibleIndex);
        ui.Expect("cached-0").IsAbsent();
        ui.Press(Key.Enter);
        Assert.Equal(Surface.Workspace, shell.Screen);
        Assert.Equal("store", shell.Query);
        Assert.Null(shell.Selected);
        Assert.Equal(reads, calls.Count);
    }

    [Fact]
    public void PaletteUsesLatestInputAndOpensRetainedContainerWithoutReading()
    {
        Seed("lab");
        using var ui = Mount(20500);
        var s = Ready(ui);
        ViewContainers(ui, s);
        Loaded(ui, s);
        var row = s.Data!.Rows.Single(r => r.Cells[0] == "api-20001");
        ChooseSection(ui, Section.Images);
        Loaded(ui, s);
        int reads = calls.Count;
        ui.PressShortcut('k');
        ui.Type("command-query", "api");
        ui.RunUntil(() => ui.FindAllContainingText(Expected("Partial results", "仅显示部分结果")).Count != 0, TimeSpan.FromSeconds(10));
        Assert.InRange(ui.FindAll(n => n.TestIdentifier?.StartsWith("cached-") == true).Count, 1, 25);
        for (int i = 0; i < 30; i++) ui.Press(Key.ArrowDown);
        ui.RunUntilIdle();
        ui.Expect("cached-30").IsVisible();
        ui.Expect("cached-0").IsAbsent();
        ui.PressShortcut('k');
        Assert.Empty(s.CommandQuery);
        ui.Expect("cached-0").IsAbsent();
        ui.Fill("command-query", row.Id);
        ui.Fill("command-query", "host:28081/tcp");
        ui.RunUntil(() => ui.FindAll(n => n.TestIdentifier == "cached-0").Count != 0);
        ui.RunUntilIdle();
        Assert.NotEmpty(ui.FindAllContainingText("api-20001"));
        Assert.NotEmpty(ui.FindAllContainingText("28081"));
        ui.Press(Key.ArrowDown);
        ui.Press(Key.ArrowUp);
        ui.Press(Key.Enter);
        Loaded(ui, s);
        Assert.Equal(Section.Containers, s.Area);
        Assert.NotNull(s.Data!.Collapsed);
        Assert.Same(row, s.Selected);
        Assert.Contains(row, s.Page);
        ui.Press(Key.ArrowLeft, KeyModifiers.Alt);
        Assert.Null(s.Selected);
        ui.Press(Key.ArrowRight, KeyModifiers.Alt);
        Assert.Same(row, s.Selected);
        Assert.Equal(reads, calls.Count);
    }

    [Fact]
    public void PaletteThemeAndSlashRespectModifiersAndEditor()
    {
        Seed();
        Files.Save(new Appearance(ThemeMode.Light));
        using var ui = Mount();
        var s = Ready(ui);
        ViewContainers(ui, s);
        Loaded(ui, s);
        ui.Focus("commands");
        ui.Press('/', KeyModifiers.Control);
        Assert.NotSame(ui.FindByTestId("filter"), AppWindow.Of(s).FocusedNode);
        ui.Press('/');
        ui.Type("api/");
        Assert.Equal("api/", s.Query);
        ui.PressShortcut('k');
        ui.Type("command-query", Expected("Toggle light", "切换浅色"));
        ui.Press(Key.Enter);
        ui.RunUntil(() => !s.Saving);
        Assert.Equal(ThemeMode.Dark, Files.Preferences().Theme);
        Assert.Equal(Surface.Workspace, s.Screen);
        Assert.Equal(3, calls.Count);
    }
}
