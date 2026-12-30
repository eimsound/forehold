using System.Collections.Concurrent;
using System.Net;
using Forehold.Connections;
using Forehold.Diagnostics;
using Fuju;
using Fuju.Fluent;
using Fuju.Testing;
using Xunit;

namespace Forehold.Desktop.Tests.Insights;

[Collection(nameof(DesktopScreenshotCollection))]
public sealed class EngineInsightsTests : IDisposable
{
    readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("forehold-insights-");
    readonly Api api = new();
    static string? Screenshots => Environment.GetEnvironmentVariable("FOREHOLD_SCREENSHOTS");
#if FUJU_LINUX_TEST
    readonly Fuju.Linux.Typography.LinuxTextSystem? fonts = Screenshots == null ? null : new();
#endif

    public void Dispose()
    {
#if FUJU_LINUX_TEST
        fonts?.Dispose();
#endif
        api.Dispose();
        directory.Delete(true);
    }

    UITest Connect(out Shell shell)
    {
        var files = new DesktopFiles(directory.FullName);
        files.Change(null, Profile.ForTarget(new SocketTarget(SocketKind.Docker),
            Path.Combine(directory.FullName, "preview.sock"), label: "Workshop"));
        var ui = UITest.Mount(TestWindow(files, () => api), new TestOptions
        {
            ImageDecoder = new Fuju.Imaging.PngDecoder(),
#if FUJU_LINUX_TEST
            TextSystem = fonts,
#endif
        });
        var view = shell = ui.Find<Shell>();
        ui.RunUntil(() => view.Ready);
        ViewContainers(ui, view);
        ui.RunUntil(() => view.Page.Length > 0);
        Assert.Equal(3, api.Calls.Count);
        return ui;
    }

    static void Capture(UITest ui, string name)
    {
        if (Screenshots is not { Length: > 0 } path) return;
        Directory.CreateDirectory(path);
        ui.RunUntil(() => ui.FindAll<ImageNode>().All(n => n.LoadState == ImageLoadState.Loaded));
        ui.RunAnimations();
        ui.Capture().Save(Path.Combine(path, $"insights-{name}.png"));
    }

    [Fact]
    public void DeactivatingWorkspaceStopsPendingSamplingUntilOptIn()
    {
        using var ui = Connect(out var shell);
        MetricsTab(ui, shell);
        var lease = shell.Engine!.Lease;
        var facts = shell.Facts;
        api.Hold = true;
        ui.Click("start-sampling");
        ui.RunUntil(() => api.Stats == 2);
        ui.Click("workspace-open");
        ui.RunUntilIdle();
        Assert.False(shell.Sampling);
        ui.RunUntil(() => !shell.MetricBusy && api.Cancelled);
        var other = shell.LiveWorkspaces.Single(s => s.IsActiveWorkspace);
        ui.RunUntil(() => !other.Connecting && !other.Loading);
        Assert.Empty(other.Facts);
        Assert.True(other.ActivateWorkspace(shell));
        ui.RunUntilIdle();
        Assert.Equal(facts, shell.Facts);
        Assert.Same(lease, shell.Engine!.Lease);
        Assert.False(shell.Sampling);
        Assert.Equal(12, api.Calls.Count);
    }

