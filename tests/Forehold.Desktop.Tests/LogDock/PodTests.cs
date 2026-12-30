using Forehold.Application;
using Forehold.Clusters;
using Forehold.Connections;
using Forehold.Desktop.Cluster;
using Forehold.Diagnostics;
using Fuju;
using Fuju.Testing;
using Xunit;

namespace Forehold.Desktop.Tests.LogDock;

[Collection(nameof(DesktopScreenshotCollection))]
public sealed class PodTests : IDisposable
{
    readonly DirectoryInfo dir = Directory.CreateTempSubdirectory("forehold-log-test-");
    readonly Session session = new();

    public void Dispose()
    {
        session.Dispose();
        dir.Delete(true);
    }

    sealed class Api(SessionLease lease) : IClusterIO, IManifestIO
    {
        public SessionLease Lease => lease;
        internal int Lists, Logs;
        internal bool Multiple;
        internal State Response = State.Ok;
        internal TaskCompletionSource? Hold;
        internal string Uid = "uid-a";
        internal string Runtime = "current";
        internal PodSnapshot? Last;
        public Task<ManifestResult> ReadManifestAsync(ManifestTarget target) => throw new NotSupportedException();
        public Task<Reply> ReadAsync(Request request)
        {
            if (request.Resource == "namespaces") return Task.FromResult(new Reply { State = State.Denied });
            Interlocked.Increment(ref Lists);
            var reply = new Reply
            {
                State = State.Ok,
                Rows = { new Forehold.Clusters.Row
                {
                    Namespace = request.Namespace == "" ? "dev" : request.Namespace, Name = "web-0", Uid = Uid, Revision = "1",
                    Containers = { new Container { Name = "web", Restarts = 2, RuntimeId = Runtime, LastRuntimeId = "prev" } }
                } }
            };
            if (Multiple)
            {
                reply.Rows[0].Phase = "Running";
                reply.Rows[0].Containers.Add(new Container { Name = "helper", Restarts = 0, RuntimeId = "second" });
            }
            return Task.FromResult(reply);
        }

        public async Task<(State, LogEntry?)> LogsAsync(PodSnapshot snapshot, bool previous)
        {
            Last = snapshot;
            Interlocked.Increment(ref Logs);
            if (Hold != null) await Hold.Task;
            if (Response != State.Ok) return (Response, null);
            var attempt = previous ? "prev" : "current";
            var source = snapshot.Overview.Evidence.Source;
            return (State.Ok, new(new(source.Profile, source.Generation, source.WorkloadId, attempt),
                DateTimeOffset.UtcNow, null, Channel.Combined, $"TOKEN=hidden\n{attempt} output", null));
        }

        public Task<Reply> PreviewAsync(Reference source, int replicas) => throw new NotSupportedException();
        public Task<Reply> ConfirmAsync(string ticket, bool zero) => throw new NotSupportedException();
        public Task<Reply> ResolveAsync(Reference source, uint port) => throw new NotSupportedException();
        public Task<Reply> StartAsync(Choice choice, uint local) => throw new NotSupportedException();
        public Task<Reply> StopAsync(string ticket) => throw new NotSupportedException();
    }

    UITest Mount(out Shell shell, out Api api, bool logs = true, bool yaml = false,
        Func<ClusterBrowser, Shell.PodPin, ITerminalAttempt>? terminal = null)
    {
        var profile = Profile.ForTarget(new KubeconfigTarget(), Path.Combine(dir.FullName, "fixture"), "test");
        var files = new DesktopFiles(dir.FullName);
        files.Change(null, profile);
        var ui = UITest.Mount(terminal == null ? TestWindow(files) :
            new Window("Fixture", new Size(1320, 820), () => new Shell(files, null, null, Language) { PodTerminal = terminal }));
        var s = shell = ui.Find<Shell>();
        ui.RunUntil(() => s.Ready && !s.Connecting);
        api = new(session.Activate(profile, "fixture", "test", "pin")) { Multiple = terminal != null };
        s.ActivateBrowser(new(api, new(ReadYaml: yaml), logs ? text => text : null, TimeProvider.System), "");
        ui.RunUntilIdle();
        ui.Click("nav-Pod");
        ui.Type("namespace-input", "dev");
        ui.Click("use-ns");
        ui.RunUntil(() => !s.Loading && !s.Filtering);
        ui.Click(ui.FindByText("web-0"));
        return ui;
    }

