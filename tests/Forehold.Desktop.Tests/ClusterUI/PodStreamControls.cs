using Forehold.Desktop.Cluster;
using Fuju;
using Fuju.Terminal;
using Fuju.Testing;
using Xunit;

namespace Forehold.Desktop.Tests.ClusterUI;

public sealed partial class Interactions
{
    UITest Streams(PodStreamFixture api, out Shell shell, bool follow = true, bool exec = true)
    {
        Files.Change(null, api.Profile);
        var ui = Mount(out shell);
        var s = shell;
        Assert.Null(s.View);
        ui.Click("nav-Pod");
        Wait(ui, () => !s.Connecting && !s.Loading && !s.Filtering && api.Watching == 1);
        Assert.True(s.Browser!.Direct);
        Assert.Equal(ResourceType.Pods, s.View!.Type);
        Assert.Equal("demo", s.View.Namespace);
        Assert.Single(api.Requests, r => r.Contains("/pods?limit="));
        Assert.Single(api.Requests, r => r.Contains("/pods?watch=true"));
        Assert.Equal(1, api.Watching);
        Assert.Empty(s.Error);
        ui.Click(ui.FindByText("web-0"));
        return ui;
    }

    static void Visible(UITest ui, string id)
    {
        Wait(ui, () => ui.FindAll(n => n.TestIdentifier == id).Count > 0);
        ui.RunAnimations();
    }

    static void PreviewPod(UITest ui, bool terminal)
    {
        if (terminal)
        {
            ui.Click("open-terminal");
            Visible(ui, "terminal-preview");
            Shot(ui, "pod-shell");
            ui.Click("terminal-bash");
            ui.Click("terminal-preview");
            Visible(ui, "terminal-ready");
            Assert.NotEmpty(ui.FindAllContainingText("80 × 24"));
            Assert.NotEmpty(ui.FindAllContainingText("/bin/bash"));
        }
        else return;
        Shot(ui, terminal ? "pod-terminal" : "pod-live");
        foreach (string value in new[] { "demo/web-0", "uid-a", "app", "cri://current", "#2" })
            Assert.NotEmpty(ui.FindAllContainingText(value));
    }