    [Fact]
    public void LargeAttentionListPagesAndOpensCachedIdentity()
    {
        api.Count = 20000;
        using var ui = Connect(out var shell);
        var snapshot = shell.Data!;
        ChooseSection(ui, Section.Overview);
        Assert.Same(snapshot.Rows, shell.Data!.Rows);
        Assert.Equal(12000, snapshot.Totals!.Issues);
        Assert.InRange(ui.FindAll(n => n.TestIdentifier == "overview-row").Count, 2, 50);
        var filters = ui.FindByTestId<SegmentedNode>("overview-filters");
        Assert.Equal(2, filters.Selected);
        Capture(ui, "overview-wide");
        ui.Click("overview-Published");
        ui.Click("overview-Running");
        ui.Click("overview-Exited");
        ui.Click("overview-All");
        Assert.Same(filters, ui.FindByTestId("overview-filters"));
        Assert.Equal(0, filters.Selected);
        ui.Click("overview-Attention");
        ui.Click("overview-next");
        Assert.Equal(1, ui.Find<PagerControlNode>().SelectedPageIndex);
        ui.Window.Resize(new Size(800, 560), 1);
        ui.RunUntilIdle();
        Capture(ui, "overview-narrow");
        var expected = snapshot.Rows.Where(r => r.Container!.State is "dead" or "restarting" ||
            r.Container.Status == "Up (unhealthy)").ElementAt(Inventory.PageSize);
        ui.Click(ui.FindByText(expected.Cells[0]));
        ui.RunUntil(() => !shell.Filtering);
        Assert.Same(expected, shell.Selected);
        Assert.Equal(Section.Containers, shell.Area);
        Assert.Equal(3, api.Calls.Count);
    }

    [Fact]
    public void OverviewFiltersLocallyAndOpensMetricsOnTheMatchedContainer()
    {
        using var ui = Connect(out var shell);
        ChooseSection(ui, Section.Overview);
        ui.Click("overview-All");
        ui.Type("overview-filter", "host:8083");
        ui.RunUntil(() => ui.FindAll(n => n.TestIdentifier == "overview-row").Count == 1);
        ui.ExpectText("worker-00003").IsVisible();
        Assert.Equal(3, api.Calls.Count);
        ui.Click("overview-metrics");
        ui.RunUntil(() => shell.Tab == DetailTab.Metrics && !shell.MetricBusy);
        Assert.Equal("worker-00003", shell.Selected!.Cells[0]);
        Assert.False(shell.Sampling);
        Assert.Equal(1, api.Stats);
    }

    [Fact]
    public void InspectAndEnvironmentShareRawFields()
    {
        using var ui = Connect(out var shell);
        ui.Click(ui.FindByText("worker-00003"));
        ui.Click("tab-Evidence");
        ui.RunUntil(() => !shell.Inspecting);
        Assert.Contains(shell.Facts, f => f.Value.Contains("[::1]:8080"));
        Assert.Contains(shell.Facts, f => f.Value.Contains("/private/secret"));
        Assert.Contains(shell.Facts, f => f.Label == UiText.Words.Health && f.Value == UiText.Words.Unknown);
        Assert.DoesNotContain(shell.Facts, f => f.Value.Contains("hidden-value"));
        ui.Click("inspect-switch");
        var json = ui.Find<Fuju.Editor.CodeEditorNode>();
        Assert.True(json.IsReadOnly);
        Assert.Contains("API_TOKEN", json.Document.Text);
        Assert.Contains("API_TOKEN=hidden-value", json.Document.Text);
        Assert.DoesNotContain(shell.Engine!.Lease.ProfileId.ToString(), json.Document.Text);
        Capture(ui, "inspect");
        ui.Click("inspect-switch");
        ui.Click("tab-Environment");
        ui.RunUntil(() => !shell.Inspecting);
        Assert.Equal(["API_TOKEN=hidden-value", "MODE=hidden-value"], shell.Facts.Select(f => f.Value));
        ui.Type("inspect-filter", "mode=");
        ui.ExpectText("MODE=hidden-value").IsVisible();
        Assert.Empty(ui.FindAllContainingText("API_TOKEN="));
        ui.Click("tab-Summary");
        ui.Click("tab-Evidence");
        ui.RunUntil(() => !shell.Inspecting);
        Assert.Equal(4, api.Calls.Count);
    }

    static void MetricsTab(UITest ui, Shell shell)
    {
        ui.Click(ui.FindByText("worker-00003"));
        ui.Click("tab-Metrics");
        ui.RunUntil(() => !shell.MetricBusy);
        Assert.Empty(shell.DetailError);
        Assert.False(shell.Sampling);
        Assert.Equal(2, ui.FindAll(n => n.TestIdentifier == "metric-chart").Count);
    }