    [Fact]
    public void TerminalPickerDoesNotReenterOrReadLogs()
    {
        int created = 0;
        using var ui = Mount(out var shell, out var api, terminal: (_, _) =>
        {
            created++;
            throw new InvalidOperationException();
        });
        for (int i = 0; i < 2; i++)
        {
            ui.Click("open-terminal");
            ui.RunAnimations();
            ui.Press('s');
            ui.Press('l');
            ui.RunAnimations();
            var choices = ui.FindAll(n => n.TestIdentifier == "terminal-container");
            Assert.Equal(2, choices.Count);
            ui.Click(choices[0]);
            ui.Press(Key.ArrowDown);
            Assert.Same(choices[1], AppWindow.Of(shell).FocusedNode);
            ui.Press(Key.ArrowUp);
            Assert.Same(choices[0], AppWindow.Of(shell).FocusedNode);
            ui.Press(Key.Escape);
            ui.RunAnimations();
            ui.Expect("terminal-container").IsAbsent();
        }
        Assert.Empty(shell.LogTabs);
        Assert.Equal(0, created);
        Assert.Equal(1, api.Lists);
        Assert.Equal(0, api.Logs);
    }

    [Fact]
    public void PodHeaderOffersYamlAndLogsButPickerBlocksShortcut()
    {
        using var ui = Mount(out var s, out var api, yaml: true);
        ui.Click("k-yaml");
        ui.RunAnimations();
        ui.RunUntil(() => !ui.Find<Shell.ManifestDialog>().Busy);
        ui.Click("manifest-close");
        ui.Click("namespace");
        ui.Focus("all-ns");
        ui.Press('l');
        Assert.True(s.Picking);
        Assert.NotNull(s.CurrentItem);
        Assert.Empty(s.LogTabs);
        Assert.Equal(0, api.Logs);
        ui.Click("back");
        ui.Click("open-log");
        ui.RunUntil(() => s.ActiveLog?.Snapshot.Value != null);
        Assert.Single(s.LogTabs);
        Assert.Equal(1, api.Logs);
        Assert.Equal(1, api.Lists);
    }

