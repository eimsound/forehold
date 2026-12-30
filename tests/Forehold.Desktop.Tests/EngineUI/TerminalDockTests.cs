using Fuju;
using Fuju.Terminal;
using Fuju.Testing;
using Xunit;

namespace Forehold.Desktop.Tests.EngineUI;

public sealed partial class EngineUiTests
{
    static void PreviewShell(UITest ui, SocketFixture server, bool bash = false)
    {
        WaitFor(ui, "terminal-preview");
        Assert.Empty(server.Writes);
        Assert.NotEmpty(ui.FindAllContainingText(SocketFixture.Id));
        Assert.NotEmpty(ui.FindAllContainingText("local-fixture"));
        if (bash)
        {
            ui.Click("terminal-bash");
            ui.Click("terminal-paste");
        }
        ui.Click("terminal-preview");
        WaitFor(ui, "terminal-ready");
        Assert.Empty(server.Writes);
    }

    static void ConfirmShell(UITest ui)
    {
        ui.Click(ui.FindByText(Expected("Run", "运行")));
        // The connecting spinner runs until the transport answers.
        ui.RunUntilIdle();
    }

    static void ConfirmReviewedStreams(UITest ui, Shell shell, SocketFixture server, string target, bool capture = false)
    {
        var reader = shell.Engine!;
        var fingerprint = reader.OperationFingerprint();
        var attempt = $"{SocketFixture.Id}/{server.StartedAt}";
        ui.RunUntil(() => shell.ActiveLog is { } tab && !tab.Busy.Value);
        ui.Click("log-live");
        ui.RunUntil(() => shell.ActiveLog?.Live.Value?.View.Count == 1);
        ui.RunAnimations();
        var view = shell.ActiveLog!.Live.Value!.View;
        Assert.Contains("ready", view.GetText(view.KeyAt(0)));
        Assert.Equal($"GET {target}/logs?stdout=true&stderr=true&follow=true&tail=0",
            Assert.Single(server.Requests, r => r.Contains("follow=true")));

        ui.Click("open-terminal");
        if (capture) { WaitFor(ui, "terminal-preview"); Capture(ui, "transport-terminal"); }
        PreviewShell(ui, server);
        if (capture) Capture(ui, "transport-shell");
        Assert.NotEmpty(ui.FindAllContainingText(fingerprint));
        Assert.NotEmpty(ui.FindAllContainingText(attempt));
        ConfirmShell(ui);
        ui.RunUntil(() => ui.FindAll<TerminalNode>().Count == 1);
        Assert.Equal($"POST {target}/exec", Assert.Single(server.Writes, r => r.EndsWith("/exec")));
        Assert.Contains("fixture output", ui.Await(ui.Find<TerminalNode>().Session.ReadAsync()));
        Assert.Same(reader, shell.Engine);
        Assert.True(reader.Lease.ReadOnly);
        ui.Click("logs-close");
        ui.RunUntil(() => server.TerminalClosed && server.FollowClosed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DirectTerminalReportsFailedPreview(bool exec)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var server = Seed();
        using var ui = Mount(out var shell);
        Connect(ui, shell);
        shell.Options = shell.Options with { ConfirmChanges = false };
        ui.Click("open-terminal");
        WaitFor(ui, "terminal-argv");
        if (exec) ui.Click("terminal-exec");
        server.State = "exited";
        ConfirmShell(ui);
        ui.RunUntil(() => shell.Notice.Length > 0);
        Assert.Contains(Expected("Unable to verify", "无法核实"), shell.Notice);
        Assert.Empty(shell.LogTabs);
        Assert.Empty(server.Writes);
    }

    [Fact]
    public void LiveMetadataUpdatesTerminalReviewAndDockTooltips()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var server = Seed();
        using var ui = Mount(out var shell);
        Connect(ui, shell);
        var lease = shell.Engine!.Lease;
        var p = lease.Profile;
        ui.Click("open-terminal");
        WaitFor(ui, "terminal-preview");
        shell.Target = new(p.Id, p.LocalPath, p.Context, p.Target, "renamed");
        ui.RunUntilIdle();
        Assert.NotEmpty(ui.FindAllContainingText($"renamed · Docker · {p.Id}"));
        ui.Click("terminal-preview");
        WaitFor(ui, "terminal-ready");
        ConfirmShell(ui);
        ui.RunUntil(() => ui.FindAll<TerminalNode>().Count == 1);
        shell.Target = new(p.Id, p.LocalPath, p.Context, p.Target, "updated");
        ui.RunUntilIdle();
        ui.Hover("log-tab");
        ui.AdvanceTime(TimeSpan.FromSeconds(1));
        ui.RunAnimations();
        ui.RunUntil(() => ui.FindAllContainingText($"updated · Docker · {p.Id}").Count > 0);
        ui.Click("logs-close");
        ui.RunUntil(() => server.TerminalClosed);
        ui.Click("open-log");
        ui.RunUntil(() => shell.ActiveLog?.Snapshot.Value != null);
        ui.Hover("log-tab");
        ui.AdvanceTime(TimeSpan.FromSeconds(1));
        ui.RunAnimations();
        ui.RunUntil(() => ui.FindAllContainingText($"updated · {shell.ActiveLog!.Title}").Count > 0);
        Assert.Same(lease, shell.Engine.Lease);
    }

