using System.Collections.Concurrent;
using Forehold.Connections;
using Fuju;
using Fuju.Accessibility;
using Fuju.Testing;
using Xunit;
using static Fuju.UI;

namespace Forehold.Desktop.Tests.NodeUI;

[Collection(nameof(DesktopScreenshotCollection))]
public sealed class Interactions : IDisposable
{
    readonly DirectoryInfo root = Directory.CreateTempSubdirectory("native-");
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

    static void Capture(UITest ui, string name)
    {
        if (Shots is not { Length: > 0 } path) return;
        Directory.CreateDirectory(path);
        ui.RunAnimations();
        ui.Capture().Save(Path.Combine(path, $"native-{name}.png"));
    }

    UITest Mount(out Shell shell)
    {
        var options = new TestOptions
        {
            ImageDecoder = new Fuju.Imaging.PngDecoder(),
#if FUJU_LINUX_TEST
            TextSystem = fonts,
#endif
        };
        var routed = UITest.Mount(TestWindow(Files), options);
        var mounted = shell = routed.Find<Shell>();
        routed.RunUntil(() => mounted.Ready);
        routed.RunUntilIdle();
        routed.Click("welcome-add");
        return routed;
    }

    static void Wait(UITest ui, Func<bool> done)
    {
        ui.RunUntil(done, TimeSpan.FromSeconds(8));
        ui.RunUntilIdle();
    }

    static void Add(UITest ui, Shell shell, string path = "/fixture/containerd.sock")
    {
        var logo = ui.FindByTestId<ImageNode>("crio-logo");
        Wait(ui, () => logo.LoadState is ImageLoadState.Loaded or ImageLoadState.Failed);
        Assert.Null(logo.LoadError);
        ui.FindByTestId("crio-read-only");
        ui.Click("source-containerd");
        ui.Type("native-label", "dev");
        ui.Type("native-path", path);
        ui.Type("native-default", "blue");
        ui.Click("native-save");
        Wait(ui, () => !shell.Saving);
        Assert.True(Shell.IsNative(shell.Target!));
    }

    [Fact]
    public void AddEditAndRemoveAreInertAndKeepProfileIdentity()
    {
        if (OperatingSystem.IsWindows()) return;
        using var ui = Mount(out var shell);
        Add(ui, shell);
        var profile = Assert.Single(Files.Load());
        Assert.Equal("blue", profile.PreferredNamespace);
        ui.Click("native-edit");
        ui.Click("native-save");
        Wait(ui, () => !shell.Saving);
        Assert.Equal(profile.Id, Assert.Single(Files.Load()).Id);
        Assert.Null(shell.NativeLease);
        ui.Click("native-edit");
        ui.Click("native-remove");
        ui.Click("native-save");
        Wait(ui, () => !shell.Saving);
        Assert.Empty(Files.Load());
        Assert.Null(shell.Target);
    }

    [Fact]
    public void LiveMetadataBindsNerdctlComposeWithoutReplacingTheNodeLease()
    {
        if (!OperatingSystem.IsLinux()) return;
        var path = Path.Combine(root.FullName, "containerd.sock");
        using var socket = new EngineUI.SocketFixture(path);
        using var ui = Mount(out var shell);
        shell.NativeCliFixture = (_, _, _, _) => Task.FromResult((0, ""));
        Add(ui, shell, path);
        ui.Click("native-nerdctl");
        ui.Type("native-tool", "/fixture/nerdctl");
        ui.Click("native-review");
        ui.Click("native-authorize");
        Wait(ui, () => shell.NativeConnected);
        var lease = shell.NativeLease!;
        ui.Click("native-edit");
        ui.Fill("native-label", "renamed");
        ui.Fill("native-default", "green");
        ui.Click("native-save");
        Wait(ui, () => !shell.Saving);
        Assert.Same(lease, shell.NativeLease);
        Assert.Equal("blue", lease.Profile.PreferredNamespace);
        ui.Click("node-compose");
        var dialog = ui.Find<Shell.ComposeDialog>();
        var header = $"renamed  ·  {UiText.Words.Namespace}  green";
        Assert.NotEmpty(ui.FindAllContainingText(header));
        ui.Type("yaml-project", "shop");
        ui.Type("yaml-file-path", Path.Combine(root.FullName, "compose.yml"));
        ui.Type("yaml-cli-path", Path.Combine(root.FullName, "nerdctl"));
        ui.Click("yaml-verify");
        Wait(ui, () => dialog.Busy == "");
        Assert.Empty(dialog.Error);
        ui.Expect("yaml-open").IsVisible();
        Assert.NotEmpty(ui.FindAllContainingText(header));
        Assert.Same(lease, shell.NativeLease);
        Assert.False(lease.Lifetime.IsCancellationRequested);
    }