    [Theory]
    [InlineData("null", false)]
    [InlineData("[]", true)]
    [InlineData("[\"hidden-value\"]", false)]
    public void AbsentOrInvalidEnvironmentIsUnknownAndMissingAttemptStopsBeforeStats(string env, bool empty)
    {
        api.EnvironmentJson = env;
        api.Started = "";
        using var ui = Connect(out var shell);
        ui.Click(ui.FindByText("worker-00003"));
        ui.Click("tab-Environment");
        ui.RunUntil(() => !shell.Inspecting);
        Assert.Equal(empty ? UiText.Words.None : env == "null" ? "Unread" : "Truncated", Assert.Single(shell.Facts).Value);
        ui.ExpectText(empty ? UiText.Words.None : env == "null" ? Expected("Unread", "未读取") :
            Expected("Incomplete", "数据不完整")).IsVisible();
        ui.Click("tab-Metrics");
        ui.RunUntil(() => !shell.MetricBusy);
        Assert.Equal(UiText.Words.InstanceChanged, shell.DetailError);
        Assert.False(shell.Sampling);
        Assert.Equal(4, api.Calls.Count);
    }

    [Fact]
    public void ChangedAttemptRejectsNextSampleAndPreservesPreviousSnapshot()
    {
        using var ui = Connect(out var shell);
        MetricsTab(ui, shell);
        var before = shell.Facts;
        api.Started = "2026-02-01T01:02:03Z";
        ui.Click("start-sampling");
        ui.RunUntil(() => !shell.MetricBusy);
        Assert.Equal(UiText.Words.InstanceChanged, shell.DetailError);
        Assert.Equal(before, shell.Facts);
        Assert.False(shell.Sampling);
        Assert.Equal(1, api.Stats);
        Assert.Equal(8, api.Calls.Count);
    }

    [Fact]
    public void LiveSamplesKeepBothChartsMountedAndPreserveKeyboardInspection()
    {
        using var ui = Connect(out var shell);
        MetricsTab(ui, shell);
        Node[] Charts() => ui.FindAll(n => n.TestIdentifier == "metric-chart").ToArray();
        string[] Readouts() => ui.FindAll(n => n.TestIdentifier == "sample-value")
            .Cast<TextNode>().Select(n => n.Content).ToArray();
        var charts = Charts();
        var first = Readouts();
        var initial = shell.Facts;
        ui.Focus(charts[0]);
        ui.Press(Key.ArrowLeft);
        ui.Click("start-sampling");
        ui.RunUntil(() => shell.Facts[1].Value != initial[1].Value);
        var second = Readouts();
        Assert.NotEqual(first[0], second[0]);
        Assert.EndsWith(shell.Facts[1].Value, second[0]);
        Assert.EndsWith(shell.Facts[2].Value, second[1]);
        ui.Focus(charts[0]);
        ui.Press(Key.ArrowLeft);
        Assert.Equal(first, Readouts());

        var beforeTick = shell.Facts;
        ui.RunUntil(() => shell.Facts != beforeTick, TimeSpan.FromSeconds(8));
        Assert.True(shell.Sampling);
        Assert.Equal(charts, Charts());
        Assert.Equal(first, Readouts());
        ui.Press(Key.ArrowRight);
        Assert.Equal(second, Readouts());
        ui.Press(Key.ArrowRight);
        Assert.EndsWith(shell.Facts[1].Value, Readouts()[0]);
        Assert.EndsWith(shell.Facts[2].Value, Readouts()[1]);
        ui.Click("stop-sampling");
    }

