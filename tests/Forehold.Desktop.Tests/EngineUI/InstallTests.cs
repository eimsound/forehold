using Forehold.Desktop.Installation;
using Fuju;
using Fuju.Theming;
using Xunit;
using Platform = Forehold.Desktop.Installation.Platform;

namespace Forehold.Desktop.Tests.EngineUI;

public sealed partial class EngineUiTests
{
    [Theory]
    [InlineData(true, false, "https://docs.docker.com/desktop/setup/install/mac-install/", "brew install --cask docker-desktop", "~/.docker/run/docker.sock")]
    [InlineData(false, false, "https://docs.docker.com/desktop/setup/install/windows-install/", null, "npipe:////./pipe/docker_engine")]
    [InlineData(true, true, "https://podman.io/docs/installation#macos", "brew install podman", "ConnectionInfo.PodmanSocket.Path")]
    [InlineData(false, true, "https://podman.io/docs/installation#windows", "winget install --id RedHat.Podman --exact --source winget --no-upgrade --interactive", "ConnectionInfo.PodmanPipe.Path")]
    public void ManualGuideUsesOnlyReviewedActions(bool mac, bool podman, string url, string? package, string endpoint)
    {
        Files.Save(new Appearance(mac ? ThemeMode.Light : ThemeMode.Dark, !mac));
        using var ui = Mount(out var shell);
        int calls = 0;
        shell.InstallerFactory = () => new(() => new(mac ? Platform.Mac : Platform.Windows, mac ? "macOS" : "Windows"),
            _ => Task.FromResult(++calls), TimeProvider.System, "Forehold.UI." + Guid.NewGuid());
        ui.Click("welcome-add");
        ui.Click(podman ? "source-Podman" : "source-Docker");
        ui.Click("install");
        WaitFor(ui, "install-open");
        Assert.Empty(ui.Platform.OpenedUris);
        Assert.Null(ui.Platform.TestClipboard.Text);
        Assert.NotEmpty(ui.FindAllContainingText(url));
        Assert.NotEmpty(ui.FindAllContainingText(endpoint));
        var product = podman ? "Podman Machine" : "Docker Desktop";
        Assert.NotEmpty(ui.FindAllContainingText(Expected($"Choose {product}", $"选择「{product}」")));
        if (!mac) Assert.NotEmpty(ui.FindAllContainingText("npipe:////./pipe/"));
        Assert.NotEmpty(ui.FindAllContainingText(podman ? "Libpod API 5.x" : "1.41"));
        ui.Expect("install-confirm").IsAbsent();
        var name = $"install-{(mac ? "mac" : "windows")}-{(podman ? "podman" : "docker")}";
        Capture(ui, name);
        ui.Click("install-open");
        WaitFor(ui, "install-feedback");
        Assert.Equal(url, Assert.Single(ui.Platform.OpenedUris).AbsoluteUri);
        Assert.NotEmpty(ui.FindAllContainingText(Expected("unverified", "尚未验证")));
        ui.Click("install-copy-link");
        Assert.Equal(url, ui.Platform.TestClipboard.Text);
        ui.Window.Resize(new Size(800, 560), 1);
        ui.RunAnimations();
        var open = ui.FindByTestId("install-open").BoundsInWindow;
        var copy = ui.FindByTestId("install-copy-link").BoundsInWindow;
        Assert.True(open.Left >= 0 && open.Right <= copy.Left && copy.Right <= 800);
        Capture(ui, name + "-narrow");
        ui.Scroll(ui.FindByTestId("install-open"), 0, 1000);
        ui.RunAnimations();
        var connection = ui.FindByTestId("install-connect").BoundsInWindow;
        Assert.True(connection.Top >= 0 && connection.Bottom < 560);
        Capture(ui, name + "-next");
        if (package != null)
        {
            ui.Click("install-copy-package");
            Assert.Equal(package, ui.Platform.TestClipboard.Text);
        }
        else ui.Expect("install-copy-package").IsAbsent();
        if (podman)
            foreach (string step in new[] { "init", "start", "inspect" })
            {
                ui.Click("install-copy-" + step);
                Assert.Equal("podman machine " + step, ui.Platform.TestClipboard.Text);
            }
        else ui.Expect("install-copy-init").IsAbsent();
        Assert.Single(ui.Platform.OpenedUris);
        ui.Expect("install-result").IsAbsent();
        Dismiss(ui);
        Assert.Equal(0, calls);
        Assert.Empty(shell.Profiles);
        Assert.Null(shell.Engine);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ManualActionsHandleRefusalAndCancellation(bool cancel)
    {
        using var ui = Mount(out var shell);
        int calls = 0;
        shell.InstallerFactory = () => new(() => new(Platform.Mac, "macOS"),
            _ => Task.FromResult(++calls), TimeProvider.System, "Forehold.UI." + Guid.NewGuid());
        ui.Platform.CanOpenUris = false;
        if (cancel) shell.OpenInstallPage = _ => Task.FromCanceled<bool>(new(true));
        shell.CopyInstallText = (_, _) => cancel ? throw new UnauthorizedAccessException("private") : Task.FromResult(false);
        ui.Platform.TestClipboard.Text = "unchanged";
        ui.Click("welcome-add");
        ui.Click("source-Docker");
        ui.Click("install");
        WaitFor(ui, "install-open");
        ui.Click("install-open");
        WaitFor(ui, "install-feedback");
        Assert.NotEmpty(ui.FindAllContainingText(Expected("Could not open", "未能打开")));
        Assert.NotEmpty(ui.FindAllContainingText("https://docs.docker.com/desktop/setup/install/mac-install/"));
        ui.Click("install-copy-link");
        Assert.NotEmpty(ui.FindAllContainingText(Expected("Copy failed", "复制失败")));
        ui.Click("install-copy-package");
        Assert.NotEmpty(ui.FindAllContainingText("brew install --cask docker-desktop"));
        Assert.NotEmpty(ui.FindAllContainingText(Expected("copy it manually", "手动复制")));
        Assert.Empty(ui.FindAllContainingText("private"));
        Assert.Equal("unchanged", ui.Platform.TestClipboard.Text);
        Assert.Empty(ui.Platform.OpenedUris);
        ui.Expect("install-result").IsAbsent();
        Dismiss(ui);
        Assert.Equal(0, calls);
        Assert.Empty(shell.Profiles);
        Assert.Null(shell.Engine);
    }

    [Fact]
    public void ManualLaunchCannotUpdateAnotherReview()
    {
        using var ui = Mount(out var shell);
        var accepted = new TaskCompletionSource<bool>();
        int opens = 0;
        shell.OpenInstallPage = _ => { opens++; return accepted.Task; };
        shell.InstallerFactory = () => new(() => new(Platform.Windows, "Windows"),
            _ => throw new InvalidOperationException(), TimeProvider.System, "Forehold.UI." + Guid.NewGuid());
        ui.Click("welcome-add");
        ui.Click("source-Docker");
        ui.Click("install");
        WaitFor(ui, "install-open");
        Assert.Equal(0, opens);
        ui.Click("install-open");
        Assert.False(ui.FindByTestId("install-open").IsEffectivelyEnabled);
        Dismiss(ui);
        ui.Click("connection-back");
        ui.Click("source-Podman");
        ui.Click("install");
        WaitFor(ui, "install-open");
        accepted.SetResult(true);
        ui.RunUntilIdle();
        ui.Expect("install-feedback").IsAbsent();
        Assert.Equal(1, opens);
        Assert.False(shell.Saving);
        Assert.Empty(shell.Profiles);
    }
}
