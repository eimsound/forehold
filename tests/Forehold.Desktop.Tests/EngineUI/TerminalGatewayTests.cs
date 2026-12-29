using Forehold.Runtime;
using Fuju;
using Fuju.Terminal;
using Fuju.Testing;
using Xunit;

namespace Forehold.Desktop.Tests.EngineUI;

public sealed partial class EngineUiTests
{
    sealed class Gateway(CancellationToken revoked, string stage) : ITerminalProvider
    {
        internal int Previews, Confirmations;
        internal ContainerShell Shell;
        internal volatile bool Disposed;
        internal CancellationToken Lifetime;

        public async Task<TerminalGrant> PreviewAsync(ContainerShell shell, CancellationToken lifetime)
        {
            Previews++;
            Lifetime = lifetime;
            Shell = shell;
            if (stage == "pending") await Task.Delay(Timeout.Infinite, lifetime);
            return new(Guid.NewGuid(), DateTimeOffset.UtcNow.AddSeconds(stage == "expire" ? 1 : 60), revoked,
                new("docker/fixture", stage == "invalid" ? "pin\nspoof" : "unix/0/1/123", SocketFixture.Id + "/2026-01-01T00:00:00Z"));
        }

        public Task<ConsoleSession> ConfirmAsync(CancellationToken lifetime)
        {
            Interlocked.Increment(ref Confirmations);
            Assert.Equal(Lifetime, lifetime);
            return ConsoleSession.OpenAsync(lifetime, async (_, token) =>
            {
                await Task.Delay(Timeout.Infinite, token);
                return 0;
            }, (_, _) => ValueTask.CompletedTask, (_, _, _) => ValueTask.CompletedTask,
                () => null, () => ValueTask.CompletedTask);
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    [Theory]
    [InlineData("pending")]
    [InlineData("dismiss")]
    [InlineData("expire")]
    [InlineData("revoked")]
    [InlineData("invalid")]
    [InlineData("open")]
    public void GatewayBindsConfirmationToShellPreview(string stage)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var server = Seed();
        using var revoked = new CancellationTokenSource();
        var gateway = new Gateway(revoked.Token, stage);
        var shell = new Shell(Files, null, null, Language) { EngineTerminal = (_, _, _) => gateway };
        using var ui = UITest.Mount(new Window("Fixture", new Size(1320, 820), () => shell),
            new TestOptions { ImageDecoder = new Fuju.Imaging.PngDecoder() });
        ui.RunUntil(() => shell.Ready);
        Connect(ui, shell);
        var count = server.Requests.Count;
        ui.Press('s');
        WaitFor(ui, "terminal-preview");
        ui.Expect("terminal-trust").IsAbsent();
        ui.Click("terminal-bash");
        ui.Click("terminal-paste");
        Assert.Equal(0, gateway.Previews);
        ui.Click("terminal-preview");
        Assert.Equal(1, gateway.Previews);
        Assert.Equal(ContainerShell.Bash, gateway.Shell);
        if (stage == "invalid")
        {
            ui.RunUntil(() => gateway.Disposed);
            ui.Expect("terminal-ready").IsAbsent();
            ui.Expect("terminal-trust").IsAbsent();
            Assert.Empty(ui.FindAllContainingText("spoof"));
        }
        else if (stage != "pending")
        {
            WaitFor(ui, "terminal-ready");
            ui.Expect("terminal-preview").IsAbsent();
            ui.Expect("terminal-bash").IsAbsent();
            foreach (var field in new[] { "docker/fixture", "unix/0/1/123", SocketFixture.Id, "/bin/bash" })
                Assert.NotEmpty(ui.FindAllContainingText(field));
            if (stage == "revoked") revoked.Cancel();
            if (stage is "expire" or "revoked") ui.RunUntil(() => gateway.Disposed);
        }
        if (stage == "open")
        {
            ConfirmShell(ui);
            ui.RunUntil(() => ui.FindAll<TerminalNode>().Count == 1);
            Assert.True(Assert.Single(shell.LogTabs).Terminal!.Paste);
            Assert.False(gateway.Lifetime.IsCancellationRequested);
            Assert.Equal(1, gateway.Confirmations);
            revoked.Cancel();
        }
        else
        {
            Dismiss(ui);
            Assert.Equal(0, gateway.Confirmations);
        }
        ui.RunUntil(() => gateway.Disposed && shell.LogTabs.Length == 0);
        Assert.True(gateway.Lifetime.IsCancellationRequested);
        Assert.Equal(count, server.Requests.Count);
        Assert.True(ui.Await(shell.CloseAsync()));
    }
}
