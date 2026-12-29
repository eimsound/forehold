using System.Collections.Concurrent;
using Forehold.Connections;
using Forehold.Desktop.Installation;
using Fuju;
using Fuju.Testing;
using Xunit;
using Platform = Forehold.Desktop.Installation.Platform;

namespace Forehold.Desktop.Tests.EngineUI;

[Collection(nameof(DesktopScreenshotCollection))]
public sealed partial class EngineUiTests : IDisposable
{
    readonly DirectoryInfo root = Directory.CreateTempSubdirectory("fh-engine-");
    DesktopFiles Files => new(root.FullName);
    static string? Shots => Environment.GetEnvironmentVariable("FOREHOLD_SCREENSHOTS");
#if FUJU_LINUX_TEST
    readonly Fuju.Linux.Typography.LinuxTextSystem? fonts = Shots == null ? null : new();
#endif

    public void Dispose()
    {
#if FUJU_LINUX_TEST
        fonts?.Dispose();
#endif
        root.Delete(true);
    }

    UITest Mount(out Shell shell)
    {
        var ui = UITest.Mount(TestWindow(Files), new TestOptions
        {
            ImageDecoder = new Fuju.Imaging.PngDecoder(),
#if FUJU_LINUX_TEST
            TextSystem = fonts,
#endif
        });
        var app = shell = ui.Find<Shell>();
        ui.RunUntil(() => app.Ready);
        ui.RunUntilIdle();
        return ui;
    }

    static void Capture(UITest ui, string name)
    {
        if (Shots is not { Length: > 0 } path) return;
        Directory.CreateDirectory(path);
        ui.RunUntil(() => ui.FindAll<ImageNode>().All(n => n.LoadState == ImageLoadState.Loaded));
        ui.RunAnimations();
        ui.Capture().Save(Path.Combine(path, name + ".png"));
    }

    static void WaitFor(UITest ui, string id)
    {
        ui.RunUntil(() => ui.FindAll(n => n.TestIdentifier == id).Count != 0);
        ui.RunAnimations();
    }

    static void Dismiss(UITest ui)
    {
        ui.Press(Key.Escape);
        ui.RunAnimations();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void InstallationWaitsForConfirmationAndNeverConnects(bool cancel)
    {
        using var ui = Mount(out var shell);
        int reads = 0;
        var calls = new ConcurrentQueue<string>();
        var first = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        shell.InstallerFactory = () => new(() =>
        {
            Interlocked.Increment(ref reads);
            return new(Platform.Apt, "Debian 13", "/usr/bin/apt-get");
        }, start =>
        {
            calls.Enqueue(start.ArgumentList.Last());
            return first.Task;
        }, TimeProvider.System, "Forehold.UI." + Guid.NewGuid());
        ui.Click("welcome-add");
        ui.Click("source-Podman");
        Assert.Equal(0, reads);
        ui.Click("install");
        WaitFor(ui, "install-confirm");
        Assert.Equal(1, reads);
        Assert.Empty(calls);
        Assert.NotEmpty(ui.FindAllContainingText("--no-remove podman"));
        if (cancel) Capture(ui, "install-plan");
        ui.Click("install-confirm");
        WaitFor(ui, "install-cancel");
        ui.RunUntil(() => calls.Count > 0 && ui.FindAllContainingText("1 / 2").Count > 0);
        Assert.False(ui.Await(AppWindow.Of(shell).Close()));
        if (cancel)
        {
            ui.Click("install-cancel");
            Capture(ui, "install-progress");
        }
        first.SetResult(0);
        WaitFor(ui, "install-result");
        ui.Expect("install-confirm").IsAbsent();
        Assert.NotEmpty(ui.FindAllContainingText(cancel ? Expected("Partially completed", "部分完成") : Expected("Commands completed", "命令已完成")));
        Assert.Equal(cancel ? ["--error-on=any"] : ["--error-on=any", "podman"], calls.ToArray());
        if (!cancel) Capture(ui, "install-result");
        Dismiss(ui);
        Assert.False(shell.Saving);
        Assert.Empty(shell.Profiles);
        Assert.Null(shell.Engine);
    }

    [Fact]
    public void GuidanceAndDismissalNeverDispatch()
    {
        using var ui = Mount(out var shell);
        var host = new LocalSystem(Platform.Mac, "macOS");
        int calls = 0;
        shell.InstallerFactory = () => new(() => host, _ => Task.FromResult(++calls),
            TimeProvider.System, "Forehold.UI." + Guid.NewGuid());
        ui.Click("welcome-add");
        ui.Click("source-Docker");
        foreach (var system in new[] { host, new(Platform.Unsupported, "unsupported"),
            new(Platform.Apt, "Debian 13", "/usr/bin/apt-get") })
        {
            host = system;
            ui.Click("install");
            ui.RunUntil(() => ui.FindAllContainingText(Expected("Next steps", "后续步骤")).Count > 0);
            if (host.Tool == null) ui.Expect("install-confirm").IsAbsent();
            Dismiss(ui);
        }
        Assert.Equal(0, calls);
        Assert.Empty(shell.Profiles);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DismissDuringInstallRequestsCancellationAndKeepsCloseVeto(bool finishAnimation)
    {
        using var ui = Mount(out var shell);
        ui.Window.Resize(new Size(800, 560), 1);
        var exit = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        shell.InstallerFactory = () => new(() => new(Platform.Apt, "Debian 13", "/usr/bin/apt-get"),
            _ => { Interlocked.Increment(ref calls); return exit.Task; }, TimeProvider.System, "Forehold.UI." + Guid.NewGuid());
        ui.Click("welcome-add");
        ui.Click("source-Docker");
        ui.Click("install");
        WaitFor(ui, "install-confirm");
        ui.Click("install-confirm");
        WaitFor(ui, "install-cancel");
        ui.RunUntil(() => calls == 1);
        if (finishAnimation) Capture(ui, "install-narrow");
        var cancel = ui.FindByTestId("install-cancel");
        ui.Press(Key.Escape);
        if (finishAnimation) ui.RunAnimations();
        Assert.Equal(!finishAnimation, cancel.IsMounted);
        Assert.Contains(Expected("Cancellation requested", "已请求取消"), shell.Notice);
        Assert.True(shell.Saving);
        Assert.False(ui.Await(AppWindow.Of(shell).Close()));
        exit.SetResult(0);
        ui.RunUntil(() => !shell.Saving);
        Assert.Contains(Expected("Partially completed", "部分完成"), shell.Notice);
        Assert.Equal(1, calls);
        ui.RunAnimations();
        Assert.Contains(Expected("Partially completed", "部分完成"), shell.Notice);
        if (!finishAnimation) Capture(ui, "install-dismissed");
        Assert.Empty(shell.Profiles);
    }

    [Fact]
    public void BusyConsumesThePlan()
    {
        using var ui = Mount(out var shell);
        var mutexName = "Forehold.UI." + Guid.NewGuid();
        using var guard = new Mutex(false, mutexName,
            new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = false }, out _);
        int calls = 0;
        shell.InstallerFactory = () => new(() => new(Platform.Apt, "Debian 13", "/usr/bin/apt-get"),
            _ => Task.FromResult(++calls), TimeProvider.System, mutexName);
        ui.Click("welcome-add");
        ui.Click("source-Docker");
        ui.Click("install");
        WaitFor(ui, "install-confirm");
        ui.Click("install-confirm");
        WaitFor(ui, "install-result");
        Assert.NotEmpty(ui.FindAllContainingText(Expected("Installer busy", "安装任务忙")));
        ui.Expect("install-confirm").IsAbsent();
        Assert.Equal(0, calls);
    }
}