    static void ConfirmPod(UITest ui, bool terminal)
    {
        if (terminal) ui.Click(ui.FindByText(Expected("Run", "运行")));
        else ui.Click("log-live");
        // A connecting stream has an indeterminate progress ring, even while the fixture holds its reply.
        ui.RunUntilIdle();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PodExecPreservesArgvOutputAndExitCode(bool confirm)
    {
        using var api = new PodStreamFixture(Path.Combine(dir.FullName, "config"));
        using var ui = Streams(api, out var shell);
        shell.Options = shell.Options with { ConfirmChanges = confirm };
        ui.Click("open-terminal");
        Visible(ui, "terminal-argv");
        ui.Type("terminal-argv", "echo\nsession key\n");
        ui.Click("terminal-exec");
        if (confirm)
        {
            ui.Click("terminal-preview");
            Visible(ui, "terminal-ready");
            Assert.DoesNotContain(api.Requests, r => r.Contains("/exec?"));
        }
        ConfirmPod(ui, true);
        Visible(ui, "exec-output");
        ui.Expect("exec-output").ContainsText("token=value");
        ui.Expect("exec-output").ContainsText("secret=error");
        Assert.NotEmpty(ui.FindAllContainingText("exit 7"));
        var request = Assert.Single(api.Requests, r => r.Contains("/exec?"));
        Assert.Equal(2, request.Split("command=").Length - 1);
    }

    [Fact]
    public void NamespaceListDeniedStillAllowsManualAndAllNamespaces()
    {
        using var api = new PodStreamFixture(Path.Combine(dir.FullName, "config"));
        using var ui = Streams(api, out var shell);
        var browser = shell.Browser;
        ui.Click("namespace");
        Wait(ui, () => !shell.NamespaceBusy);
        Assert.Equal(Clusters.State.Denied, shell.NamespaceResult!.State);
        ui.Fill("namespace-input", "other");
        ui.Click("use-ns");
        Wait(ui, () => !shell.Loading && !shell.Filtering);
        Assert.Equal("other", shell.View!.Namespace);
        Assert.Empty(shell.KPage);
        ui.Click("namespace");
        ui.Click("all-ns");
        Wait(ui, () => !shell.Loading && !shell.Filtering);
        Assert.Equal(ResourceView.All, shell.View!.Namespace);
        Assert.Equal("web-0", Assert.Single(shell.KPage).Name);
        Assert.Same(browser, shell.Browser);
    }

    [Fact]
    public void EvictionUsesSelectedUidWithoutReconnecting()
    {
        using var api = new PodStreamFixture(Path.Combine(dir.FullName, "config"));
        using var ui = Streams(api, out var shell);
        var browser = shell.Browser;
        shell.Options = shell.Options with { ConfirmChanges = false };
        ui.Click("evict");
        Wait(ui, () => !shell.Dispatching);
        Assert.Contains("uid-a", api.Eviction);
        Assert.Single(api.Requests, r => r.EndsWith("/eviction"));
        Assert.Same(browser, shell.Browser);
    }

    [Fact]
    public void PodStreamFollowPreservesRawValuesAndStopsOnDemand()
    {
        using var api = new PodStreamFixture(Path.Combine(dir.FullName, "config"));
        using var ui = Streams(api, out var s, exec: false);
        ui.Expect("open-terminal").IsVisible();
        ui.Click("open-log");
        Wait(ui, () => ui.Find<Shell>().ActiveLog?.Snapshot.Value != null);
        Visible(ui, "log-live");
        var tab = Assert.Single(s.LogTabs);
        Wait(ui, () => tab.Snapshot.Value != null);
        ConfirmPod(ui, false);
        Wait(ui, () => tab.Live.Value?.View.Count >= 3 || tab.Error.Value != "");
        Assert.Empty(tab.Error.Value);
        Assert.Null(tab.Snapshot.Value);
        var ring = tab.Live.Value!.View;
        Assert.Contains("[Combined]  消息", ring.GetText(ring.KeyAt(0)));
        Assert.Contains("tiny", ring.GetText(ring.KeyAt(1)));
        Assert.EndsWith(new string('界', 1500), ring.GetText(ring.KeyAt(2)));
        ui.Click("live-pause");
        ui.Click("live-pause");
        ui.Click("nav-overview");
        Assert.Same(tab, s.ActiveLog);
        ui.Click("live-stop");
        Wait(ui, () => tab.Ended.Value && api.Closed);
        Assert.Single(api.Requests, r => r.Contains("follow=true"));
        Assert.True(ui.Await(s.CloseAsync()));
    }

    [Fact]
    public void PodStreamTerminalUsesReviewedShellOnceAndClosesWithLease()
    {
        using var api = new PodStreamFixture(Path.Combine(dir.FullName, "config"));
        using var ui = Streams(api, out var s, follow: false);
        var reads = api.Requests.Count;
        PreviewPod(ui, true);
        Assert.Equal(reads, api.Requests.Count);
        ConfirmPod(ui, true);
        Wait(ui, () => ui.FindAll<TerminalNode>().Count == 1);
        var terminal = ui.Find<TerminalNode>();
        ui.Click(terminal);
        ui.Type("abc");
        Wait(ui, () => api.Input == "abc");
        Assert.Contains("fixture output", ui.Await(terminal.Session.ReadAsync()));
        ui.Click("open-terminal");
        ui.Click("nav-overview");
        Assert.Single(s.LogTabs);
        Assert.Single(api.Requests, r => r.Contains("/exec?"));
        var lease = s.Browser!.Lease;
        RetireOnlyWorkspace(ui);
        Wait(ui, () => api.Closed);
        Assert.True(lease.Lifetime.IsCancellationRequested);
        Assert.Empty(s.LogTabs);
        Wait(ui, () => !s.IsMounted);
        Assert.True(ui.Await(ui.Find<Shell>().CloseAsync()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PodStreamIdentityMismatchExpiresSummaryWithoutSubstitution(bool terminal)
    {
        using var api = new PodStreamFixture(Path.Combine(dir.FullName, "config"));
        using var ui = Streams(api, out var s);
        ui.Click("nav-overview");
        Wait(ui, () => s.Readings.ContainsKey(ResourceType.Pods));
        ui.Click("nav-Pod");
        Wait(ui, () => !s.Loading && !s.Filtering);
        ui.Click(ui.FindByText("web-0"));
        ui.Click("open-log");
        Wait(ui, () => ui.Find<Shell>().ActiveLog?.Snapshot.Value != null);
        Visible(ui, "log-live");
        var tab = Assert.Single(s.LogTabs);
        var snapshot = tab.Snapshot.Value;
        PreviewPod(ui, terminal);
        api.Changed = true;
        ConfirmPod(ui, terminal);
        Wait(ui, () => tab.Ended.Value && s.LogTabs.Length == 1);
        Assert.Same(snapshot, tab.Snapshot.Value);
        Assert.Null(tab.Live.Value);
        Assert.False(s.Snapshot!.IsCurrent);
        Assert.True(s.Readings[ResourceType.Pods].Expired());
        Assert.DoesNotContain(api.Requests, r => r.Contains("follow=true") || r.Contains("/exec?"));
        Assert.Single(api.Requests, r => r.Contains("/pods?limit="));
        Assert.Equal(2, api.Requests.Count(r => r.Contains("/pods?watch=true")));
        Assert.True(ui.Await(s.CloseAsync()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WatchReplacementStopsRunningPodStreams(bool terminal)
    {
        using var api = new PodStreamFixture(Path.Combine(dir.FullName, "config"));
        using var ui = Streams(api, out var s);
        if (!terminal)
        {
            ui.Click("open-log");
            Wait(ui, () => ui.Find<Shell>().ActiveLog?.Snapshot.Value != null);
        Visible(ui, "log-live");
        }
        PreviewPod(ui, terminal);
        ConfirmPod(ui, terminal);
        Wait(ui, () => terminal ? ui.FindAll<TerminalNode>().Count > 0 : s.ActiveLog?.Live.Value?.View.Count >= 1);
        api.PushReplacement.SetResult();
        Wait(ui, () => s.CurrentItem == null && s.KPage[0].Uid == "uid-b" && api.Closed);
        if (terminal) Assert.Empty(s.LogTabs);
        else Assert.True(Assert.Single(s.LogTabs).Ended.Value);
        Assert.Single(api.Requests, r => r.Contains("/pods?limit="));
        Assert.Single(api.Requests, r => r.Contains("/pods?watch=true"));
        Assert.Single(api.Requests, r => r.Contains("follow=true") || r.Contains("/exec?"));
        Assert.True(ui.Await(s.CloseAsync()));
        Wait(ui, () => api.Watching == 0);
    }

    [Theory]
    [InlineData(false, "scope")]
    [InlineData(true, "scope")]
    [InlineData(false, "restart")]
    [InlineData(true, "runtime")]
    [InlineData(true, "cancel")]
    [InlineData(true, "review")]
    [InlineData(false, "stale")]
    [InlineData(true, "revision")]
    [InlineData(false, "review")]
    [InlineData(true, "stale")]
    public void PodStreamReviewCannotSurviveDrift(bool terminal, string change)
    {
        using var api = new PodStreamFixture(Path.Combine(dir.FullName, "config"));
        using var ui = Streams(api, out var s);
        ui.Click("open-log");
        Wait(ui, () => ui.Find<Shell>().ActiveLog?.Snapshot.Value != null);
        Visible(ui, "log-live");
        var tab = Assert.Single(s.LogTabs);
        var reads = api.Requests.Count;
        PreviewPod(ui, terminal);
        switch (change)
        {
            case "scope": s.ScopeName = "other"; break;
            case "restart": s.CurrentItem!.Data.Containers[0].Restarts++; break;
            case "runtime": s.CurrentItem!.Data.Containers[0].RuntimeId = "cri://two"; break;
            case "revision": s.CurrentItem!.Data.Revision = "8"; break;
            case "review": s.Review = null; break;
            case "stale": s.View!.Invalidate(); break;
        }
        if (change != "cancel") ConfirmPod(ui, terminal);
        ui.Press(Key.Escape);
        ui.RunAnimations();
        Assert.True(ui.Await(s.CloseAsync()));
        Assert.Equal(reads, api.Requests.Count);
        Assert.Null(tab.Live.Value);
        Assert.Empty(s.LogTabs);
    }

    [Fact]
    public void PodStreamRejectsPreviousInitAndMissingIdentityWithoutProbes()
    {
        using var api = new PodStreamFixture(Path.Combine(dir.FullName, "config"));
        using var ui = Streams(api, out var s);
        ui.Click("k-Logs");
        ui.Click("dock-previous");
        Wait(ui, () => s.ActiveLog?.Snapshot.Value != null);
        Assert.False(s.CanReviewLive(s.ActiveLog!));
        ui.Expect("log-live").IsVisible();
        ui.Click("dock-current");
        Wait(ui, () => ui.Find<Shell>().ActiveLog?.Snapshot.Value != null);
        Visible(ui, "log-live");
        var tab = s.ActiveLog!;
        var reads = api.Requests.Count;
        var data = s.CurrentItem!.Data;
        var app = data.Containers[0];
        Assert.True(s.CanReviewLive(tab));
        app.Init = true;
        Assert.False(s.CanReviewLive(tab));
        app.Init = false;
        data.Phase = "Pending";
        Assert.False(s.CanReviewLive(tab));
        data.Phase = "Running";
        data.Containers.Add(app.Clone());
        Assert.False(s.CanReviewLive(tab));
        data.Containers.RemoveAt(1);
        app.ClearRestarts();
        Assert.False(s.CanReviewLive(tab));
        app.Restarts = 2;
        data.Uid = "replacement";
        Assert.False(s.CanReviewLive(tab));
        data.Uid = "uid-a";
        app.RuntimeId = "";
        Assert.False(s.CanReviewLive(tab));
        ui.Press('s');
        Assert.Equal(reads, api.Requests.Count);
        Assert.True(ui.Await(s.CloseAsync()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PodStreamClosingWhileConnectingCancelsBeforeDispatch(bool terminal)
    {
        using var api = new PodStreamFixture(Path.Combine(dir.FullName, "config"));
        using var ui = Streams(api, out var s);
        if (!terminal)
        {
            ui.Click("open-log");
            Wait(ui, () => ui.Find<Shell>().ActiveLog?.Snapshot.Value != null);
        Visible(ui, "log-live");
        }
        PreviewPod(ui, terminal);
        int Preflights() => api.Requests.Count(r => r.EndsWith("/pods/web-0"));
        var reads = Preflights();
        api.Hold = true;
        ConfirmPod(ui, terminal);
        Wait(ui, () => Preflights() > reads);
        CloseTab(ui, ui.FindByTestId("log-tab"));
        Wait(ui, () => api.Closed);
        Assert.Empty(s.LogTabs);
        Assert.DoesNotContain(api.Requests, r => r.Contains("follow=true") || r.Contains("/exec?"));
        Assert.True(ui.Await(s.CloseAsync()));
    }

    [Fact]
    public void PodStreamInactiveWorkspaceCannotReviewOrTransferAuthority()
    {
        using var api = new PodStreamFixture(Path.Combine(dir.FullName, "config"));
        using var ui = Streams(api, out var owner);
        ui.Click("open-log");
        Wait(ui, () => ui.Find<Shell>().ActiveLog?.Snapshot.Value != null);
        Visible(ui, "log-live");
        var tab = Assert.Single(owner.LogTabs);
        var reads = api.Requests.Count;
        ui.Click("workspace-open");
        ui.RunUntilIdle();
        var other = owner.LiveWorkspaces.Single(s => s.IsActiveWorkspace);
        Assert.NotSame(owner, other);
        Wait(ui, () => other.View != null && !other.Loading && api.Watching == 2);
        Assert.NotSame(owner.Browser, other.Browser);
        Assert.Equal(ResourceType.Pods, other.View!.Type);
        Assert.Empty(other.LogTabs);
        Assert.False(owner.CanReviewLive(tab));
        ui.Press('s');
        ui.Press('l');
        ui.Expect("terminal-preview").IsAbsent();
        Assert.Empty(other.LogTabs);
        Assert.True(other.ActivateWorkspace(owner));
        ui.RunUntilIdle();
        Assert.True(owner.CanReviewLive(tab));
        Assert.Same(tab, owner.ActiveLog);
        Assert.Equal(reads + 2, api.Requests.Count);
        Assert.True(ui.Await(owner.CloseAsync()));
    }
}