    [Fact]
    public void SamplingRequiresOptInAndStopsOnFailure()
    {
        using var ui = Connect(out var shell);
        MetricsTab(ui, shell);
        Assert.Equal(7, api.Calls.Count);
        for (var i = 0; i < 5; i++)
        {
            ui.Click("reload-detail");
            ui.RunUntil(() => !shell.MetricBusy);
        }
        Assert.Equal(22, api.Calls.Count);
        string[] Readouts() => ui.FindAll(n => n.TestIdentifier == "sample-value")
            .Cast<TextNode>().Select(n => n.Content).ToArray();
        var latest = Readouts();
        Assert.Equal(2, latest.Length);
        ui.FindByTestId("memory-use");
        ui.Focus(ui.FindAll(n => n.TestIdentifier == "metric-chart")[0]);
        ui.Press(Key.ArrowLeft);
        var previous = Readouts();
        Assert.NotEqual(latest[0], previous[0]);
        Assert.NotEqual(latest[1], previous[1]);
        ui.Press(Key.ArrowRight);
        Assert.Equal(latest, Readouts());
        Assert.Equal(22, api.Calls.Count);
        ui.Click("start-sampling");
        ui.RunUntil(() => api.Calls.Count == 25);
        Assert.True(shell.Sampling);
        Capture(ui, "metrics-wide");
        ui.Window.Resize(new Size(800, 560), 1);
        ui.RunUntilIdle();
        Capture(ui, "metrics-narrow");
        api.Fail = true;
        ui.RunUntil(() => !shell.MetricBusy, TimeSpan.FromSeconds(8));
        Assert.False(shell.Sampling);
        Assert.Equal(UiText.Words.AccessDenied, shell.DetailError);
        Assert.Equal(8, api.Stats);
        Assert.Equal(27, api.Calls.Count);
        Assert.Empty(ui.FindAllContainingText("hidden-value"));
    }

    [Theory]
    [InlineData("stop-sampling")]
    [InlineData("tab-Summary")]
    [InlineData("settings")]
    [InlineData("nav-Overview")]
    [InlineData("selection")]
    [InlineData("hidden")]
    [InlineData("retire")]
    public void PendingSampleCannotOverlapOrOutliveView(string action)
    {
        using var ui = Connect(out var shell);
        MetricsTab(ui, shell);
        var lease = shell.Engine!.Lease;
        api.Hold = true;
        ui.Click("start-sampling");
        ui.RunUntil(() => api.Stats == 2);
        ui.Click("tab-Metrics");
        ui.Click("reload-detail");
        Assert.True(shell.Sampling);
        switch (action)
        {
            case "retire": RetireOnlyWorkspace(ui); break;
            case "selection": ui.Click(ui.FindByText("worker-00000")); break;
            case "nav-Overview": ChooseSection(ui, Section.Overview); break;
            case "hidden": AppWindow.Of(shell).Hide(); break;
            default: ui.Click(action); break;
        }
        ui.RunUntil(() => !shell.MetricBusy && api.Cancelled);
        Assert.False(shell.Sampling);
        if (action == "hidden") AppWindow.Of(shell).Show();
        if (action == "settings") ui.Click("settings");
        if (action == "retire") Assert.True(lease.Lifetime.IsCancellationRequested);
        if (action is "selection" or "retire" or "nav-Overview") Assert.Empty(shell.Facts);
        ui.RunUntilIdle();
        Assert.False(shell.Sampling);
        Assert.Equal(9, api.Calls.Count);
    }

