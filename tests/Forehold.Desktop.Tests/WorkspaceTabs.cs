using System.Text.Json;
using Forehold.Application;
using Forehold.Clusters;
using Forehold.Connections;
using Forehold.Desktop.Cluster;
using Forehold.Diagnostics;
using Fuju;
using Fuju.Fluent;
using Fuju.Testing;
using Xunit;

namespace Forehold.Desktop.Tests;

public sealed partial class WorkspaceTests
{
    static Shell OpenSibling(UITest ui, Shell source, Profile? profile = null)
    {
        var here = ui.Within(source);
        if (profile != null)
        {
            ui.Click(here.FindByTestId("settings"));
            ChooseSetting(ui, UiText.Words.Connections, source);
        }
        ui.Click(here.FindByTestId(profile == null ? "workspace-open" : $"workspace-open-{profile.Id}"));
        ui.RunUntilIdle();
        var sibling = source.LiveWorkspaces.Single(s => s.IsActiveWorkspace);
        Assert.NotSame(source, sibling);
        Assert.True(source.IsMounted);
        Assert.False(source.IsEffectivelyVisible);
        Assert.True(sibling.IsEffectivelyVisible);
        Assert.Equal(profile ?? source.Target, sibling.Target);

        return sibling;
    }

    sealed class RestoreApi(SessionLease lease) : IClusterIO
    {
        public SessionLease Lease => lease;
        internal readonly TaskCompletionSource Requested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<Reply> Types = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<Reply> ReadAsync(Request request)
        {
            if (request.Operation != Operation.Discover) return Task.FromResult(new Reply { State = State.Ok });
            if (request.Version == "")
                return Task.FromResult(new Reply { State = State.Ok, GroupVersions = { "demo.test/v1" } });
            Requested.TrySetResult();
            return Types.Task;
        }

        public Task<(State, LogEntry?)> LogsAsync(PodSnapshot snapshot, bool previous) => throw new NotSupportedException();
        public Task<Reply> PreviewAsync(Reference source, int replicas) => throw new NotSupportedException();
        public Task<Reply> ConfirmAsync(string ticket, bool zero) => throw new NotSupportedException();
        public Task<Reply> ResolveAsync(Reference source, uint port) => throw new NotSupportedException();
        public Task<Reply> StartAsync(Choice choice, uint local) => throw new NotSupportedException();
        public Task<Reply> StopAsync(string ticket) => throw new NotSupportedException();
    }

    RestoreApi SeedClusterPage(Session session, SavedPage saved)
    {
        var engine = Seed();
        var profile = Profile.ForTarget(new KubeconfigTarget(), Path.Combine(directory.FullName, "fixture"), "dev");
        Files.Change(null, profile);
        var history = new PageHistory { Active = engine.Id, Pages = { [profile.Id] = saved } };
        Files.SavePages(JsonSerializer.Serialize(history, SettingsJson.Default.PageHistory));
        return new(session.Activate(profile, "server", "dev", "pin"));
    }