    [Fact]
    public void NerdctlRequiresReviewAndNoReadsDuringProjection()
    {
        if (OperatingSystem.IsWindows()) return;
        using var ui = Mount(out var shell);
        ConcurrentQueue<string> log = new();
        shell.NativeCliFixture = (tool, _, args, _) =>
        {
            log.Enqueue($"{tool} {string.Join(' ', args)}");
            return Task.FromResult((0, args.Contains("ps") ? "one\ntwo" : """
                [{"Id":"one","State":{"Status":"running"},"Config":{"Labels":{"com.docker.compose.project":"shop","com.docker.compose.service":"api"}}},
                 {"Id":"two","State":{"Status":"exited"},"Config":{"Labels":{}}}]
                """));
        };
        Add(ui, shell);
        ui.Click("native-nerdctl");
        ui.Click("native-review");
        ui.Expect("native-authorize").IsAbsent();
        ui.Type("native-tool", "/fixture/nerdctl");
        ui.Click("native-review");
        ui.Click("native-back");
        ui.Click("native-review");
        Assert.Empty(log);
        ui.Click("native-authorize");
        Wait(ui, () => shell.NativeData != null);
        Assert.True(shell.NativeConnected);
        Assert.True(shell.NativeLease!.ReadOnly);
        Capture(ui, "overview");
        Assert.Equal(["/fixture/nerdctl --address unix:///fixture/containerd.sock --namespace blue ps --all --quiet --no-trunc",
            "/fixture/nerdctl --address unix:///fixture/containerd.sock --namespace blue container inspect one two"], log);
        ui.PressShortcut('k');
        ui.Type("command-query", "two");
        Wait(ui, () => ui.FindAll(n => n.TestIdentifier == "cached-0").Count > 0);
        ui.Press(Key.Enter);
        ui.Click("native-close-detail");
        Assert.Equal(2, log.Count);
        ui.Click(ui.FindByRole(SemanticRole.ListBoxOption, "Compose"));
        ui.Click(ui.FindByText("shop"));
        Capture(ui, "compose");
        ui.Click("native-close-detail");
        ui.Click(ui.FindByRole(SemanticRole.ListBoxOption, UiText.Words.Containers));
        ui.Click(ui.FindByText(UiText.Words.Name));
        Wait(ui, () => ui.FindByTestId("native-list").IsEffectivelyEnabled);
        Capture(ui, "containers");
        ui.Type("native-filter", "two");
        Wait(ui, () => ui.FindAll(n => n.TestIdentifier == "native-row").Count == 1);
        Assert.Equal(2, log.Count);
        var lease = shell.NativeLease;
        shell.ReleaseNative();
        ui.RunUntilIdle();
        Assert.True(lease.Lifetime.IsCancellationRequested);
        Assert.False(shell.NativeConnected);
        Assert.Null(shell.NativeData);
    }

    [Fact]
    public void SwitchingDuringCliReadCancelsAndDiscardsLateResults()
    {
        if (OperatingSystem.IsWindows()) return;
        using var ui = Mount(out var shell);
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<(int, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        shell.NativeCliFixture = (_, _, _, ct) =>
        {
            entered.TrySetResult(ct);
            return response.Task;
        };
        Add(ui, shell);
        ui.Click("native-nerdctl");
        ui.Type("native-tool", "/fixture/nerdctl");
        ui.Click("native-review");
        ui.Click("native-authorize");
        Wait(ui, () => entered.Task.IsCompleted);
        Assert.False(shell.NativeConnected);
        var lease = shell.NativeLease!;
        var token = ui.Await(entered.Task);
        shell.ReleaseNative();
        shell.Target = null;
        Wait(ui, () => token.IsCancellationRequested);
        response.SetResult((0, ""));
        ui.RunUntilIdle();
        Assert.True(lease.Lifetime.IsCancellationRequested);
        Assert.Null(shell.NativeData);
        Assert.Null(shell.NativeLease);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MissingSocketCannotConfirmAndLargeFixtureIsVirtualized(bool cri)
    {
        if (OperatingSystem.IsWindows()) return;
        using var ui = Mount(out var shell);
        ui.Click(cri ? "native-add" : "source-containerd");
        ui.Type("native-label", "isolated");
        ui.Type("native-path", Path.Combine(root.FullName, "missing.sock"));
        ui.Click("native-save");
        Wait(ui, () => !shell.Saving);
        ui.Click("native-review");
        Assert.Null(shell.NativeLease);
        ui.Click("native-authorize");
        Wait(ui, () => shell.NativeData != null);
        Assert.False(shell.NativeConnected);
        Assert.All(shell.NativeData!.Tables, table => Assert.NotEqual(Nodes.ReadState.Available, table.State));
        if (!cri)
        {
            shell.NativeData = Shell.NativeSnapshot.Names(new(Nodes.ReadState.Available,
                Enumerable.Range(1, 32000).Select(i => $"scope-{i}").ToArray()));
            ui.RunUntilIdle();
            ui.Click(ui.FindByRole(SemanticRole.ListBoxOption, UiText.Words.NavNamespace));
            Assert.InRange(ui.FindAll(n => n.TestIdentifier == "native-row").Count, 1, 70);
            ui.Click("native-next");
            ui.Type("native-filter", "scope-31020");
            Wait(ui, () => ui.FindAll(n => n.TestIdentifier == "native-row").Count == 1);
            ui.Click(ui.FindByText("scope-31020"));
            Assert.Single(ui.FindAll(n => n.TestIdentifier == "native-select-scope"));
        }
        shell.ReleaseNative();
        Assert.Null(shell.NativeLease);
    }
}
