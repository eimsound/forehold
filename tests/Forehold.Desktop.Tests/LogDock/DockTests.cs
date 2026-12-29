using System.Collections.Concurrent;
using System.Net;
using Forehold.Connections;
using Fuju;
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
        ui.Click("connect");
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
    public void ReviewedProfilesKeepSnapshotsWithinOneLease()
    {
        if (OperatingSystem.IsWindows()) return;
        var files = new DesktopFiles(dir.FullName);
        var remote = Profile.ForTarget(new DockerSshTarget("fixture", "dev", 22));
        var context = Profile.ForTarget(new DiscoveredTarget(EngineSource.DockerContext, "colima",
            "unix://" + new Uri(Path.Combine(dir.FullName, "fixture.sock")).AbsolutePath,
            EngineProvider.Colima, EnginePrivilege.Unknown));
        files.Change(null, remote);
        files.Change(null, context);
        using var ui = UITest.Mount(TestWindow(files, () => fixture));
        var s = ui.Find<Shell>();
        ui.RunUntil(() => s.Ready);
        ui.Click($"profile-{context.Id}");
        ui.Expect("connect").IsAbsent();
        Assert.Empty(fixture.Calls);
        ui.Click("remote-authorize");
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
        ui.Click("nav-Overview");
        ui.Click("nav-Projects");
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
        Assert.Null(s.Engine);
        ui.Expect("connect").IsAbsent();
        Assert.Equal(calls, fixture.Calls.Count);
    }

    [Fact]
    public void KeyboardResizePauseFilterCopyRetainAndDisconnect()
    {
        using var ui = Mount(out var s);
        s.Options = s.Options with { LineNumbers = true };
        ui.Click(ui.FindByText(s.Page[0].Cells[0]));
        ui.Press('l');
        Assert.Single(s.LogTabs);
        Loaded(ui, s);
        var first = s.ActiveLog!;
        var log = ui.Find<LogView>();
        Assert.True(log.Bounds.Height >= 70);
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
        var grip = ui.FindByTestId("log-resize");
        ui.Drag(grip, new Point(480, 300));
        Assert.NotEqual(280, s.LogsHeight);
        ui.Click("logs-toggle");
        Assert.True(s.LogsCollapsed);
        ui.Click(ui.FindByText(s.Page[1].Cells[0]));
        ui.Click("open-log");
        Loaded(ui, s);
        Assert.Equal(2, s.LogTabs.Length);
        Assert.Empty(s.ActiveLog!.Query);
        ui.Click("log-left");
        Assert.Same(first, s.ActiveLog);
        Assert.True(log.IsMounted);
        Assert.True(log.Selection.HasSelection);
        Assert.Equal("hello", log.Query);
        Assert.Empty(log.Filter);
        ui.Click("nav-Overview");
        ui.Click("dock");
        Assert.True(s.LogsCollapsed);
        Assert.True(s.Dock);
        ui.Click("logs-toggle");
        Assert.False(s.Dock);
        Assert.Equal(2, fixture.Reads);
        ui.Click("workspace-close-1");
        Assert.Empty(s.LogTabs);
        Assert.Null(first.Snapshot.Value);
        Assert.Empty(first.Query);
        Assert.False(log.IsMounted);
    }

    [Fact]
    public void ProjectExplicitOnlyCancelAndRestartNeverRetargets()
    {
        using var ui = Mount(out var s);
        ui.Click("nav-Projects");
        ui.RunUntil(() => !s.Loading && !s.Filtering);
        ui.Click(ui.FindByText("store"));
        ui.Click("open-log");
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
        ui.RunUntilIdle();
        ui.Click(ui.FindByText(s.Page[0].Cells[0]));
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
        ui.Click("log-collapse");
        Assert.True(s.LogsCollapsed);
        ui.Click("log-collapse");
        Assert.False(s.LogsCollapsed);
        ui.Click("log-close");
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
            ui.Click(ui.FindByText(s.Page[i].Cells[0]));
            ui.Click("open-log");
            Loaded(ui, s);
        }
        Assert.Equal(Shell.TabLimit, fixture.Reads);
        Assert.Equal(Shell.TabLimit, s.LogTabs.Length);
        Assert.NotEmpty(s.Notice);
        ui.RunAnimations();
        var strip = ui.FindByTestId<ListNode>("log-strip");
        Assert.Equal(Shell.TabLimit - 1, strip.LastVisibleIndex);
        Assert.InRange(ui.FindAll(n => n.TestIdentifier == "log-tab").Count, 1, Shell.TabLimit - 1);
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
