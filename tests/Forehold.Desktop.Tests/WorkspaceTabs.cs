using Forehold.Connections;
using Fuju;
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
            ui.Click(here.FindByTestId("settings-Connections"));
        }
        ui.Click(here.FindByTestId(profile == null ? "workspace-open" : $"workspace-open-{profile.Id}"));
        ui.RunUntilIdle();
        var sibling = source.LiveWorkspaces.Single(s => s.IsActiveWorkspace);
        Assert.NotSame(source, sibling);
        Assert.True(source.IsMounted);
        Assert.False(source.IsEffectivelyVisible);
        Assert.True(sibling.IsEffectivelyVisible);
        Assert.Equal(profile ?? source.Target, sibling.Target);
        Assert.Null(sibling.Engine);
        Assert.Null(sibling.Browser);
        return sibling;
    }

    [Fact]
    public void WorkspaceTabsPaletteOpensExactPortOwnerAndRejectsClosedResult()
    {
        Seed("lab");
        using var ui = Mount();
        var first = Ready(ui);
        ui.Click("connect");
        Loaded(ui, first);
        var lease = first.Engine!.Lease;
        var match = first.Page.Single(r => r.Cells[0] == "api-00002");
        ui.PressShortcut('f');
        var focus = AppWindow.Of(first).FocusedNode;
        Assert.NotNull(focus);
        var second = OpenSibling(ui, first);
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
        Assert.Equal(3, calls.Count);

        var here = ui.Within(second);
        ui.Click(here.FindByTestId("connect"));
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
        ui.Click("workspace-close-1");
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
            "west", production: true, preferredNamespace: "blue");
        Files.Change(null, cluster);
        var node = Profile.ForTarget(new SocketTarget(SocketKind.Node), Path.Combine(directory.FullName, "unused"));
        Files.Change(null, node);
        using var ui = Mount();
        var first = Ready(ui);
        ui.Click("connect");
        Loaded(ui, first);
        var lease = first.Engine!.Lease;
        var count = calls.Count;
        var second = OpenSibling(ui, first, cluster);
        var third = OpenSibling(ui, second);
        Assert.NotEmpty(ui.FindAllContainingText(UiText.Words.ProductionPrefix));
        Assert.NotEmpty(ui.FindAllContainingText(UiText.Words.Production));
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
        Assert.True(alias.Production);
        Assert.Equal(cluster.PreferredNamespace, alias.PreferredNamespace);
        Assert.Equal(AvatarIcon.Cloud, saved.AvatarFor(cluster.Id).Icon);
        Assert.Equal(engine, first.Target);
        Assert.Contains(node, first.Environments);
        Assert.Contains(alias, first.Environments);
        Assert.Equal(alias, second.Target);
        Assert.Equal(alias, third.Target);
        Assert.NotEmpty(ui.FindAll(n => n.TestIdentifier == "avatar-Cloud"));
        ui.Click("workspace-2");
        ui.RunUntilIdle();
        var reopened = first.LiveWorkspaces.Single(s => s.IsActiveWorkspace);
        Assert.Equal(alias, reopened.Target);
        Assert.Null(reopened.Browser);
        Assert.Null(reopened.Review);
        Assert.NotEmpty(ui.FindAllContainingText(UiText.Words.ProductionPrefix));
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
        ui.Click("connect");
        Loaded(ui, first);
        var lease = first.Engine!.Lease;
        var active = OpenSibling(ui, first);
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
        ui.Click("connect");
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
        Assert.Equal(count, calls.Count);
        ui.Click("connect");
        Loaded(ui, second);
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
        ui.Click("connect");
        Loaded(ui, first);
        var lease = first.Engine!.Lease;
        ui.Click("nav-Overview");
        ui.Click("nav-Containers");
        Loaded(ui, first);
        ui.Click(ui.FindByText(first.Page[0].Cells[0]));
        ui.Press('l');
        ui.RunUntil(() => first.ActiveLog?.Snapshot.Value != null);
        var log = first.ActiveLog!;
        var pane = ui.FindByTestId("log-dock");
        var count = calls.Count;
        var second = OpenSibling(ui, first);
        var here = ui.Within(second);
        ui.Click(here.FindByTestId($"profile-{profile.Id}"));
        Assert.Equal(count, calls.Count);
        ui.Click(here.FindByTestId("connect"));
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
        ui.Type("api-00001");
        Loaded(ui, second);
        Assert.Single(second.Page);
        ui.Press(Key.PageUp, KeyModifiers.Control);
        ui.RunUntilIdle();
        Assert.True(first.IsActiveWorkspace);
        Assert.Same(pane, ui.Within(first).FindByTestId("log-dock"));
        Assert.Same(log, first.ActiveLog);
        Assert.Same(lease, first.Engine!.Lease);
        Assert.Equal(2, first.Position);
        Assert.False(second.ActivateWorkspace(second));
        ui.PressShortcut('k');
        Assert.Equal(Surface.Commands, first.Screen);
        Assert.Equal(Surface.Workspace, second.Screen);
        ui.Press(Key.Escape);
        ui.Click("workspace-2");
        ui.RunUntilIdle();
        Assert.Same(focus, AppWindow.Of(second).FocusedNode);
        Assert.Equal("api-00001", second.Query);
        Assert.Equal(count, calls.Count);
        ui.Click("workspace-close-1");
        ui.RunUntil(() => !first.IsMounted);
        Assert.Null(log.Snapshot.Value);
        Assert.True(lease.Lifetime.IsCancellationRequested);
        Assert.False(other.Lifetime.IsCancellationRequested);
        Assert.False(second.ActivateWorkspace(first));
        Assert.Same(second, Assert.Single(second.LiveWorkspaces));
        ui.Click("workspace-close-2");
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
            ui.Click("connect");
            Loaded(ui, first);
            var lease = first.Engine!.Lease;
            var other = OpenSibling(ui, first, alternate);
            ui.Click(ui.Within(other).FindByTestId("connect"));
            Loaded(ui, other);
            var retained = other.Engine!.Lease;
            var third = OpenSibling(ui, other);
            var count = calls.Count;
            ui.Click(ui.Within(third).FindByTestId("settings"));
            var choice = Language == "zh-CN" ? LanguageChoice.English : LanguageChoice.Chinese;
            Pick(ui, third, "language", (int)choice);
            Assert.All(third.LiveWorkspaces, s => Assert.Equal(choice, s.Options.Language));
            Assert.Equal(Language == "zh-CN" ? "en" : "zh-Hans", UiLocale.At(ui.Within(other).FindByTestId("filter")).Language);
            ui.Click(ui.Within(third).FindByTestId("settings-Connections"));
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
        ui.Click("connect");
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
        ui.Click("workspace-close-1");
        ui.RunUntil(() => !first.IsMounted && handler.Canceled.IsSet);
        Assert.Equal(5, active.LiveWorkspaces.Count);
        Assert.True(ui.Await(AppWindow.Of(active).Close()));
    }
}