    static Shell BackgroundCluster(UITest ui, Shell first, RestoreApi api)
    {
        var host = ui.Find<Shell.WorkspaceHost>();
        host.Open(first, api.Lease.Profile);
        var cluster = host.Active;
        host.Active = first; // Mount the new tab in the background.
        ui.RunUntilIdle();
        // Complete the connection while the tab's initial open request is still queued.
        cluster.Review = ClusterReview.CreateDirect(api, new("dev", "fixture", "user", "demo", "server", true, true),
            "pin", _ => Task.FromResult(State.Ok));
        cluster.ActivateBrowser(ClusterBrowser.CreateDirect(api), "demo");
        ui.RunUntilIdle();
        Assert.Null(cluster.View);
        return cluster;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WorkspaceTabsRestoreBackgroundClusterPageOnActivationOrClose(bool close)
    {
        using var session = new Session();
        var saved = new SavedPage("/v1/pods", "other");
        var api = SeedClusterPage(session, saved);
        using var ui = Mount();
        var first = Ready(ui);
        Loaded(ui, first);
        var cluster = BackgroundCluster(ui, first, api);
        if (close) Assert.True(ui.Await(ui.Find<Shell.WorkspaceHost>().CloseAsync(first)));
        else Assert.True(first.ActivateWorkspace(cluster));
        ui.RunUntilIdle();
        Assert.True(cluster.IsActiveWorkspace);
        Assert.Equal(saved, PageHistory.Read(Files).Pages[api.Lease.ProfileId]);
        Assert.Equal(ResourceType.Pods, cluster.View!.Type);
        Assert.Equal(saved.Scope, cluster.View.Namespace);
    }

    [Theory]
    [InlineData("inactive")]
    [InlineData("reactivated")]
    [InlineData("saving")]
    [InlineData("settings")]
    [InlineData("commands")]
    [InlineData("discovery")]
    [InlineData("missing")]
    public void WorkspaceTabsDeferClusterRestoreDuringDiscovery(string interruption)
    {
        using var session = new Session();
        var saved = new SavedPage(interruption == "missing" ? "demo.test/v1/removed" : "demo.test/v1/widgets", "other");
        var api = SeedClusterPage(session, saved);
        using var ui = Mount();
        var first = Ready(ui);
        Loaded(ui, first);
        var cluster = BackgroundCluster(ui, first, api);
        Assert.True(first.ActivateWorkspace(cluster));
        ui.RunUntil(() => api.Requested.Task.IsCompleted);
        switch (interruption)
        {
            case "inactive": Assert.True(cluster.ActivateWorkspace(first)); break;
            case "reactivated":
                Assert.True(cluster.ActivateWorkspace(first));
                ui.RunUntilIdle();
                Assert.True(first.ActivateWorkspace(cluster));
                break;
            case "saving": cluster.Saving = true; break;
            case "missing":
            case "settings": ui.Click(ui.Within(cluster).FindByTestId("settings")); break;
            case "commands": ui.PressShortcut('k'); break;
            case "discovery": ui.Click(ui.Within(cluster).FindByTestId("api-groups")); break;
        }
        ui.RunUntilIdle();
        var screen = interruption switch
        {
            "settings" or "missing" => Surface.Settings,
            "commands" => Surface.Commands,
            _ => Surface.Workspace
        };
        Assert.Equal(saved, PageHistory.Read(Files).Pages[api.Lease.ProfileId]);
        api.Types.SetResult(new Reply { State = State.Ok, Resources = {
            new Forehold.Clusters.Resource { Name = "widgets", Kind = "Widget", Namespaced = true } } });
        ui.RunUntil(() => Shell.FindEntry(cluster.SidebarRows, "nav-api-demo.test/v1/widgets") != null);
        ui.RunUntilIdle();
        Assert.Equal(screen, cluster.Screen);
        Assert.Equal(interruption == "discovery", cluster.Discovering);
        if (interruption != "reactivated") Assert.Null(cluster.View);
        Assert.Equal(saved, PageHistory.Read(Files).Pages[api.Lease.ProfileId]);

        if (!cluster.IsActiveWorkspace) Assert.True(first.ActivateWorkspace(cluster));
        cluster.Saving = false;
        if (cluster.Discovering) ui.Click(ui.Within(cluster).FindByTestId("api-back"));
        if (screen != Surface.Workspace) ui.Press(Key.Escape);
        if (interruption == "missing")
        {
            ui.RunUntil(() => cluster.Readings.ContainsKey(ResourceType.Pods));
            Assert.Null(cluster.View);
            Assert.Equal(new SavedPage("", saved.Scope), PageHistory.Read(Files).Pages[api.Lease.ProfileId]);
            return;
        }
        ui.RunUntil(() => cluster.View != null);
        Assert.Equal("widgets", cluster.View!.Type.Resource);
        Assert.Equal(saved.Scope, cluster.View.Namespace);
        Assert.Equal(saved, PageHistory.Read(Files).Pages[api.Lease.ProfileId]);
    }

    [Fact]
    public void WorkspaceTabsPaletteOpensExactPortOwnerAndRejectsClosedResult()
    {
        Seed("lab");
        using var ui = Mount();
        var first = Ready(ui);
        ViewContainers(ui, first);
        Loaded(ui, first);
        var lease = first.Engine!.Lease;
        var match = first.Page.Single(r => r.Cells[0] == "api-00002");
        ui.PressShortcut('f');
        var focus = AppWindow.Of(first).FocusedNode;
        Assert.NotNull(focus);
        var second = OpenSibling(ui, first);
        Loaded(ui, second);
        Assert.Empty(first.SearchPeers());
        var hidden = ui.Within(first);
        Assert.False(hidden.FindByTestId("refresh").IsEffectivelyEnabled);
        Assert.True(hidden.FindByTestId("refresh").InvokeClick());
        Assert.True(hidden.FindByTestId("session-details").InvokeClick());
        ui.Expect("connection-dialog").IsAbsent();
        Assert.True(hidden.FindByTestId("commands").InvokeClick());
        ui.RunUntilIdle();
        Assert.Equal(Surface.Workspace, first.Screen);
        Assert.Same(lease, first.Engine!.Lease);
        Assert.False(first.Loading);
        Assert.Equal(6, calls.Count);

        var here = ui.Within(second);
        ViewContainers(ui, second);
        Loaded(ui, second);
        var other = second.Engine!.Lease;
        Assert.NotEqual(lease.Generation, other.Generation);
        var selected = second.Page.Single(r => r.Cells[0] == "api-00001");
        ui.Click(here.FindByText(selected.Cells[0]));
        Assert.Same(selected, second.Selected);
        var reads = calls.Count;
        void SearchPort()
        {
            ui.PressShortcut('k');
            ui.Type("command-query", "host:8082/tcp");
            ui.RunUntil(() => ui.FindAll(n => n.TestIdentifier == "cached-1").Count > 0);
            ui.RunUntilIdle();
            Assert.NotEmpty(ui.FindAllContainingText("#1 lab"));
            Assert.NotEmpty(ui.FindAllContainingText("#2 lab"));
        }

        SearchPort();
        ui.Press(Key.Enter);
        ui.RunUntilIdle();
        Assert.True(first.IsActiveWorkspace);
        Assert.Same(focus, AppWindow.Of(first).FocusedNode);
        Assert.Same(match, first.Selected);
        Assert.Same(selected, second.Selected);
        Assert.Same(lease, first.Engine!.Lease);
        lease.ThrowIfExpired();

        ui.Press(Key.PageDown, KeyModifiers.Control);
        ui.RunUntilIdle();
        Assert.True(second.IsActiveWorkspace);
        SearchPort();
        CloseTab(ui, ui.Within(second).FindByTestId("workspace-1"));
        ui.RunUntil(() => !first.IsMounted);
        ui.RunUntilIdle();
        Assert.True(lease.Lifetime.IsCancellationRequested);
        ui.Click("cached-0");
        ui.Expect("cached-0").IsAbsent();
        Assert.NotEmpty(ui.FindAllContainingText(Expected("expired or unavailable", "已过期或不可用")));
        Assert.Equal(Surface.Commands, second.Screen);
        Assert.Same(selected, second.Selected);
        Assert.Same(other, second.Engine!.Lease);
        other.ThrowIfExpired();
        Assert.Equal(reads, calls.Count);
    }

    [Fact]
    public void WorkspaceTabsKeepDelayedNodeReadsWithOwnerAndPreserveBothLeasesOnRename()
    {
        if (OperatingSystem.IsWindows()) return;
        var node = Profile.ForTarget(new SocketTarget(SocketKind.Containerd), "/fixture/containerd.sock",
            label: "node", preferredNamespace: "blue");
        Files.Change(null, node);
        var remote = Profile.ForTarget(new DockerSshTarget("fixture", "dev", 22), label: "remote");
        Files.Change(null, remote);
        using var ui = Mount();
        var first = Ready(ui);
        var slow = new TaskCompletionSource<(int, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        int reads = 0;
        void Authorize(Shell owner, bool delayed)
        {
            owner.NativeCliFixture = (_, _, _, _) =>
            {
                Interlocked.Increment(ref reads);
                return delayed ? slow.Task : Task.FromResult((0, ""));
            };
            var here = ui.Within(owner);
            ui.Click(here.FindByTestId("native-nerdctl"));
            ui.Type(here.FindByTestId("native-tool"), "/fixture/nerdctl");
            ui.Click(here.FindByTestId("native-review"));
            ui.Click(here.FindByTestId("native-authorize"));
        }
        Authorize(first, true);
        ui.RunUntil(() => Volatile.Read(ref reads) == 1);
        var lease = first.NativeLease!;
        var second = OpenSibling(ui, first);
        Assert.Null(second.NativeLease);
        Authorize(second, false);
        ui.RunUntil(() => second.NativeConnected);
        var other = second.NativeLease!;
        var snapshot = second.NativeData;
        Assert.NotEqual(lease.Generation, other.Generation);
        slow.SetResult((0, ""));
        ui.RunUntil(() => first.NativeConnected);
        Assert.Same(snapshot, second.NativeData);
        Assert.NotSame(snapshot, first.NativeData);
        Assert.False(ui.Within(first).FindByTestId("target").IsEffectivelyVisible);
        Assert.True(ui.Within(second).FindByTestId("target").IsEffectivelyVisible);
        // Replay a delayed command from a now-hidden button.
        var original = first.NativeData;
        Assert.True(ui.Within(first).FindByTestId("native-refresh").InvokeClick());
        ui.RunUntilIdle();
        Assert.Same(original, first.NativeData);
        Assert.True(second.ActivateWorkspace(first));
        ui.RunUntilIdle();
        Assert.True(first.ActivateWorkspace(second));
        ui.RunUntilIdle();
        ui.Click(ui.Within(second).FindByTestId("native-edit"));
        ui.Fill("native-label", "renamed");
        first.Dispatching = true;
        ui.Click("native-save");
        ui.RunUntilIdle();
        ui.RunUntil(() => !second.Saving);
        first.Dispatching = false;
        Assert.Same(lease, first.NativeLease);
        Assert.Same(other, second.NativeLease);
        Assert.False(lease.Lifetime.IsCancellationRequested);
        Assert.False(other.Lifetime.IsCancellationRequested);
        Assert.Equal(node.Id, first.Target!.Id);
        Assert.Equal("blue", second.Target!.PreferredNamespace);
        Assert.Equal("renamed", second.Target.Label);
        Assert.Equal(second.Target, first.Target);
        Assert.Contains(remote, first.Environments);
        Assert.Equal(Files.Load(), second.Environments);
        Assert.Equal(2, reads);
        Assert.Empty(calls);
    }

    [Fact]
    public void WorkspaceTabsShareClusterAvatarAndAliasWithoutChangingOtherOwners()
    {
        var engine = Seed("retained");
        var cluster = Profile.ForTarget(new KubeconfigTarget(), Path.Combine(directory.FullName, "never-open"),
            "west", preferredNamespace: "blue");
        Files.Change(null, cluster);
        var node = Profile.ForTarget(new SocketTarget(SocketKind.Node), Path.Combine(directory.FullName, "unused"));
        Files.Change(null, node);
        using var ui = Mount();
        var first = Ready(ui);
        ViewContainers(ui, first);
        Loaded(ui, first);
        var lease = first.Engine!.Lease;
        var count = calls.Count;
        var second = OpenSibling(ui, first, cluster);
        var third = OpenSibling(ui, second);
        ui.Click(ui.Within(third).FindByTestId("manage"));
        ui.Type("cluster-name", "lab west");
        ui.Click("mode-Icon");
        ui.Click("choose-Cloud");
        ui.Click("save");
        ui.RunUntil(() => !third.Saving);
        Assert.True(second.IsMounted && third.IsMounted);
        ui.RunUntilIdle();
        var saved = Files;
        var alias = saved.Load().Single(p => p.Id == cluster.Id);
        Assert.Equal("lab west", alias.Label);
        Assert.Equal(cluster.PreferredNamespace, alias.PreferredNamespace);
        Assert.Equal(AvatarIcon.Cloud, saved.AvatarFor(cluster.Id).Icon);
        Assert.Equal(engine, first.Target);
        Assert.Contains(node, first.Environments);
        Assert.Contains(alias, first.Environments);
        Assert.Equal(alias, second.Target);
        Assert.Equal(alias, third.Target);
        Assert.NotEmpty(ui.FindAll(n => n.TestIdentifier == "avatar-Cloud"));
        ui.Click(ui.Within(third).FindByTestId("workspace-2"));
        ui.RunUntilIdle();
        var reopened = first.LiveWorkspaces.Single(s => s.IsActiveWorkspace);
        Assert.Equal(alias, reopened.Target);
        Assert.Null(reopened.Browser);
        Assert.Null(reopened.Review);
        Assert.Same(lease, first.Engine!.Lease);
        Assert.False(lease.Lifetime.IsCancellationRequested);
        Assert.Equal(count, calls.Count);
    }

    [Fact]
    public void WorkspaceTabsCloseFromOutsideFujuRetiresOnlyRequestedOwner()
    {
        Seed();
        using var ui = Mount();
        var first = Ready(ui);
        ViewContainers(ui, first);
        Loaded(ui, first);
        var lease = first.Engine!.Lease;
        var active = OpenSibling(ui, first);
        Loaded(ui, active);
        var host = ui.Find<Shell.WorkspaceHost>();
        var count = calls.Count;
        first.Dispatching = true;
        Assert.False(ui.Await(Task.Run(() => host.CloseAsync(first))));
        Assert.False(lease.Lifetime.IsCancellationRequested);
        first.Dispatching = false;
        var previous = SynchronizationContext.Current;
        Task<bool> close;
        try
        {
            SynchronizationContext.SetSynchronizationContext(null);
            close = host.CloseAsync(first);
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
        Assert.True(ui.Await(close));
        ui.RunUntilIdle();
        Assert.False(first.IsMounted);
        Assert.True(lease.Lifetime.IsCancellationRequested);
        Assert.True(active.IsActiveWorkspace);
        Assert.False(ui.Await(Task.Run(() => host.CloseAsync(first))));
        Assert.Equal(count, calls.Count);
    }

    [Fact]
    public void WorkspaceTabsContextMenuUsesLoadedCatalogAndFailedSaveKeepsBothLeases()
    {
        var p = Seed();
        using var ui = Mount();
        var first = Ready(ui);
        ViewContainers(ui, first);
        Loaded(ui, first);
        var lease = first.Engine!.Lease;
        var count = calls.Count;
        File.Delete(Path.Combine(directory.FullName, "profiles.json"));
        ui.RightClick($"profile-{p.Id}");
        ui.RunAnimations();
        ui.Click(ui.FindByText(Expected("Open separately", "在独立工作区打开")));
        ui.RunAnimations();
        var second = first.LiveWorkspaces.Single(s => s.IsActiveWorkspace);
        Assert.NotSame(first, second);
        Assert.Same(first.Environments, second.Environments);
        Loaded(ui, second);
        Assert.Equal(count + 3, calls.Count);
        var other = second.Engine!.Lease;
        Assert.NotEqual(lease.Generation, other.Generation);
        count = calls.Count;
        ui.Click(ui.Within(second).FindByTestId("manage"));
        ui.Fill("name", "new name");
        ui.Click("save");
        ui.RunUntil(() => !second.Saving);
        Assert.NotEmpty(second.FormError);
        Assert.False(lease.Lifetime.IsCancellationRequested);
        Assert.False(other.Lifetime.IsCancellationRequested);
        Assert.Equal(2, second.LiveWorkspaces.Count);
        Assert.True(ui.Await(AppWindow.Of(second).Close()));
        Assert.True(lease.Lifetime.IsCancellationRequested);
        Assert.True(other.Lifetime.IsCancellationRequested);
        Assert.Equal(count, calls.Count);
    }

    [Fact]
    public void WorkspaceTabsPreserveOwnersHistoryLogsAndFocusWithoutReads()
    {
        Seed();
        var profile = Seed("second");
        using var ui = Mount();
        var first = Ready(ui);
        ViewContainers(ui, first);
        Loaded(ui, first);
        var lease = first.Engine!.Lease;
        ChooseSection(ui, Section.Overview);
        ChooseSection(ui, Section.Containers);
        Loaded(ui, first);
        ui.Click(ui.FindByText(first.Page.First(r => r.Container != null).Cells[0]));
        ui.Press('l');
        ui.RunUntil(() => first.ActiveLog?.Snapshot.Value != null);
        var log = first.ActiveLog!;
        var pane = ui.FindByTestId("log-dock");
        var count = calls.Count;
        var second = OpenSibling(ui, first);
        var here = ui.Within(second);
        ui.Click(here.FindByTestId($"profile-{profile.Id}"));
        ViewContainers(ui, second);
        Loaded(ui, second);
        var other = second.Engine!.Lease;
        Assert.NotEqual(lease.Generation, other.Generation);
        Assert.Equal(profile, other.Profile);
        Assert.Empty(second.LogTabs);
        ui.Click(here.FindByTestId("dock"));
        ui.RunUntil(() => second.Activities.Length == 0);
        here.FindByTestId("tasks-empty");
        ui.PressShortcut('f');
        var focus = AppWindow.Of(second).FocusedNode;
        Assert.NotNull(focus);
        count = calls.Count;
        var tabs = Assert.IsType<KeyedTabViewNode<Shell, Shell>>(here.FindByTestId("workspace-tabs"));
        var selectedHeader = tabs.Headers[1];
        ui.Type("api-00001");
        Loaded(ui, second);
        Assert.Single(second.Page, r => r.Container != null);
        ui.Press(Key.PageUp, KeyModifiers.Control);
        ui.RunUntilIdle();
        Assert.True(first.IsActiveWorkspace);
        Assert.Same(pane, ui.Within(first).FindByTestId("log-dock"));
        Assert.Same(log, first.ActiveLog);
        Assert.Same(lease, first.Engine!.Lease);
        Assert.Equal(3, first.Position);
        Assert.False(second.ActivateWorkspace(second));
        ui.PressShortcut('k');
        Assert.Equal(Surface.Commands, first.Screen);
        Assert.Equal(Surface.Workspace, second.Screen);
        Assert.False(pane.IsEffectivelyVisible);
        ui.Press(Key.Escape);
        Assert.Same(pane, ui.Within(first).FindByTestId("log-dock"));
        Assert.True(pane.IsEffectivelyVisible);
        ui.Click(ui.Within(first).FindByTestId("workspace-2"));
        ui.RunUntilIdle();
        Assert.Same(focus, AppWindow.Of(second).FocusedNode);
        Assert.Same(tabs, here.FindByTestId("workspace-tabs"));
        Assert.Same(selectedHeader, tabs.Headers[tabs.SelectedIndex]);
        Assert.True(ui.Focus(selectedHeader));
        ui.Press(Key.ArrowLeft, KeyModifiers.Alt | KeyModifiers.Shift);
        ui.RunAnimations();
        Assert.Same(second, second.LiveWorkspaces[0]);
        Assert.Same(selectedHeader, tabs.Headers[0]);
        Assert.Same(pane, ui.Within(first).FindByTestId("log-dock"));
        Assert.Equal("api-00001", second.Query);
        Assert.Equal(count, calls.Count);
        CloseTab(ui, ui.Within(second).FindByTestId("workspace-1"));
        ui.RunUntil(() => !first.IsMounted);
        Assert.Null(log.Snapshot.Value);
        Assert.True(lease.Lifetime.IsCancellationRequested);
        Assert.False(other.Lifetime.IsCancellationRequested);
        Assert.False(second.ActivateWorkspace(first));
        Assert.Same(second, Assert.Single(second.LiveWorkspaces));
        ui.Expect("workspace-tabs").IsAbsent();
        RetireOnlyWorkspace(ui);
        ui.RunUntil(() => !second.IsMounted);
        Assert.True(other.Lifetime.IsCancellationRequested);
        var fresh = ui.Find<Shell>();
        Assert.Null(fresh.Target);
        Assert.Equal(2, fresh.Environments.Length);
        Assert.Equal(count, calls.Count);
    }

    [Fact]
    public void WorkspaceTabsShareSettingsAndRetireOnlyChangedProfiles()
    {
        var profile = Seed("first");
        var alternate = Seed("other");
        try
        {
            using var ui = Mount();
            var first = Ready(ui);
            ViewContainers(ui, first);
            Loaded(ui, first);
            var lease = first.Engine!.Lease;
            var other = OpenSibling(ui, first, alternate);
            ViewContainers(ui, other);
            Loaded(ui, other);
            var retained = other.Engine!.Lease;
            var third = OpenSibling(ui, other);
            Loaded(ui, third);
            var count = calls.Count;
            ui.Click(ui.Within(third).FindByTestId("settings"));
            var choice = Language == "zh-CN" ? LanguageChoice.English : LanguageChoice.Chinese;
            Pick(ui, third, "language", (int)choice);
            Assert.All(third.LiveWorkspaces, s => Assert.Equal(choice, s.Options.Language));
            Assert.Equal(Language == "zh-CN" ? "en" : "zh-Hans", UiLocale.At(ui.Within(other).FindByTestId("filter")).Language);
            ChooseSetting(ui, UiText.Words.Connections, third);
            ui.Click(ui.Within(third).FindByTestId($"edit-{profile.Id}"));
            ui.Fill("name", "renamed");
            ui.Click("save");
            ui.RunUntil(() => !third.Saving);
            Assert.False(lease.Lifetime.IsCancellationRequested);
            Assert.Same(lease, first.Engine!.Lease);
            Assert.Same(retained, other.Engine!.Lease);
            Assert.Equal("renamed", other.Environments.Single(p => p.Id == profile.Id).Label);
            Assert.Equal(alternate, third.Target);
            ui.Click(ui.Within(third).FindByTestId("settings"));
            ui.Click(ui.Within(third).FindByTestId($"remove-{alternate.Id}"));
            ui.Click("confirm-remove");
            ui.RunUntil(() => !third.Saving && !other.IsMounted);
            Assert.True(retained.Lifetime.IsCancellationRequested);
            Assert.False(third.IsMounted);
            Assert.Equal("renamed", Assert.Single(first.Environments).Label);
            Assert.Equal(count, calls.Count);
        }
        finally { ResetLanguage(); }
    }

    [Theory]
    [InlineData("/_ping")]
    [InlineData("/containers/json")]
    public void WorkspaceTabsBoundAndCancelOnlyOnRetirement(string pending)
    {
        Seed();
        using var handler = new PendingApi(pending);
        using var ui = Mount(handler: () => handler);
        var first = Ready(ui);
        ui.RunUntil(() => (first.Loading || first.Connecting) && handler.Sent.IsSet);
        var active = first;
        for (int i = 1; i < 6; i++) active = OpenSibling(ui, active);
        Assert.False(ui.Within(active).FindByTestId("workspace-open").IsEffectivelyEnabled);
        Assert.Equal(6, active.LiveWorkspaces.Count);
        Assert.False(handler.Canceled.IsSet);
        active.Dispatching = true;
        Assert.False(active.ActivateWorkspace(first));
        Assert.False(ui.Await(AppWindow.Of(first).Close()));
        Assert.False(handler.Canceled.IsSet);
        active.Dispatching = false;
        Assert.True(active.ActivateWorkspace(first));
        ui.RunUntilIdle();
        CloseTab(ui, ui.Within(first).FindByTestId("workspace-1"));
        ui.RunUntil(() => !first.IsMounted && handler.Canceled.IsSet);
        Assert.Equal(5, active.LiveWorkspaces.Count);
        Assert.True(ui.Await(AppWindow.Of(active).Close()));
    }
}