    [Fact]
    public void DirectTerminalReturnsToVerifiedTabAfterInventoryRefresh()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var server = Seed();
        using var ui = Mount(out var shell);
        Connect(ui, shell);
        shell.Options = shell.Options with { ConfirmChanges = false };
        ui.Click("open-terminal");
        WaitFor(ui, "terminal-argv");
        ConfirmShell(ui);
        ui.RunUntil(() => ui.FindAll<TerminalNode>().Count == 1);
        var tab = Assert.Single(shell.LogTabs);
        ui.Click("log-collapse");
        ui.Click("refresh");
        ui.RunUntil(() => !shell.Loading && !shell.Filtering);
        ui.Click(ui.FindByText("api-gateway"));
        ui.Click("open-terminal");
        ui.RunUntil(() => ui.FindAllContainingText(Expected("Return to the existing terminal", "返回已打开的终端")).Count > 0);
        ui.RunAnimations();
        ConfirmShell(ui);
        ui.RunUntil(() => ui.FindAll<TerminalNode>().Count == 1);
        Assert.Same(tab, shell.ActiveLog);
        Assert.Single(shell.LogTabs);
        Assert.Single(server.Writes, r => r.EndsWith("/exec"));
        ui.Click("logs-close");
        ui.RunUntil(() => server.TerminalClosed);
    }

    [Fact]
    public void TerminalReviewRequiresActiveWorkspaceAndUnmodifiedShortcut()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var server = Seed();
        using var ui = Mount(out var first);
        Connect(ui, first);
        var selected = first.Selected;
        int reads = server.Requests.Count;
        foreach (var modifier in new[] { KeyModifiers.Shift, KeyModifiers.Control, KeyModifiers.Alt, KeyModifiers.Meta })
        {
            ui.Press('s', modifier);
            ui.Press('l', modifier);
        }
        ui.Click("workspace-open");
        ui.RunUntilIdle();
        var second = first.LiveWorkspaces.Single(s => s.IsActiveWorkspace);
        Assert.NotSame(first, second);
        var hidden = ui.Within(first).FindByTestId("open-terminal");
        Assert.False(hidden.IsEffectivelyEnabled);
        Assert.True(hidden.InvokeClick());
        ui.Press('s');
        ui.Press('l');
        ui.RunUntilIdle();
        ui.Expect("terminal-status").IsAbsent();
        ui.Expect("terminal-preview").IsAbsent();
        Assert.Empty(first.LogTabs);
        Assert.Empty(second.LogTabs);
        ui.RunUntil(() => !second.Connecting && !second.Loading);
        Assert.Equal(reads + 3, server.Requests.Count);

        Assert.True(second.ActivateWorkspace(first));
        ui.RunUntilIdle();
        Assert.Same(selected, first.Selected);
        ui.Press('s');
        PreviewShell(ui, server);
        Assert.True(first.ActivateWorkspace(second));
        ui.RunUntilIdle();
        ConfirmShell(ui);
        Assert.Empty(first.LogTabs);
        Assert.Empty(second.LogTabs);
        Assert.True(ui.Await(second.CloseAsync()));
        Assert.Empty(server.Writes);
    }

    [Fact]
    public void HiddenTerminalDropsInputAndPasteAndClosesWithItsWorkspace()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var server = Seed();
        using var ui = Mount(out var first);
        Connect(ui, first);
        ui.Click("workspace-open");
        ui.RunUntilIdle();
        var second = first.LiveWorkspaces.Single(s => s.IsActiveWorkspace);
        Assert.True(second.ActivateWorkspace(first));
        ui.RunUntilIdle();
        ui.Click(ui.Within(first).FindByTestId("open-terminal"));
        PreviewShell(ui, server, bash: true);
        ConfirmShell(ui);
        ui.RunUntil(() => ui.FindAll<TerminalNode>().Count == 1);
        var view = ui.Find<TerminalNode>();
        var tab = Assert.Single(first.LogTabs);
        ui.Click(view);
        ui.Type("a");
        ui.RunUntil(() => server.Keys == "a");
        Assert.True(first.ActivateWorkspace(second));
        ui.RunUntilIdle();
        Assert.False(view.IsMounted);
        Assert.Empty(ui.FindAll<TerminalNode>());
        ui.Type("hidden");
        ui.Platform.TestClipboard.Text = "paste";
        ui.Press('v', KeyModifiers.Control | KeyModifiers.Shift);
        Assert.Same(tab, first.ActiveLog);
        Assert.Empty(second.LogTabs);
        Assert.True(second.ActivateWorkspace(first));
        ui.RunUntilIdle();
        var resumed = ui.Find<TerminalNode>();
        Assert.Same(view.Session, resumed.Session);
        ui.Click(resumed);
        ui.Type("b");
        ui.Press('v', KeyModifiers.Control | KeyModifiers.Shift);
        ui.RunUntil(() => server.Keys.EndsWith("bpaste"));
        Assert.Equal("abpaste", server.Keys);
        Assert.Single(server.Writes, p => p.EndsWith("/exec"));
        Assert.True(first.ActivateWorkspace(second));
        ui.RunUntilIdle();
        CloseTab(ui, ui.Within(second).FindByTestId("workspace-1"));
        ui.RunUntil(() => server.TerminalClosed && !first.IsMounted);
        Assert.Null(tab.Terminal!.Console.Value);
        Assert.True(second.IsActiveWorkspace);
        Assert.True(ui.Await(second.CloseAsync()));
    }

    [Fact]
    public void TerminalRetirementLeavesLiveFeedAndViewerIntact()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var server = Seed();
        using var ui = Mount(out var shell);
        Connect(ui, shell);
        ui.Press('l');
        WaitFor(ui, "log-live");
        ui.RunUntil(() => shell.ActiveLog is { } tab && !tab.Busy.Value);
        ui.Click("log-live");
        ui.RunUntil(() => shell.ActiveLog?.Live.Value?.View.Count == 1);
        ui.RunAnimations();
        var logs = Assert.Single(shell.LogTabs);
        var feed = logs.Live.Value!;
        var viewer = ui.Find<LogView>();
        ui.Click("open-terminal");
        PreviewShell(ui, server);
        ConfirmShell(ui);
        ui.RunUntil(() => ui.FindAll<TerminalNode>().Count == 1);
        Assert.Equal(2, shell.LogTabs.Length);
        CloseTab(ui, ui.FindAll(n => n.TestIdentifier == "log-tab").Last());
        ui.RunUntil(() => server.TerminalClosed);
        Assert.Same(logs, shell.ActiveLog);
        Assert.Same(feed, logs.Live.Value);
        Assert.Same(viewer, ui.Find<LogView>());
        Assert.False(server.FollowClosed);
        Assert.Single(server.Requests, r => r.Contains("follow=true"));
        CloseTab(ui, ui.FindByTestId("log-tab"));
        ui.RunUntil(() => server.FollowClosed);
        Assert.True(ui.Await(shell.CloseAsync()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReviewedTerminalPersistsAndCloses(bool bash)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var server = Seed(bash);
        using var ui = Mount(out var shell);
        Connect(ui, shell);
        var reader = shell.Engine!.Lease;
        ui.Press('s');
        WaitFor(ui, "terminal-preview");
        if (!bash) Capture(ui, "shell-review");
        PreviewShell(ui, server, bash);
        if (!bash) Capture(ui, "shell-confirm");
        ConfirmShell(ui);
        ui.RunUntil(() => ui.FindAll<TerminalNode>().Count == 1);
        var session = ui.Find<TerminalNode>().Session;
        if (!bash) Capture(ui, "shell-dock");
        var tab = Assert.Single(shell.LogTabs);
        Assert.True(reader.ReadOnly);
        Assert.Same(reader, shell.Engine.Lease);
        Assert.Contains(bash ? "\"Cmd\":[\"/bin/bash\"]" : "\"Cmd\":[\"/bin/sh\"]", server.ExecBody);
        ui.Click(ui.Find<TerminalNode>());
        ui.Type("sl");
        ui.Platform.TestClipboard.Text = "paste";
        ui.Press('v', KeyModifiers.Control | KeyModifiers.Shift);
        ui.RunUntil(() => server.Keys == (bash ? "slpaste" : "sl"));
        Assert.Single(shell.LogTabs);
        ui.Click("log-collapse");
        ui.RunUntilIdle();
        Assert.Empty(ui.FindAll<TerminalNode>());
        ui.Click("open-log");
        ui.RunUntil(() => shell.ActiveLog?.Snapshot.Value != null);
        Assert.Equal(2, shell.LogTabs.Length);
        ChooseSection(ui, Section.Overview);
        ui.Click(ui.FindAll(n => n.TestIdentifier == "log-tab")[0]);
        ui.RunUntilIdle();
        Assert.Same(session, ui.Find<TerminalNode>().Session);
        Assert.Contains("fixture output", ui.Await(session.ReadAsync()));
        Assert.Single(server.Writes, p => p.EndsWith("/exec"));
        if (bash) RetireOnlyWorkspace(ui);
        else ui.Click("logs-close");
        ui.RunUntil(() => server.TerminalClosed);
        Assert.Empty(shell.LogTabs);
        Assert.Null(tab.Terminal!.Console.Value);
        // Socket EOF can precede retirement of the workspace and its leases.
        // The window rejects a second close while the first is still running.
        if (bash) ui.RunUntil(() => !shell.IsMounted);
        Assert.True(ui.Await(ui.Find<Shell>().CloseAsync()));
    }

    [Theory]
    [InlineData("dismiss")]
    [InlineData("restart")]
    [InlineData("peer")]
    [InlineData("socket")]
    [InlineData("stopped")]
    public void TerminalRejectsChangedOrUnapprovedTargets(string change)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var server = Seed();
        if (change == "stopped") server.State = "exited";
        using var ui = Mount(out var shell);
        Connect(ui, shell);
        if (change == "stopped")
        {
            ui.Expect("open-terminal").IsDisabled();
            int count = server.Requests.Count;
            ui.Press('s');
            Assert.Equal(count, server.Requests.Count);
            return;
        }
        ui.Click("open-terminal");
        PreviewShell(ui, server);
        if (change == "dismiss") Dismiss(ui);
        else
        {
            if (change == "restart") server.StartedAt = "2026-01-02T00:00:00Z";
            if (change == "peer") server.Engine = "replaced";
            if (change == "socket") File.Move(shell.Engine!.Lease.Endpoint, Path.Combine(root.FullName, "old"));
            ConfirmShell(ui);
            ui.RunUntil(() => shell.Notice.Length > 0);
        }
        Assert.Empty(shell.LogTabs);
        Assert.True(ui.Await(shell.CloseAsync()));
        Assert.Empty(server.Writes);
    }
}