    [Fact]
    public void PinBothAttemptsKeepAcrossNavigationFreezeOnReplacementAndRevoke()
    {
        using var ui = Mount(out var s, out var api);
        ui.Click("k-Logs");
        ui.Click("previous-log");
        ui.RunUntil(() => !s.Inspecting);
        ui.Press('l');
        var prior = Assert.Single(s.LogTabs);
        Assert.True(prior.Pod!.Previous);
        Assert.Equal("prev", prior.Pod.LastRuntime);
        Assert.Equal(1, api.Logs);
        var snapshot = prior.Snapshot.Value!;
        Assert.Equal("TOKEN=hidden", snapshot.GetText(snapshot.KeyAt(0)));
        Assert.Equal("prev output", snapshot.GetText(snapshot.KeyAt(1)));
        var height = ui.FindByTestId("log-dock").Bounds.Height;
        ui.Click("log-maximize");
        Assert.True(ui.FindByTestId("log-dock").Bounds.Height > height);
        Assert.Same(snapshot, s.ActiveLog?.Snapshot.Value);
        ui.Click("log-maximize");
        Assert.Equal(height, ui.FindByTestId("log-dock").Bounds.Height);
        ui.Click("log-back");
        ui.Click("dock-current");
        ui.RunUntil(() => !s.ActiveLog!.Busy.Value);
        Assert.Equal(2, api.Logs);
        Assert.False(s.ActiveLog!.Pod!.Previous);
        ui.Click("dock-current");
        Assert.Equal(2, s.LogTabs.Length);
        Assert.Equal(2, api.Logs);
        ui.Click("nav-overview");
        ui.RunUntil(() => s.Readings.ContainsKey(ResourceType.Pods));
        ui.Click(ui.FindAll(n => n.TestIdentifier == "log-tab")[0]);
        Assert.Same(prior, s.ActiveLog);
        api.Response = State.Throttled;
        ui.Click(ui.FindAll(n => n.TestIdentifier == "dock-refresh")[0]);
        ui.RunUntil(() => !prior.Busy.Value);
        Assert.NotEmpty(prior.Error.Value);
        Assert.False(prior.Ended.Value);
        Assert.False(s.Readings[ResourceType.Pods].Expired());
        Assert.Same(snapshot, prior.Snapshot.Value);
        Assert.Equal("uid-a", api.Last!.Overview.Evidence.Source.WorkloadId);
        Assert.Equal(1, api.Lists);
        api.Response = State.Changed;
        ui.Click(ui.FindAll(n => n.TestIdentifier == "dock-refresh")[0]);
        ui.RunUntil(() => !prior.Busy.Value);
        Assert.True(prior.Ended.Value);
        Assert.True(s.Readings[ResourceType.Pods].Expired());
        Assert.Equal(1, api.Lists);
        Assert.Same(snapshot, prior.Snapshot.Value);
        Assert.Equal(4, api.Logs);
        api.Uid = "uid-b";
        api.Response = State.Ok;
        ui.Click("nav-Pod");
        ui.RunUntil(() => !s.Loading && !s.Filtering);
        Assert.Equal(2, api.Lists);
        Assert.Null(s.CurrentItem);
        ui.Click(ui.FindByText("web-0"));
        Assert.Equal(4, api.Logs);
        ui.Click("log-replacement");
        ui.RunUntil(() => !s.ActiveLog!.Busy.Value);
        Assert.True(s.ActiveLog!.Pod!.Previous);
        Assert.Equal(3, s.LogTabs.Length);
        Assert.Equal("uid-b", s.ActiveLog!.Pod!.Uid);
        Assert.Equal(5, api.Logs);
        session.Invalidate(api.Lease);
        ui.RunUntil(() => s.Browser == null);
        Assert.Empty(s.LogTabs);
        Assert.Null(prior.Snapshot.Value);
        Assert.Null(s.LogResult);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MissingAttemptExpiresAllNamespacesWithoutReadingUntilRevisit(bool parked)
    {
        using var ui = Mount(out var s, out var api);
        ui.Click("open-log");
        ui.RunUntil(() => !s.ActiveLog!.Busy.Value);
        ui.Click("namespace");
        ui.Click("all-ns");
        ui.RunUntil(() => !s.Loading && !s.Filtering);
        Assert.Equal(ResourceView.All, s.View!.Namespace);
        var all = s.Snapshot!;
        if (parked) ui.Click("nav-overview");
        api.Response = State.Missing;
        ui.Click("dock-refresh");
        ui.RunUntil(() => !s.ActiveLog!.Busy.Value);
        Assert.True(s.ActiveLog!.Ended.Value);
        Assert.False(all.IsCurrent);
        Assert.Equal(2, api.Lists);
        if (!parked) ui.Click("nav-overview");
        api.Uid = "uid-b";
        ui.Click("nav-Pod");
        ui.RunUntil(() => !s.Loading && !s.Filtering);
        Assert.Equal("uid-b", Assert.Single(s.KPage).Uid);
        Assert.Equal(3, api.Lists);
        Assert.Equal(2, api.Logs);
    }

    [Theory]
    [InlineData("Deployment", "dev", "uid-a", "current")]
    [InlineData("Pod", "other", "uid-a", "current")]
    [InlineData("Pod", "dev", "uid-b", "current")]
    [InlineData("Pod", "dev", "uid-a", "restarted")]
    public void OldLogPreservesUnrelatedParkedLists(string kind, string ns, string uid, string runtime)
    {
        using var ui = Mount(out var s, out var api);
        ui.Click("open-log");
        ui.RunUntil(() => !s.ActiveLog!.Busy.Value);
        api.Uid = uid;
        api.Runtime = runtime;
        if (ns != "dev")
        {
            ui.Click("namespace");
            s.NamespaceDraft = ns;
            ui.Click("use-ns");
        }
        else ui.Click(kind == "Pod" ? "k-refresh" : "nav-Deployment");
        ui.RunUntil(() => !s.Loading && !s.Filtering);
        var page = s.Snapshot!;
        var type = s.View!.Type;
        Assert.Equal(ns, s.ScopeName);
        ui.Click("nav-overview");
        ui.RunUntil(() => s.Readings.ContainsKey(type) && s.Readings.ContainsKey(ResourceType.Pods));
        api.Response = State.Changed;
        ui.Click("dock-refresh");
        ui.RunUntil(() => !s.ActiveLog!.Busy.Value);
        Assert.True(s.ActiveLog!.Ended.Value);
        if (kind == "Deployment")
            Assert.True(s.Readings[ResourceType.Pods].Expired());
        if (kind != "Pod" || ns != "dev") Assert.False(s.Readings[type].Expired());
        ui.Click("nav-" + kind);
        ui.RunUntil(() => !s.Loading && !s.Filtering);
        Assert.True(page.IsCurrent);
        Assert.Same(page, s.Snapshot);
        Assert.Equal(2, api.Lists);
    }

    [Fact]
    public void OldLogInvalidatesListButKeepsNewerAttemptFromDetail()
    {
        using var ui = Mount(out var s, out var api);
        ui.Click("open-log");
        ui.RunUntil(() => !s.ActiveLog!.Busy.Value);
        api.Runtime = "restarted";
        ui.Click("reread");
        ui.RunUntil(() => !s.Inspecting);
        api.Response = State.Changed;
        ui.Click("dock-refresh");
        ui.RunUntil(() => !s.ActiveLog!.Busy.Value);
        Assert.False(s.Snapshot!.IsCurrent);
        Assert.True(s.DetailResult!.IsCurrent);
        ui.Expect("log-replacement").IsVisible();
        Assert.Equal(2, api.Lists);
    }

    [Fact]
    public void DetailLogAlsoExpiresRememberedPods()
    {
        using var ui = Mount(out var s, out var api);
        ui.Click("nav-overview");
        ui.RunUntil(() => s.Readings.ContainsKey(ResourceType.Pods));
        ui.Click("nav-Pod");
        ui.RunUntil(() => !s.Loading && !s.Filtering);
        ui.Click(ui.FindByText("web-0"));
        api.Response = State.Missing;
        ui.Click("k-Logs");
        ui.Click("current-log");
        ui.RunUntil(() => !s.Inspecting);
        Assert.True(s.Readings[ResourceType.Pods].Expired());
        Assert.False(s.Snapshot!.IsCurrent);
        Assert.Equal(1, api.Lists);
    }

    [Fact]
    public void CloseWhileReadingStillObservesRevokedAuthorization()
    {
        using var ui = Mount(out var s, out var api);
        api.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ui.Click("open-log");
        ui.RunUntil(() => api.Logs == 1);
        var tab = Assert.Single(s.LogTabs);
        CloseTab(ui, ui.FindByTestId("log-tab"));
        Assert.Empty(s.LogTabs);
        api.Response = State.Unauthorized;
        api.Hold.SetResult();
        ui.RunUntil(() => s.Browser == null);
        Assert.Null(tab.Snapshot.Value);
        Assert.Equal(1, api.Logs);
    }

    [Fact]
    public void CancelDropsLateResultAndQueuedReadNeverStarts()
    {
        using var ui = Mount(out var s, out var api);
        api.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ui.Click("k-Logs");
        ui.Click("dock-current");
        ui.RunUntil(() => api.Logs == 1);
        var first = s.ActiveLog!;
        ui.Click("log-cancel");
        ui.Click("dock-previous");
        var second = s.ActiveLog!;
        Assert.True(second.Busy.Value);
        ui.Click("log-cancel");
        api.Hold.SetResult();
        ui.Click(ui.FindAll(n => n.TestIdentifier == "log-tab")[0]);
        ui.Click(ui.FindAll(n => n.TestIdentifier == "dock-refresh")[0]);
        ui.RunUntil(() => !first.Busy.Value);
        Assert.NotNull(first.Snapshot.Value);
        Assert.Null(second.Snapshot.Value);
        Assert.Equal(UiText.Words.Canceled, second.Error.Value);
        Assert.Equal(2, api.Logs);
    }

    [Fact]
    public void RedactorRequiredEvenWithShortcut()
    {
        using var ui = Mount(out var s, out var api, false);
        ui.Press('l');
        Assert.Empty(s.LogTabs);
        ui.Expect("open-log").IsAbsent();
        Assert.Equal(0, api.Logs);
    }
}
