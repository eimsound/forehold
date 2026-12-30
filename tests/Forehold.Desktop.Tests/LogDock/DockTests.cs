using System.Collections.Concurrent;
using System.Net;
using Forehold.Connections;
using Fuju;
using Fuju.Fluent;
using Fuju.Platform;
using Fuju.Testing;
using Xunit;

namespace Forehold.Desktop.Tests.LogDock;

[Collection(nameof(DesktopScreenshotCollection))]
public sealed class DockTests : IDisposable
{
    readonly DirectoryInfo dir = Directory.CreateTempSubdirectory("forehold-dock-");
    readonly Engine fixture = new();
    static string? Shots => Environment.GetEnvironmentVariable("FOREHOLD_SCREENSHOTS");
#if FUJU_LINUX_TEST
    readonly Fuju.Linux.Typography.LinuxTextSystem? fonts = Shots == null ? null : new();
#endif
    public void Dispose()
    {
#if FUJU_LINUX_TEST
        fonts?.Dispose();
#endif
        dir.Delete(true);
    }

    sealed class Engine : HttpMessageHandler
    {
        internal readonly ConcurrentQueue<string> Calls = new();
        internal int Reads => Calls.Count(path => path.EndsWith("/logs"));
        internal bool Restart, Block, Canceled;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            Calls.Enqueue(path);
            var id = path.Split('/').ElementAtOrDefault(3);
            if (Block && path.EndsWith("/logs"))
            {
                try { await Task.Delay(Timeout.Infinite, token); }
                finally { Canceled = true; }
            }
            var body = path switch
            {
                "/_ping" => "",
                "/version" => """{"ApiVersion":"1.45"}""",
                "/v1.45/containers/json" => "[" + string.Join(",", Enumerable.Range(0, 512).Select(i => $$$"""
                    {"Id":"{{{i.ToString("x64")}}}","Names":["/app-{{{i}}}"],"State":"running",
                     "Labels":{"com.docker.compose.project":"store","com.docker.compose.service":"svc-{{{i}}}"}}
                    """)) + "]",
                _ when path.EndsWith("/json") => $$"""
                    {"Id":"{{id}}","Config":{"Tty":true},"State":{"Status":"running","StartedAt":"2026-01-0{{(Restart ? 2 : 1)}}T00:00:00Z"} }
                    """,
                _ when path.EndsWith("/logs") => "secret: hidden\n" + string.Concat(Enumerable.Repeat("hello 🌍\n", 500)),
                _ => throw new InvalidOperationException()
            };
            return new(HttpStatusCode.OK) { Content = new StringContent(body) };
        }
    }

    UITest Mount(out Shell shell)
    {
        var files = new DesktopFiles(dir.FullName);
        files.Change(null, Profile.ForTarget(new SocketTarget(SocketKind.Docker), Path.Combine(dir.FullName, "fixture.sock")));
        var ui = UITest.Mount(TestWindow(files, () => fixture), new TestOptions
        {
#if FUJU_LINUX_TEST
            TextSystem = fonts,
#endif
        });
        var s = shell = ui.Find<Shell>();
        ui.RunUntil(() => s.Ready);
        ViewContainers(ui, s);
        ui.Click("group-projects");
        ui.RunUntil(() => !s.Connecting && !s.Loading && !s.Filtering);
        ui.RunUntilIdle();
        Assert.Empty(s.Error);
        return ui;
    }

    static void Loaded(UITest ui, Shell s)
    {
        ui.RunUntil(() => s.ActiveLog is { } tab && !tab.Busy.Value);
        ui.RunUntilIdle();
        Assert.Empty(s.ActiveLog!.Error.Value);
        Assert.NotNull(s.ActiveLog.Snapshot.Value);
    }

    [Fact]
    public void MaximizedDockUsesBackBeforeHistoryAndDisablesForward()
    {
        using var ui = Mount(out var s);
        ui.Click(ui.FindByText(s.Page[0].Cells[0]));
        ui.Press('l');
        Loaded(ui, s);
        ui.Click("back");
        ui.Click("back");
        Assert.Equal(Section.Overview, s.Area);
        Assert.Equal(0, s.Position);
        ui.Expect("back").IsDisabled();
        ui.Expect("forward").IsEnabled();

        ui.Click("log-maximize");
        ui.Expect("back").IsEnabled();
        ui.Expect("forward").IsDisabled();
        ui.Press(Key.ArrowRight, KeyModifiers.Alt);
        ui.Expect("log-resize").IsHidden();
        ui.Expect("back").IsEnabled();
        ui.Expect("forward").IsDisabled();
        ui.Click("back");
        ui.Expect("log-resize").IsVisible();
        ui.Expect("back").IsDisabled();
        ui.Expect("forward").IsEnabled();
        ui.Click("forward");
        Assert.Equal(Section.Containers, s.Area);
    }

    [Fact]
    public void TasksAndPaletteFilterRestoreNormalDockHeight()
    {
        using var ui = Mount(out var s);
        ui.Click(ui.FindByText(s.Page[0].Cells[0]));
        ui.Press('l');
        Loaded(ui, s);
        ui.Click("log-maximize");
        ui.Click("dock");
        Assert.True(s.LogsCollapsed);
        ui.Click("logs-toggle");
        ui.RunAnimations();
        ui.Expect("log-resize").IsVisible();
        ui.Expect("filter").IsVisible();

        ui.Click("log-maximize");
        ui.PressShortcut('k');
        ui.Fill("command-query", "no-such-container");
        ui.Press(Key.Enter);
        ui.RunUntil(() => !s.Filtering);
        Assert.Equal("no-such-container", s.Query);
        Assert.Empty(s.Page);
        ui.Expect("log-resize").IsVisible();
        ui.Expect("filter").IsVisible();
    }

    [Fact]
    public void ReviewedProfilesKeepSnapshotsWithinOneLease()
    {
        if (OperatingSystem.IsWindows()) return;
        var files = new DesktopFiles(dir.FullName);
        var remote = Profile.ForTarget(new DockerSshTarget("fixture", "dev", 22));
        var context = Profile.ForTarget(new DiscoveredTarget(EngineSource.DockerContext, "colima",
            "unix://" + new Uri(Path.Combine(dir.FullName, "fixture.sock")).AbsolutePath,
            EngineProvider.Colima, EnginePrivilege.Unknown));
        files.Change(null, context);
        files.Change(null, remote);
        using var ui = UITest.Mount(TestWindow(files, () => fixture));
        var s = ui.Find<Shell>();
        ui.RunUntil(() => s.Ready);
        ui.Click($"profile-{context.Id}");
        ui.Expect("connect").IsAbsent();
        ViewContainers(ui, s);
        ui.Click("group-projects");
        ui.RunUntil(() => !s.Connecting && !s.Loading && !s.Filtering);
        Assert.Equal(context, s.Engine!.Lease.Profile);
        ui.Click(ui.FindByText(s.Page[0].Cells[0]));
        ui.Expect("open-terminal").IsDisabled();
        ui.Press('s');
        ui.Expect("terminal-status").IsAbsent();
        Assert.Empty(s.LogTabs);
        Assert.Equal(3, fixture.Calls.Count);
        ui.Press('l');
        Loaded(ui, s);
        var tab = Assert.Single(s.LogTabs);
        var calls = fixture.Calls.Count;
        ChooseSection(ui, Section.Overview);
        ChooseSection(ui, Section.Projects);
        ui.RunUntil(() => !s.Loading && !s.Filtering);
        ui.Click(ui.FindByText("store"));
        ui.Expect("compose-editor").IsVisible();
        ui.Click("dock-follow");
        Assert.Same(tab, s.ActiveLog);
        Assert.Equal(calls, fixture.Calls.Count);
        ui.Click($"profile-{remote.Id}");
        ui.RunUntilIdle();
        Assert.True(tab.Lease.Lifetime.IsCancellationRequested);
        Assert.Null(tab.Snapshot.Value);
        Assert.Empty(s.LogTabs);
        ui.RunUntil(() => !s.Connecting && !s.Loading);
        Assert.Equal(remote, s.Engine!.Lease.Profile);
        Assert.Equal(Section.Overview, s.Area);
        Assert.Equal(calls + 3, fixture.Calls.Count);
    }

    [Fact]
    public void KeyboardResizePauseFilterCopyRetainAndDisconnect()
    {
        using var ui = Mount(out var s);
        s.Options = s.Options with { LineNumbers = true };
        ui.RunUntilIdle();
        ui.Click(ui.FindByText(s.Page[0].Cells[0]));
        ui.Press('l');
        Assert.Single(s.LogTabs);
        Loaded(ui, s);
        var first = s.ActiveLog!;
        var log = ui.Find<LogView>();
        Assert.True(log.Bounds.Height >= 70);
        var initialHeight = log.Bounds.Height;
        ui.Click("log-maximize");
        Assert.True(log.Bounds.Height > initialHeight);
        ui.PressShortcut('k');
        ui.Expect("command-query").IsVisible();
        Assert.False(log.IsEffectivelyVisible);
        ui.Press(Key.Escape);
        Assert.Same(log, ui.Find<LogView>());
        Assert.True(log.Bounds.Height > initialHeight);
        ui.PressShortcut(',');
        ui.Expect("settings-navigation").IsVisible();
        ui.Press(Key.Escape);
        Assert.Same(log, ui.Find<LogView>());
        Assert.True(log.Bounds.Height > initialHeight);
        ui.Focus("dock-lines");
        ui.PressShortcut('f');
        Assert.True(ui.FindByTestId("dock-filter").IsFocused);
        ui.Type("first");
        ui.Click("dock-clear");
        Assert.Empty(log.Query);
        ui.Click("log-maximize");
        Assert.Equal(initialHeight, log.Bounds.Height);
        Assert.Same(log, ui.Find<LogView>());
        ui.Type("dock-filter", "hello");
        ui.RunAnimations();
        Assert.Equal(500, log.MatchCount);
        ui.Click("dock-next");
        ui.Click("dock-only");
        ui.RunAnimations();
        ui.Click("dock-select");
        ui.Click("dock-copy");
        Assert.StartsWith("1  ", ui.Platform.TestClipboard.Text);
        Assert.Contains("secret: hidden", ui.Platform.TestClipboard.Text);
        ui.ExpectText(UiText.Words.Copied).IsVisible();
        ui.Click("log-pause");
        ui.Click("dock-refresh");
        Assert.True(first.Paused.Value);
        ui.Click("open-log");
        Assert.Single(s.LogTabs);
        var grip = ui.FindByTestId<SplitGripNode>("log-resize");
        Assert.True(ui.Focus(grip));
        var previousHeight = ui.FindByTestId("log-dock").Bounds.Height;
        ui.Press(Key.ArrowDown);
        Assert.Equal(previousHeight - SplitPanelNode.KeyboardStep, s.LogsHeight);
        ui.Press(Key.ArrowUp);
        Assert.Equal(previousHeight, s.LogsHeight);
        ui.Drag(grip, new Point(480, 300));
        Assert.NotEqual(previousHeight, s.LogsHeight);
        ui.Click("logs-toggle");
        Assert.True(s.LogsCollapsed);
        ui.Click(ui.FindByText(s.Page[1].Cells[0]));
        ui.Click("open-log");
        Loaded(ui, s);
        Assert.Equal(2, s.LogTabs.Length);
        Assert.Empty(s.ActiveLog!.Query);
        var strip = ui.FindByTestId<KeyedTabViewNode<Shell.LogTab, Shell.LogTab>>("log-strip");
        var firstHeader = strip.Headers[0];
        var second = s.ActiveLog;
        Assert.True(ui.Focus(strip.Headers[1]));
        ui.Press(Key.Tab, KeyModifiers.Control | KeyModifiers.Shift);
        Assert.Same(first, s.ActiveLog);
        ui.Press(Key.Tab, KeyModifiers.Control);
        Assert.Same(second, s.ActiveLog);
        ui.Click(firstHeader);
        Assert.Same(first, s.ActiveLog);
        Assert.True(ui.Focus(firstHeader));
        ui.Press(Key.ArrowRight, KeyModifiers.Alt | KeyModifiers.Shift);
        Assert.Same(first, s.LogTabs[1]);
        Assert.Same(firstHeader, strip.Headers[1]);
        Assert.Same(first, s.ActiveLog);
        Assert.True(log.IsMounted);
        Assert.True(log.Selection.HasSelection);
        Assert.Equal("hello", log.Query);
        Assert.Empty(log.Filter);
        ChooseSection(ui, Section.Overview);
        ui.Click("dock");
        Assert.True(s.LogsCollapsed);
        Assert.True(s.Dock);
        ui.Click("logs-toggle");
        Assert.False(s.Dock);
        Assert.Equal(2, fixture.Reads);
        RetireOnlyWorkspace(ui);
        Assert.Empty(s.LogTabs);
        Assert.Null(first.Snapshot.Value);
        Assert.Empty(first.Query);
        Assert.False(log.IsMounted);
    }

    [Fact]
    public void ProjectExplicitOnlyCancelAndRestartNeverRetargets()
    {
        using var ui = Mount(out var s);
        ChooseSection(ui, Section.Projects);
        ui.RunUntil(() => !s.Loading && !s.Filtering);
        ui.Click(ui.FindByText("store"));
        ui.Click("open-log");
        ui.Type("member-filter", "svc-486");
        Assert.Single(ui.FindAll(n => n.TestIdentifier == "pick-member"));
        ui.Click("member-clear");
        var boxes = ui.FindAll(n => n.TestIdentifier == "pick-member");
        Assert.InRange(boxes.Count, 5, 50);
        foreach (var box in boxes.Take(5)) ui.Click(box);
        Assert.Equal(3, fixture.Calls.Count);
        ui.Click("open-members");
        Loaded(ui, s);
        var tab = s.ActiveLog!;
        var retained = tab.Snapshot.Value!;
        Assert.Equal(Shell.MemberLimit, fixture.Reads);
        Assert.True(retained.Truncated);
        for (int i = 0; i < 4; i++)
            Assert.Contains(tab.Members[i].Label, retained.GetText(retained.KeyAt(i * 500)));
        fixture.Block = true;
        ui.Click("dock-refresh");
        ui.RunUntil(() => fixture.Reads == 5);
        ui.Click("log-cancel");
        ui.RunUntil(() => fixture.Canceled);
        Assert.Same(retained, tab.Snapshot.Value);
        Assert.Equal(UiText.Words.Canceled, tab.Error.Value);
        fixture.Block = false;
        fixture.Restart = true;
        ui.Click("dock-refresh");
        ui.RunUntil(() => !tab.Busy.Value);
        Assert.True(tab.Ended.Value);
        Assert.Same(retained, tab.Snapshot.Value);
        Assert.Equal(5, fixture.Reads);
        ui.Click("logs-close");
        Assert.Empty(s.LogTabs);
        Assert.Null(tab.Snapshot.Value);
    }

    [Fact]
    public void NarrowRefreshRetainsFilterAndDoesNotInterceptTextInput()
    {
        using var ui = Mount(out var s);
        ui.Window.Resize(new Size(800, 560), 1);
        ui.RunAnimations();
        ui.Click(ui.FindByText(s.Page[0].Cells[0]));
        ui.RunAnimations();
        ui.Click("open-log");
        Loaded(ui, s);
        ui.Click("dock-only");
        ui.Type("dock-filter", "hello");
        ui.Click("dock-follow");
        var log = ui.Find<LogView>();
        Assert.False(log.IsFollowing);
        ui.Click("dock-refresh");
        Loaded(ui, s);
        ui.RunAnimations();
        var replacement = ui.Find<LogView>();
        Assert.False(log.IsMounted);
        Assert.False(replacement.IsFollowing);
        Assert.Equal("hello", replacement.Query);
        Assert.Empty(replacement.Filter);
        Assert.True(replacement.Bounds.Height >= 48);
        if (Shots != null)
        {
            Directory.CreateDirectory(Shots);
            ui.Capture().Save(Path.Combine(Shots, "logs-narrow.png"));
        }
        var toggle = ui.FindByTestId("log-collapse");
        var dock = ui.FindByTestId("log-dock");
        var fullHeight = dock.Bounds.Height;
        ui.Click(toggle);
        Assert.True(s.LogsCollapsed);
        ui.AdvanceTime(TimeSpan.FromMilliseconds(65));
        Assert.InRange(dock.Bounds.Height, 37, fullHeight - 1);
        ui.RunAnimations();
        Assert.Equal(TabViewNode.StripTop + TabViewNode.TabHeight, dock.Bounds.Height);
        Assert.Same(toggle, ui.FindByTestId("log-collapse"));
        ui.Click(toggle);
        Assert.False(s.LogsCollapsed);
        ui.AdvanceTime(TimeSpan.FromMilliseconds(65));
        Assert.InRange(dock.Bounds.Height, 37, fullHeight - 1);
        ui.RunAnimations();
        Assert.Equal(fullHeight, dock.Bounds.Height);
        Assert.Same(replacement, ui.Find<LogView>());
        CloseTab(ui, ui.FindByTestId("log-tab"));
        Assert.Empty(s.LogTabs);
        ui.Focus("filter");
        ui.Press('l');
        Assert.Empty(s.LogTabs);
        Assert.Equal(2, fixture.Reads);
    }

    [Fact]
    public void BoundedTabsAndDetailReuse()
    {
        using var ui = Mount(out var s);
        ui.Click(ui.FindByText(s.Page[0].Cells[0]));
        ui.Click("tab-Logs");
        ui.RunUntil(() => !s.Inspecting);
        ui.Click("open-log");
        Loaded(ui, s);
        Assert.Equal(1, fixture.Reads);
        for (int i = 1; i <= Shell.TabLimit; i++)
        {
            ui.Click("logs-toggle");
            ui.RunAnimations();
            ui.Click(ui.FindByText(s.Page[i].Cells[0]));
            ui.Click("open-log");
            Loaded(ui, s);
        }
        Assert.Equal(Shell.TabLimit, fixture.Reads);
        Assert.Equal(Shell.TabLimit, s.LogTabs.Length);
        Assert.NotEmpty(s.Notice);
        ui.Window.Resize(new Size(800, 560), 1);
        ui.RunAnimations();
        var strip = ui.FindByTestId<KeyedTabViewNode<Shell.LogTab, Shell.LogTab>>("log-strip");
        Assert.Equal(Shell.TabLimit - 1, strip.SelectedIndex);
        Assert.Equal(Shell.TabLimit, strip.Headers.Length);
        Assert.True(strip.ScrollButtons.Back.IsVisible && strip.ScrollButtons.Forward.IsVisible);
        Assert.True(strip.Strip.ScrollOffset.X > 0);
        var last = s.ActiveLog!;
        var previous = s.LogTabs[^2];
        var point = UITest.CenterOf(strip.Headers[^1]);
        ui.Window.Move(point);
        ui.Window.Down(point, PointerButton.Middle);
        ui.Window.Up(point, PointerButton.Middle);
        ui.RunUntilIdle();
        Assert.Same(previous, s.ActiveLog);
        Assert.Null(last.Snapshot.Value);
        Assert.Equal(Shell.TabLimit - 1, s.LogTabs.Length);
        Assert.Equal(Shell.TabLimit, fixture.Reads);
        ui.Click("logs-close");
        Assert.Empty(s.LogTabs);
    }

    [Fact]
    public void CharacterBudgetIncludesPrefixAndDropsOldest()
    {
        var tail = new DockTail(2);
        for (int i = 0; i < 2; i++) tail.Add(new(2000, j => new string('界', 2048) + j, false), $"[{i}] ");
        var snapshot = tail.Finish();
        Assert.True(snapshot.Truncated);
        var all = Enumerable.Range(0, snapshot.Count).Select(i => snapshot.GetText(snapshot.KeyAt(i))).ToArray();
        Assert.InRange(all.Sum(l => l.Length + 1), 250000, DockTail.MaxChars);
        Assert.EndsWith("1999", all[^1]);
        Assert.StartsWith("[0]", all[0]);
        Assert.StartsWith("[1]", all[^1]);
    }
}
