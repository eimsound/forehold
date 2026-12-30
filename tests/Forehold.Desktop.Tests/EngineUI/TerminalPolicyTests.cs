using Forehold.Runtime;
using Fuju;
using Fuju.Terminal;
using Fuju.Testing;
using Xunit;

namespace Forehold.Desktop.Tests.EngineUI;

public sealed partial class EngineUiTests
{
    sealed class PolicyAttempt(CancellationToken revoked, bool hold) : ITerminalAttempt
    {
        internal volatile bool Confirmed, Closed, Disposed;

        public Task<TerminalIdentity> IdentifyAsync(CancellationToken lifetime) =>
            Task.FromResult(new TerminalIdentity("local-fixture", "pin", SocketFixture.Id));

        public Task<TerminalGrant> PreviewAsync(ContainerShell shell, CancellationToken lifetime) =>
            Task.FromResult(new TerminalGrant(Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(1), revoked));

        public async Task<ConsoleSession> ConfirmAsync(CancellationToken lifetime)
        {
            Confirmed = true;
            if (hold) await Task.Delay(Timeout.Infinite, lifetime);
            return await ConsoleSession.OpenAsync(lifetime, async (_, token) =>
            {
                await Task.Delay(Timeout.Infinite, token);
                return 0;
            }, (_, _) => ValueTask.CompletedTask, (_, _, _) => ValueTask.CompletedTask,
                () => null, () => { Closed = true; return ValueTask.CompletedTask; });
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    [Theory]
    [InlineData("review")]
    [InlineData("connecting")]
    [InlineData("revoked")]
    [InlineData("closed")]
    public void TerminalPermissionOwnsOnlyOneAttempt(string stage)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var server = Seed();
        using var revoked = new CancellationTokenSource();
        var attempt = new PolicyAttempt(revoked.Token, stage == "connecting");
        int created = 0;
        var shell = new Shell(Files, null, null, Language)
        {
            EngineTerminal = (_, _, _) => { created++; return attempt; }
        };
        using var ui = UITest.Mount(new Window("Fixture", new Size(1320, 820), () => shell),
            new TestOptions { ImageDecoder = new Fuju.Imaging.PngDecoder() });
        ui.RunUntil(() => shell.Ready);
        Connect(ui, shell);
        shell.Picking = true;
        ui.Press('s');
        shell.Picking = false;
        Assert.Equal(0, created);
        ui.Press('s');
        PreviewShell(ui, server);
        if (stage == "review")
        {
            revoked.Cancel();
            ui.RunUntil(() => attempt.Disposed);
            Dismiss(ui);
            Assert.False(attempt.Confirmed);
        }
        else
        {
            ConfirmShell(ui);
            ui.RunUntil(() => attempt.Confirmed);
            if (stage != "connecting")
            {
                ui.RunUntil(() => ui.FindAll<TerminalNode>().Count == 1);
                ui.Click("log-collapse");
                ui.Click("open-terminal");
                Assert.False(shell.LogsCollapsed);
                Assert.Single(shell.LogTabs);
                Assert.Equal(1, created);
            }
            if (stage == "closed") CloseTab(ui, ui.FindByTestId("log-tab"));
            else revoked.Cancel();
            ui.RunUntil(() => attempt.Disposed && shell.LogTabs.Length == 0);
            Assert.Equal(stage != "connecting", attempt.Closed);
        }
        Assert.Empty(shell.LogTabs);
        Assert.NotNull(shell.Engine);
        Assert.Empty(server.Writes);
        Assert.True(ui.Await(shell.CloseAsync()));
    }

    [Fact]
    public void TerminalShortcutIgnoresFilterAndRefusesOldDetailPin()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var server = Seed();
        using var ui = Mount(out var shell);
        Connect(ui, shell);
        ui.Click("tab-Evidence");
        ui.RunUntil(() => !shell.Inspecting);
        Assert.Empty(shell.DetailError);
        server.StartedAt = "2026-01-02T00:00:00Z";
        ui.Click("open-terminal");
        ui.RunUntil(() => ui.FindAllContainingText(Expected("Unable to verify", "无法核实")).Count != 0);
        ui.Expect("terminal-preview").IsAbsent();
        Dismiss(ui);
        int count = server.Requests.Count;
        ui.Focus("filter");
        ui.Press('s');
        ui.Type("s");
        ui.RunUntil(() => !shell.Filtering);
        Assert.Equal("s", shell.Query);
        Assert.Equal(count, server.Requests.Count);
        ui.Expect("terminal-status").IsAbsent();
        Assert.Empty(server.Writes);
    }
}