    [Fact]
    public void HistoryIsBoundedAndRejectsOldForeignAndInvalidValues()
    {
        var attempt = new Instance("profile", Guid.NewGuid(), "id", "id/1");
        var history = new MetricHistory(attempt);
        var now = DateTimeOffset.UnixEpoch;
        for (var i = 0; i < 100; i++)
            history.Append(attempt, new("id", 120, 0, null, null), now = now.AddSeconds(1));
        history.Append(attempt, new("id", null, 0, null, null), now);
        Assert.Equal(MetricGap.MissingBaseline, history.Cpu.Read()[^1].Gap);
        Assert.Equal(0, history.Memory.Read()[^1].Value);
        history.Interrupt();
        history.Append(attempt, new("id", 0, null, null, null), now);
        Assert.Equal(MetricGap.Interrupted, history.Cpu.Read()[^2].Gap);
        Assert.Equal(MetricGap.Interrupted, history.Memory.Read()[^1].Gap);
        Assert.Throws<InvalidDataException>(() => history.Append(attempt, new("id", 0, null, null, null), now.AddSeconds(-1)));
        Assert.Throws<InvalidDataException>(() => history.Append(attempt, new("id", double.NaN, 0, null, null), now));
        Assert.Throws<InvalidDataException>(() => history.Append(attempt, new("other", 0, 0, null, null), now));
        Assert.Throws<InvalidDataException>(() => history.Append(new("profile", attempt.Generation, "id", "id/2"),
            new("id", 0, 0, null, null), now));
        Assert.Equal(MetricHistory.Capacity, history.Cpu.Read().Length);
        Assert.Equal(MetricHistory.Capacity, history.Memory.Read().Length);
    }

    sealed class Api : HttpMessageHandler
    {
        public readonly ConcurrentQueue<string> Calls = new();
        public int Count = 5;
        public string Started = "2026-01-01T01:02:03Z";
        public string EnvironmentJson = """["MODE=hidden-value","API_TOKEN=hidden-value"]""";
        public volatile bool Hold, Fail, Cancelled;
        public int Stats;

        static string Container(int i)
        {
            var (state, status) = (i % 5) switch
            {
                0 => ("running", "Up (unhealthy)"),
                1 => ("dead", "Dead"),
                2 => ("restarting", "Restarting (1)"),
                3 => ("running", "Up (healthy)"),
                _ => ("exited", "Exited (0)")
            };
            return $$$"""
                {"Id":"{{{i:x64}}}","Names":["/worker-{{{i:D5}}}"],"Image":"worker:1.8","State":"{{{state}}}","Status":"{{{status}}}",
                 "Labels":{"com.docker.compose.project":"store","com.docker.compose.service":"jobs"},
                 "Ports":[{"PrivatePort":80,"PublicPort":{{{8080+i}}},"Type":"tcp","IP":"127.0.0.1"}]}
                """;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            Calls.Enqueue(path);
            var id = path.Split('/').ElementAtOrDefault(3);
            if (path.EndsWith("/stats"))
            {
                var i = Interlocked.Increment(ref Stats);
                if (Hold)
                {
                    try { await Task.Delay(Timeout.Infinite, token); }
                    finally { Cancelled = true; }
                }
                if (Fail) return new(HttpStatusCode.Forbidden) { Content = new StringContent("hidden-value") };
                return Ok($$$"""
                    {"precpu_stats":{"cpu_usage":{"total_usage":0},"system_cpu_usage":0},
                     "cpu_stats":{"cpu_usage":{"total_usage":{{{5+i*17%42}}}},"system_cpu_usage":100,"online_cpus":2},
                     "memory_stats":{"usage":{{{(220+i*5+i*7%17)*1048576}}},"limit":536870912},"pids_stats":{"current":4}}
                    """);
            }
            return Ok(path switch
            {
                "/_ping" => "",
                "/version" => """{"ApiVersion":"1.45"}""",
                "/v1.45/containers/json" => "[" + string.Join(",", Enumerable.Range(0, Count).Select(Container)) + "]",
                _ when path.EndsWith("/json") => $$$"""
                    {"Id":"{{{id}}}","Config":{"Image":"worker:1.8","Env":{{{EnvironmentJson}}}},
                     "State":{"Status":"running","StartedAt":"{{{Started}}}"},"Mounts":[{"Type":"bind","Source":"/private/secret","Destination":"/app","RW":true}],
                     "NetworkSettings":{"Ports":{"80/tcp":[{"HostIp":"::1","HostPort":"8080"}]}} }
                    """,
                _ => throw new InvalidOperationException()
            });
        }

        static HttpResponseMessage Ok(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };
    }
}
