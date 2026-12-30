using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Forehold.Connections;
using Forehold.Hosting;
using Fuju;
using Fuju.Terminal;
using Fuju.Testing;
using Fuju.Theming;
using Xunit;

namespace Forehold.Desktop.Tests;

// The UI and localization tests change the process-wide language while the other fixtures read it.
[CollectionDefinition(nameof(DesktopScreenshotCollection), DisableParallelization = true)]
public sealed class DesktopScreenshotCollection;

[Collection(nameof(DesktopScreenshotCollection))]
public sealed partial class WorkspaceTests : IDisposable
{
    readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("forehold-ui-");
    readonly ConcurrentQueue<string> calls = new();
    DesktopFiles Files => new(directory.FullName);
    static string? Screenshots => Environment.GetEnvironmentVariable("FOREHOLD_SCREENSHOTS");
#if FUJU_LINUX_TEST
    readonly Fuju.Linux.Typography.LinuxTextSystem? fonts = Screenshots == null ? null : new();
#endif
    public void Dispose()
    {
#if FUJU_LINUX_TEST
        fonts?.Dispose();
#endif
        directory.Delete(true);
    }

    UITest Mount(int count = 4, Func<HttpMessageHandler>? handler = null) =>
        UITest.Mount(TestWindow(Files, handler ?? (() => new EngineApi(calls, count))), new TestOptions
        {
            ImageDecoder = new Fuju.Imaging.PngDecoder(),
#if FUJU_LINUX_TEST
            TextSystem = fonts,
#endif
        });

    static void Capture(UITest ui, string name)
    {
        if (Screenshots is not { Length: > 0 } path) return;
        Directory.CreateDirectory(path);
        ui.RunUntil(() => ui.FindAll<ImageNode>().All(n => n.LoadState == ImageLoadState.Loaded));
        ui.RunAnimations();
        ui.Capture().Save(Path.Combine(path, name + ".png"));
    }

    Profile Seed(string name = "本机开发环境", SocketKind kind = SocketKind.Docker)
    {
        var p = Profile.ForTarget(new SocketTarget(kind), Path.Combine(directory.FullName, "fixture.sock"), label: name);
        Files.Change(null, p);
        return p;
    }

    static Shell Ready(UITest ui)
    {
        var shell = ui.Find<Shell>();
        ui.RunUntil(() => shell.Ready);
        ui.RunUntilIdle();
        return shell;
    }

    static void Loaded(UITest ui, Shell shell)
    {
        ui.RunUntil(() => !shell.Connecting && !shell.Loading && !shell.Filtering);
        ui.RunUntilIdle();
        Assert.Empty(shell.Error);
    }

    [Theory]
    [InlineData(null, "en-US")]
    [InlineData("", "en-US")]
    [InlineData("C", "en-US")]
    [InlineData("invalid!", "en-US")]
    [InlineData("zhish", "en-US")]
    [InlineData("en-GB", "en-US")]
    [InlineData("fr-FR", "en-US")]
    [InlineData("zh", "zh-CN")]
    [InlineData("ZH_cn.UTF-8", "zh-CN")]
    [InlineData("zh-Hant-HK", "zh-CN")]
    public void LanguageFallback(string? os, string expected)
    {
        Assert.Equal(expected, UiText.Resolve(LanguageChoice.System, os));
        Assert.Equal("en-US", UiText.Resolve(LanguageChoice.English, os));
        Assert.Equal("zh-CN", UiText.Resolve(LanguageChoice.Chinese, os));
    }

    [Fact]
    public void OldPreferencesAndUnrecognizedLanguagePreserveAppearance()
    {
        var file = Path.Combine(directory.FullName, "appearance");
        Assert.Equal(new Appearance(), Files.Preferences());
        foreach (var value in new[] { "Dark/compact", "Dark/compact/unknown", "Dark/compact/99" })
        {
            File.WriteAllText(file, value);
            Assert.Equal(new Appearance(ThemeMode.Dark, true), Files.Preferences());
        }
        foreach (var language in Enum.GetValues<LanguageChoice>())
        {
            var expected = new Appearance(ThemeMode.Light, true, language);
            Files.Save(expected);
            Assert.Equal(expected, Files.Preferences());
        }
    }

    [Theory]
    [InlineData("fr", "en-US", "Welcome to Forehold", "Settings", "Language", "Find")]
    [InlineData("zh-TW", "zh-CN", "欢迎使用 Forehold", "设置", "语言", "查找")]
    public void SystemLanguageAndCommands(string os, string tag, string greeting, string search, string title, string find)
    {
        try
        {
            var window = MainApp.Create(Files, () => throw new InvalidOperationException(), os);
            Assert.Equal(tag, window.Language);
            using var ui = UITest.Mount(window);
            var shell = Ready(ui);
            var welcome = ui.FindByText(greeting);
            Assert.Equal(tag == "zh-CN" ? "zh-Hans" : "en", UiLocale.At(welcome).Language);
            Assert.Equal(find, Fuju.Editor.EditorStrings.Current.Find);
            Assert.Equal(tag == "zh-CN" ? "复制" : "Copy", ControlStrings.At(welcome).Copy);
            ui.PressShortcut('k');
            ui.Type("command-query", search);
            ui.Press(Key.Enter);
            Assert.Equal(Surface.Settings, shell.Screen);
            ui.ExpectText(title).IsVisible();
            Pick(ui, shell, "language", 1);
            ui.ExpectText("语言").IsVisible();
            Assert.Equal("zh-Hans", UiLocale.At(ui.FindByText("语言")).Language);
            Assert.Equal("查找", Fuju.Editor.EditorStrings.Current.Find);
            Assert.Equal(LanguageChoice.Chinese, Files.Preferences().Language);
            Pick(ui, shell, "language", 0);
            ui.ExpectText(title).IsVisible();
            Assert.Equal(find, Fuju.Editor.EditorStrings.Current.Find);
            Assert.Equal(LanguageChoice.System, Files.Preferences().Language);
        }
        finally { ResetLanguage(); }
    }

    static void Pick(UITest ui, Shell shell, string id, int index)
    {
        ui.Click(id);
        ui.Press(Key.Home);
        for (int i = 0; i < index; i++) ui.Press(Key.ArrowDown);
        ui.Press(Key.Enter);
        ui.RunUntil(() => !shell.Saving);
        ui.RunUntilIdle();
    }

    [Fact]
    public void LanguageIsAppliedImmediatelyWithoutReplacingOpenSession()
    {
        const string name = "关闭 Settings";
        Seed(name);
        var chinese = Language == "zh-CN";
        var choice = chinese ? LanguageChoice.English : LanguageChoice.Chinese;
        try
        {
            using (var ui = Mount())
            {
                var shell = Ready(ui);
                ViewContainers(ui, shell);
                Loaded(ui, shell);
                var lease = shell.Engine!.Lease;
                ui.Click("settings");
                ui.Window.Resize(new Size(800, 560), 1);
                Pick(ui, shell, "language", (int)choice);
                Assert.Equal(choice, Files.Preferences().Language);
                ui.ExpectText(chinese ? "Language" : "语言").IsVisible();
                Capture(ui, "settings-narrow");
                ui.Click("return");
                Assert.Same(lease, shell.Engine!.Lease);
                lease.ThrowIfExpired();
                Assert.Equal(3, calls.Count);
                Assert.Equal(name, shell.Target!.Label);
            }
            using (var ui = Mount())
            {
                var shell = Ready(ui);
                Assert.Equal(choice, shell.Options.Language);
                Loaded(ui, shell);
                Assert.NotEmpty(ui.FindAllContainingText(chinese ? "Overview" : "概览"));
                Assert.NotEmpty(ui.FindAllContainingText(name));
                Assert.NotNull(shell.Engine);
                Assert.Equal(6, calls.Count);
            }
        }
        finally { ResetLanguage(); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void ConnectionCardsShareOneModalWithKeyboardRadios(bool narrow, bool dark)
    {
        Files.Save(new Appearance(dark ? ThemeMode.Dark : ThemeMode.Light, false));
        string variant = (narrow ? "narrow" : "wide") + (dark == narrow ? "" : dark ? "-dark" : "-light");
        using var ui = Mount();
        var shell = Ready(ui);
        if (narrow) ui.Window.Resize(new Size(800, 560), 1);
        ui.Click("welcome-add");
        var dialog = ui.FindByTestId("connection-dialog");
        ui.Hover("connection-title");
        Capture(ui, $"connections-{variant}");
        ui.ExpectText(Expected("Engines & clusters", "引擎与集群")).IsVisible();
        ui.ExpectText(Expected("Connect by product", "按产品连接")).IsVisible();
        ui.ExpectText(Expected("Transport & import", "连接方式与导入")).IsVisible();
        ui.Expect("connection-close").IsFocused();
        var surface = ui.FindByTestId("connection-surface").BoundsInWindow;
        var providers = ui.FindByTestId("connection-providers").BoundsInWindow;
        var presets = ui.FindByTestId("connection-presets").BoundsInWindow;
        var transports = ui.FindByTestId("connection-transports").BoundsInWindow;
        Assert.True(providers.Y + providers.Height < presets.Y);
        Assert.True(presets.Y + presets.Height < transports.Y);
        Assert.True(transports.Y + transports.Height < surface.Y + surface.Height);
        Assert.True(ui.FindByTestId("import").BoundsInWindow.X < ui.FindByTestId("source-Docker").BoundsInWindow.X);
        var card = ui.FindByTestId("source-Docker").BoundsInWindow;
        var mark = ui.FindByTestId("source-Docker-logo").BoundsInWindow;
        Assert.InRange(Math.Abs(card.X + card.Width / 2 - mark.X - mark.Width / 2), 0, 1);
        var label = ui.FindByTestId("source-Docker-label").BoundsInWindow;
        // Center the logo tile and caption together, regardless of font metrics.
        var tileTop = ui.FindByTestId("source-Docker-icon").BoundsInWindow.Y;
        var labelBottom = label.Y + label.Height;
        Assert.InRange(Math.Abs(tileTop - card.Y - (card.Y + card.Height - labelBottom)), 0, 2);
        Assert.True(mark.Y + mark.Height < label.Y);
        Assert.Equal(ui.FindByTestId("native-add").BoundsInWindow.Y, card.Y);
        foreach (string product in new[] { "DockerDesktop", "PodmanMachine" })
            Assert.True(ui.FindByTestId($"source-{product}-logo").BoundsInWindow.Width < mark.Width);
        foreach (var source in new[] { "import", "source-Docker", "source-Podman", "source-containerd",
            "native-add", "source-DockerDesktop", "source-PodmanMachine", "source-Kiri", "source-Colima",
            "source-OrbStack", "source-RancherDesktop", "source-Lima", "source-Wsl", "source-apple",
            "source-Ssh", "source-Tls", "source-Pipe", "source-Import" })
        {
            ui.Click(source);
            Assert.Same(dialog, ui.FindByTestId("connection-dialog"));
            ui.Expect("connection-grid").IsAbsent();
            Assert.Equal(Surface.Workspace, shell.Screen);
            if (source is "source-Ssh" or "source-Tls" or "source-Pipe")
                ui.Expect("endpoint-policy").ContainsText(Expected("engine host", "引擎主机"));
            if (source == "source-Ssh")
            {
                ui.Expect("remote-socket").IsAbsent();
                ui.Focus("api-docker");
                ui.Press(Key.ArrowRight);
                ui.FindByTestId("remote-socket");
                if (dark == narrow) Capture(ui, narrow ? "connection-ssh-narrow" : "connection-ssh");
                ui.Press(Key.ArrowLeft);
                ui.Expect("remote-socket").IsAbsent();
            }
            if (source == "source-Colima") Capture(ui, $"connection-colima-{variant}");
            if (source is "source-Lima" or "source-Wsl")
            {
                ui.Expect("api-docker").IsChecked();
                ui.Focus("api-docker");
                ui.Press(Key.ArrowRight);
                ui.Expect("api-podman").IsChecked();
                ui.Expect("connection-title").HasText(source == "source-Lima" ? "Lima · Podman API" : "WSL · Podman API");
                if (source == "source-Lima") Capture(ui, $"connection-lima-{variant}");
                ui.Click("import-metadata");
                ui.Expect("metadata-podman").IsChecked();
            }
            ui.Click("connection-back");
            ui.Expect("connection-close").IsFocused();
            Assert.Same(dialog, ui.FindByTestId("connection-dialog"));
        }
        ui.Press(Key.Escape);
        ui.RunAnimations();
        ui.Expect("connection-dialog").IsAbsent();
        ui.Click("settings");
        ui.Click("add");
        ui.Click("native-add");
        ui.Click("connection-close");
        Assert.Equal(Surface.Settings, shell.Screen);
        Assert.Empty(Files.Load());
        Assert.Empty(calls);
    }

    [Fact]
    public void PickerTabOrderReachesProductsAndTransportsWithinModal()
    {
        using var ui = Mount();
        Ready(ui);
        ui.Focus("welcome-add");
        ui.Press(Key.Enter);
        ui.Expect("connection-close").IsFocused();
        ui.Tab(true);
        ui.Expect("source-Import").IsFocused();
        ui.Tab();
        ui.Expect("connection-close").IsFocused();
        foreach (var id in new[] { "import", "source-Docker", "source-Podman", "source-containerd",
            "native-add", "source-apple", "source-DockerDesktop" })
        {
            ui.Tab();
            ui.Expect(id).IsFocused();
        }
        ui.Press(Key.Enter);
        ui.Expect("connection-title").HasText("Docker Desktop · Docker API");
        ui.Tab(true);
        ui.Expect("connection-back").IsFocused();
        ui.Press(Key.Enter);
        ui.Expect("connection-close").IsFocused();
        ui.Press(Key.Escape);
        ui.Expect("connection-dialog").IsAbsent();
        Assert.Empty(calls);
        Assert.Empty(Files.Load());
    }

    [Theory]
    [InlineData("DockerDesktop", "Docker Desktop", "Docker / Kubernetes")]
    [InlineData("PodmanMachine", "Podman Machine", "Podman")]
    [InlineData("Kiri", "Kiri", "Docker / Kubernetes")]
    [InlineData("Colima", "Colima", "Docker / containerd / Kubernetes")]
    [InlineData("OrbStack", "OrbStack", "Docker / Kubernetes")]
    [InlineData("RancherDesktop", "Rancher Desktop", "Docker / containerd / Kubernetes")]
    [InlineData("Lima", "Lima", "Docker / Podman / containerd")]
    [InlineData("Wsl", "WSL", "Docker / Podman")]
    public void ProductPresetOffersOnlyItsListedApis(string source, string product, string apis)
    {
        using var ui = Mount();
        Ready(ui);
        ui.Click("welcome-add");
        var dialog = ui.FindByTestId("connection-dialog");
        var id = $"source-{source}";
        ui.Within("connection-presets").Expect(id + "-label").HasText(product);
        ui.Within(id).Expect(id + "-apis").HasText(apis);
        ui.Click(id);
        ui.Expect("connection-title").HasText($"{product} · {apis.Split(' ')[0]} API");
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            ui.Expect("endpoint-read-only").IsAbsent();
        if (!apis.Contains("Docker / Podman")) ui.Expect("api-podman").IsAbsent();
        if (apis.Contains("Kubernetes"))
        {
            ui.Click("vm-kube");
            Assert.Same(dialog, ui.FindByTestId("connection-dialog"));
            ui.Expect("config-path").IsVisible();
            ui.Expect("connection-title").HasText($"{product} · Kubernetes");
            ui.Click("connection-back");
            ui.Click(id);
        }
        else ui.Expect("vm-kube").IsAbsent();
        if (apis.Contains("containerd"))
        {
            ui.Click("vm-native");
            Assert.Same(dialog, ui.FindByTestId("connection-dialog"));
            ui.Expect("native-default").IsVisible();
            ui.Expect("connection-title").HasText($"{product} · containerd");
        }
        else ui.Expect("vm-native").IsAbsent();
        ui.Press(Key.Escape);
        ui.Expect("connection-dialog").IsAbsent();
        Assert.Empty(Files.Load());
        Assert.Empty(calls);
    }

    [Fact]
    public void ProductPresetReopensWithSavedApiWithoutProbing()
    {
        using var ui = Mount();
        var shell = Ready(ui);
        ui.Click("welcome-add");
        ui.Click("source-Lima");
        ui.Click("api-podman");
        ui.Type("address", "npipe:////./pipe/fixture");
        ui.Expect("endpoint-policy").ContainsText(Expected("engine host", "引擎主机"));
        ui.Click("save");
        ui.RunUntil(() => !shell.Saving);
        var profile = Assert.Single(Files.Load());
        var saved = Assert.IsType<DiscoveredTarget>(profile.Target);
        Assert.Equal(EngineProvider.Lima, saved.Provider);
        Assert.Equal(EngineSource.LocalPodman, saved.Source);
        ui.Click("manage");
        ui.Expect("connection-title").ContainsText("Lima · Podman API");
        ui.Expect("api-podman").IsChecked();
        ui.Expect("connection-back").IsAbsent();
        ui.Expect("vm-native").IsAbsent();
        ui.Click("save");
        ui.RunUntil(() => !shell.Saving);
        Assert.Equal(profile, Assert.Single(Files.Load()));
        Assert.Empty(calls);
    }

    [Fact]
    public void ManageSavedProfileAndReconnectOnStartup()
    {
        using (var ui = Mount())
        {
            var shell = Ready(ui);
            Capture(ui, "welcome");
            ui.Click("welcome-add");
            Capture(ui, "connections");
            ui.Click("source-Podman");
            ui.Type("name", "Development");
            ui.Type("path", Path.Combine(directory.FullName, "never.sock"));
            Capture(ui, "editor");
            ui.Click("save");
            ui.RunUntil(() => !shell.Saving);
            Assert.Equal(new SocketTarget(SocketKind.Podman), Assert.Single(Files.Load()).Target);
            ui.Click("settings");
            ChooseSetting(ui, UiText.Words.Theme);
            Pick(ui, shell, "theme", 2);
            ChooseSetting(ui, UiText.Words.General);
            Pick(ui, shell, "density", 1);
            Assert.Equal(new Appearance(ThemeMode.Dark, true), Files.Preferences());
            Capture(ui, "settings");
        }
        using (var ui = Mount())
        {
            var shell = Ready(ui);
            Assert.True(shell.Options.Compact);
            ui.Click("manage");
            ui.Click("remove");
            ui.Click("confirm-remove");
            ui.RunUntil(() => !shell.Saving);
            Assert.Empty(Files.Load());
            Assert.Null(shell.Target);
            Assert.NotEmpty(calls);
        }
    }

    [Fact]
    public void LastPageBelongsToTheProfileAcrossRestartsAndReselectReturnsHome()
    {
        var first = Seed();
        var second = Seed("another");
        using (var ui = Mount())
        {
            var shell = Ready(ui);
            Loaded(ui, shell);
            Assert.Equal(Section.Overview, shell.Area);
            ChooseSection(ui, Section.Images);
            Loaded(ui, shell);
            ui.Click($"profile-{second.Id}");
            Loaded(ui, shell);
            Assert.Equal(Section.Overview, shell.Area);
            ChooseSection(ui, Section.Volumes);
            Loaded(ui, shell);
            Assert.True(ui.Await(shell.CloseAsync()));
        }
        using (var ui = Mount())
        {
            var shell = Ready(ui);
            Loaded(ui, shell);
            Assert.Equal(second, shell.Target);
            Assert.Equal(Section.Volumes, shell.Area);
            ui.Click($"profile-{first.Id}");
            Loaded(ui, shell);
            Assert.Equal(Section.Images, shell.Area);
            var session = shell.Engine;
            ui.Click($"profile-{first.Id}");
            Loaded(ui, shell);
            Assert.Equal(Section.Overview, shell.Area);
            Assert.Same(session, shell.Engine);
        }
    }

    [Fact]
    public void AllTerminalPalettesAlsoStyleTheEditor()
    {
        Assert.Equal(TerminalPalette.All.OrderBy(p => p.Name), Appearance.Palettes.OrderBy(p => p.Name));
        Assert.Equal(Appearance.Palettes.Length + 3, Enum.GetValues<Scheme>().Length);
        foreach (var scheme in Enum.GetValues<Scheme>())
        {
            var theme = new Appearance().CodeTheme(Theme.Light, scheme, 14);
            Assert.Equal(theme.Get(TerminalTheme.Background), theme.Get(Fuju.Editor.EditorTokens.Background));
            Assert.Equal(theme.Get(TerminalTheme.Foreground), theme.Get(Fuju.Editor.EditorTokens.Foreground));
        }
    }

    [Fact]
    public void RealTableBoundsAndLocalQuery()
    {
        Seed();
        using var ui = Mount(25000);
        var shell = Ready(ui);
        ViewContainers(ui, shell);
        Loaded(ui, shell);
        ui.Click("group-projects");
        Loaded(ui, shell);
        Assert.Equal(25000, shell.Count);
        Assert.Equal(Inventory.PageSize, shell.Page.Length);
        Assert.InRange(ui.FindAll(n => n.TestIdentifier == "resource-name").Count, 2, 80);
        Capture(ui, "inventory");
        ui.Click("next");
        Assert.Equal(Inventory.PageSize, shell.Offset);
        ui.Click(ui.FindByText(Expected("Name", "名称")));
        Loaded(ui, shell);
        Assert.Equal("api-00000", shell.Page[0].Cells[0]);
        ui.Type("filter", "api-24012");
        Loaded(ui, shell);
        Assert.Single(shell.Page);
        Assert.Equal("api-24012", shell.Page[0].Cells[0]);
        Assert.Equal(3, calls.Count);
        ui.Click(ui.FindByText("api-24012"));
        Assert.NotNull(shell.Selected);
        Assert.Equal(3, calls.Count);
        ui.Click("tab-Evidence");
        ui.RunUntil(() => !shell.Inspecting);
        Assert.Empty(shell.DetailError);
        Assert.DoesNotContain(shell.Facts, f => f.Value.Contains("private"));
        Capture(ui, "detail");
        ui.Click("tab-Logs");
        ui.RunUntil(() => !shell.Inspecting);
        Assert.Empty(shell.DetailError);
        var log = ui.Find<LogView>();
        int reads = calls.Count;
        Assert.InRange(ui.FindAll<TerminalRowsNode>().Count(line => TerminalRow.Join(line.Rows).Contains("healthy output")), 1, 80);
        Capture(ui, "logs");
        ui.Click("log-select");
        Assert.True(log.Selection.HasSelection);
        ui.Click("log-copy");
        var copied = ui.Platform.TestClipboard.Text!;
        Assert.Contains("TOKEN=private", copied);
        Assert.Equal(501, copied.Split('\n').Length);
        ui.Type("log-filter", "HEALTHY");
        ui.RunAnimations();
        Assert.False(log.Selection.HasSelection);
        Assert.Equal(500, log.MatchCount);
        ui.Window.Resize(new Size(1080, 560), 1);
        ui.RunUntilIdle();
        Assert.True(log.Bounds.Height >= 80);
        ui.Click("log-next");
        Assert.Equal(shell.Lines!.KeyAt(1), log.ActiveMatch!.Value.Key);
        Capture(ui, "logs-filtered");
        ui.Focus("lines");
        ui.PressShortcut('a');
        ui.PressShortcut('c');
        Assert.Equal(500, ui.Platform.TestClipboard.Text!.Split('\n').Length);
        Assert.DoesNotContain("TOKEN=private", ui.Platform.TestClipboard.Text);
        ui.Click("log-only");
        ui.RunAnimations();
        Assert.Equal("", log.Filter);
        Assert.Equal("HEALTHY", log.Query);
        ui.Click("log-only");
        ui.Type("log-filter", "absent");
        ui.RunAnimations();
        Assert.Equal(0, log.MatchCount);
        ui.ExpectText(Fuju.Editor.EditorStrings.Current.NoResults).IsVisible();
        Assert.Equal(reads, calls.Count);
        ui.Click("tab-Metrics");
        ui.RunUntil(() => !shell.Inspecting);
        Assert.Contains(shell.Facts, f => f.Value == "1 MiB");
        ui.Window.Resize(new Size(820, 580), 1);
        ui.RunUntilIdle();
        ui.Expect("table").IsAbsent();
        Capture(ui, "narrow");
        ui.Click("dock");
        ui.RunUntil(() => shell.Activities.Length == 0);
        ui.FindByTestId("tasks-empty");
        ui.Expect("disconnect").IsAbsent();
        RetireOnlyWorkspace(ui);
        Assert.Null(shell.Engine);
        Assert.Empty(shell.Page);
        Assert.Empty(shell.Facts);
        Assert.Empty(shell.Activities);
    }

    [Fact]
    public void OnDemandSectionsAndHistory()
    {
        Seed();
        using var ui = Mount();
        var shell = Ready(ui);
        Assert.Equal(Section.Overview, shell.Area);
        Loaded(ui, shell);
        ui.Expect("engine-caption").HasText($"Docker · {UiText.Words.ReadOnly}");
        ui.Expect("overview-access").HasText(UiText.Words.ReadOnly);
        Capture(ui, "overview");
        Assert.Equal(3, shell.Data!.Totals!.Running);
        ChooseSection(ui, Section.Containers);
        Loaded(ui, shell);
        ui.Click("running");
        Loaded(ui, shell);
        Assert.Equal(3, shell.Page.Count(r => r.Container != null));
        ChooseSection(ui, Section.Projects);
        Loaded(ui, shell);
        Assert.Equal(4, Assert.Single(shell.Page).Members!.Length);
        ui.Click(ui.FindByText("store"));
        ui.Click(ui.FindAll(n => n.TestIdentifier == "member")[0]);
        Loaded(ui, shell);
        Assert.Equal(Section.Containers, shell.Area);
        Assert.NotNull(shell.Selected);
        Assert.Equal(3, calls.Count);
        foreach (var section in new[] { Section.Images, Section.Networks, Section.Volumes })
        {
            ChooseSection(ui, section);
            Loaded(ui, shell);
            Assert.Single(shell.Page);
        }
        Assert.Equal(6, calls.Count);
        ui.Click("back");
        Loaded(ui, shell);
        Assert.Equal(Section.Networks, shell.Area);
        ui.Click("forward");
        Loaded(ui, shell);
        Assert.Equal(Section.Volumes, shell.Area);
        ui.PressShortcut('k');
        Assert.Equal(Surface.Commands, shell.Screen);
        ui.Press(Key.Escape);
        Assert.Equal(Surface.Workspace, shell.Screen);
    }

    [Fact]
    public void PodmanAutoConnectsAndReadsItsNativeApi()
    {
        Seed("Podman", SocketKind.Podman);
        using var ui = Mount();
        var shell = Ready(ui);
        ViewContainers(ui, shell);
        Loaded(ui, shell);
        ChooseSection(ui, Section.Pods);
        Loaded(ui, shell);
        Assert.Equal("infra", Assert.Single(shell.Page).Cells[0]);
        Assert.Equal(["/v5.0.0/libpod/info", "/v5.0.0/libpod/containers/json", "/v5.0.0/libpod/pods/json"], calls.ToArray());
    }

    [Fact]
    public void EnterPrefersMatchingCommandOverInventoryFilter()
    {
        Seed();
        using var ui = Mount();
        var shell = Ready(ui);
        ViewContainers(ui, shell);
        Loaded(ui, shell);
        ui.PressShortcut('k');
        ui.Type("command-query", Expected("Settings", "设置"));
        ui.ExpectText(Expected("Filter current list", "筛选当前清单")).IsVisible();
        ui.Press(Key.Enter);
        Assert.Equal(Surface.Settings, shell.Screen);
        Assert.Empty(shell.Query);
        Assert.Equal(3, calls.Count);
    }

    [Fact]
    public void EmptyPageWaitsForFilterBeforeShowingEmptyState()
    {
        Seed();
        using var ui = Mount(0);
        var shell = Ready(ui);
        ViewContainers(ui, shell);
        Loaded(ui, shell);
        ui.ExpectText(Expected("No items in Containers", "暂无容器")).IsVisible();

        // Hold the projection pending without racing the background filter.
        shell.Filtering = true;
        ui.RunUntilIdle();
        ui.ExpectText(Expected("No items in Containers", "暂无容器")).IsAbsent();
        ui.ExpectText(Expected("Loading list…", "正在读取清单…")).IsVisible();
        ui.Type("filter", "missing");
        Loaded(ui, shell);
        ui.ExpectText(Expected("No matching resources", "没有匹配的资源")).IsVisible();
    }

    [Fact]
    public void DockTracksPendingReadsAndDropsFinishedTasks()
    {
        Seed();
        using var handler = new PendingApi("/images/json");
        using var ui = Mount(handler: () => handler);
        var shell = Ready(ui);
        ViewContainers(ui, shell);
        Loaded(ui, shell);
        ChooseSection(ui, Section.Images);
        Assert.True(handler.Sent.Wait(TimeSpan.FromSeconds(3)));
        ui.RunUntil(() => shell.Activities.Length == 1);
        Assert.Equal(Outcome.Running, shell.Activities[0].State);
        Assert.Equal(["images"], shell.Activities.Select(t => t.Target));
        Assert.Equal(shell.Engine!.Lease.Generation, shell.Activities[0].Generation);
        ui.Click("dock");
        ui.Click($"cancel-task-{shell.Activities[0].Id}");
        Assert.True(handler.Canceled.Wait(TimeSpan.FromSeconds(3)));
        ui.RunUntil(() => shell.Activities.Length == 0);
        ui.FindByTestId("tasks-empty");
        Assert.True(shell.Dock);
    }

    sealed class PendingApi(string pendingPath = "/containers/json") : DelegatingHandler(new EngineApi(new(), 0))
    {
        public readonly ManualResetEventSlim Sent = new();
        public readonly ManualResetEventSlim Canceled = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith(pendingPath, StringComparison.Ordinal))
            {
                Sent.Set();
                try { await Task.Delay(Timeout.Infinite, token); }
                finally { Canceled.Set(); }
            }
            return await base.SendAsync(request, token);
        }
    }

    [Fact]
    public void SwitchingProfilesRevokesInFlightReadAndLoadsReplacementOverview()
    {
        Seed();
        var second = Seed("second");
        using var handler = new PendingApi();
        int attempt = 0;
        using var ui = Mount(handler: () => ++attempt == 1 ? handler : new EngineApi(calls, 4));
        var shell = Ready(ui);
        ui.RunUntil(() => shell.Loading);
        Assert.True(handler.Sent.Wait(TimeSpan.FromSeconds(3)));
        var lease = shell.Engine!.Lease;
        ui.Click($"profile-{second.Id}");
        Assert.True(lease.Lifetime.IsCancellationRequested);
        Assert.True(handler.Canceled.Wait(TimeSpan.FromSeconds(3)));
        ui.RunUntilIdle();
        Assert.Equal(second, shell.Target);
        Loaded(ui, shell);
        Assert.Equal(second, shell.Engine!.Lease.Profile);
        Assert.Equal(Section.Overview, shell.Area);
        Assert.Equal(4, shell.Count);
        Assert.Empty(shell.Page);
        Assert.Empty(shell.Error);
    }

    [Fact]
    public void RailVirtualizesSavedConnections()
    {
        var store = new ProfileStore(Path.Combine(directory.FullName, "profiles.json"));
        store.Save(Enumerable.Range(0, 900).Select(i => Profile.ForTarget(new SocketTarget(SocketKind.Docker),
            Path.Combine(directory.FullName, "fixture-" + i), label: $"fixture-{i}")));
        using var ui = Mount();
        var shell = Ready(ui);
        Assert.Equal(900, shell.Profiles.Length);
        Assert.InRange(ui.FindAll(n => n.TestIdentifier?.StartsWith("profile-") == true).Count, 2, 80);
        Loaded(ui, shell);
        var profiles = shell.Profiles;
        ui.Focus($"profile-{profiles[0].Id}");
        ui.Press(Key.End);
        ui.RunAnimations();
        ui.Expect($"profile-{profiles[^1].Id}").IsFocused();
        ui.Press(Key.ArrowUp);
        ui.Expect($"profile-{profiles[^2].Id}").IsFocused();
        ui.Press(Key.Home);
        ui.RunAnimations();
        ui.Expect($"profile-{profiles[0].Id}").IsFocused();
        Assert.Equal(profiles[0], shell.Target);
        Assert.Equal(3, calls.Count);
        ui.Press(Key.ArrowDown);
        ui.Press(Key.Enter);
        Loaded(ui, shell);
        Assert.Equal(profiles[1], shell.Target);
        Assert.InRange(ui.FindAll(n => n.TestIdentifier?.StartsWith("profile-") == true).Count, 2, 80);
        ui.Click("settings");
        ChooseSetting(ui, UiText.Words.Connections);
        Assert.InRange(ui.FindAll(n => n.TestIdentifier?.StartsWith("edit-") == true).Count, 2, 80);
        Loaded(ui, shell);
        Assert.Equal(6, calls.Count);
    }

    [Fact]
    public void EditorPaletteListAndHoverSwatchStayOpaque()
    {
        using var ui = Mount();
        Ready(ui);
        ui.PressShortcut(',');
        ChooseSetting(ui, UiText.Words.Theme);
        ui.Hover("accent-6");
        ui.RunAnimations();
        var bounds = UITest.BoundsOf(ui.FindByTestId("accent-6"));
        var center = ui.Capture()[(int)(bounds.X + bounds.Width / 2), (int)(bounds.Y + bounds.Height / 2)];
        Assert.True(center.G > center.R && center.G > center.B);
        ChooseSetting(ui, UiText.Words.Editor);
        ui.Click("editor-scheme");
        ui.RunUntilIdle();
        var popup = Assert.Single(ui.Window.Popups);
        var surface = popup.TestRenderer.Capture();
        if (Screenshots is { Length: > 0 } path)
        {
            Directory.CreateDirectory(path);
            surface.Save(Path.Combine(path, "editor-palette.png"));
        }
        for (int y = surface.Height / 4; y < surface.Height * 3 / 4; y += 8)
            Assert.Equal(255, surface[surface.Width / 2, y].A);
        ui.Press(Key.Escape);
    }

    [Fact]
    public void SettingsPagesPersistWithoutReconnecting()
    {
        var profile = Seed();
        using var ui = Mount();
        var shell = Ready(ui);
        ui.PressShortcut(',');
        ui.Click("navigation");
        ui.RunUntil(() => !shell.Saving);
        Assert.False(shell.Options.Navigation);
        ui.Click("show-issues");
        ui.RunUntil(() => !shell.Saving);
        Assert.False(shell.Options.ShowIssues);
        ChooseSetting(ui, UiText.Words.Theme);
        ui.Click("accent-6");
        ui.RunUntil(() => !shell.Saving);
        Capture(ui, "settings-theme");
        ChooseSetting(ui, UiText.Words.Fonts);
        Pick(ui, shell, "mono-font", 8);
        ui.RunAnimations();
        ui.Type("mono-font-name", "Test Mono");
        ui.Click("mono-font-apply");
        ui.RunUntil(() => !shell.Saving);
        Capture(ui, "settings-fonts");
        ChooseSetting(ui, UiText.Words.Editor);
        Pick(ui, shell, "editor-scheme", 3);
        Pick(ui, shell, "font-size", 5);
        Capture(ui, "settings-editor");
        ChooseSetting(ui, UiText.Words.ConsoleOptions);
        Pick(ui, shell, "log-scheme", 4);
        Pick(ui, shell, "terminal-scheme", 2);
        Pick(ui, shell, "font-size", 1);
        ui.Click("line-numbers");
        ui.RunUntil(() => !shell.Saving);
        Capture(ui, "settings-console");
        Assert.Equal(new Appearance
        {
            Navigation = false, ShowIssues = false, Accent = 6, MonoFont = "Test Mono",
            EditorScheme = Scheme.Nord, EditorSize = 16, LogScheme = Scheme.Dracula,
            TerminalScheme = Scheme.Dark, ConsoleSize = 12, LineNumbers = true
        }, Files.Preferences());
        ChooseSetting(ui, UiText.Words.Shortcuts);
        ui.FindByText(Expected("Review terminal access (eligible targets only)", "核对终端访问权限（仅限符合条件的目标）"));
        ui.FindByText("S");
        Capture(ui, "settings-shortcuts");
        ChooseSetting(ui, UiText.Words.Connections);
        Capture(ui, "settings-connections");
        ui.Click($"remove-{profile.Id}");
        ui.Click("confirm-remove");
        ui.RunUntil(() => !shell.Saving);
        Assert.Empty(Files.Load());
        Assert.Equal(3, calls.Count);
    }

    [Fact]
    public void InvalidSettingsFallBackToDefaults()
    {
        foreach (var text in new[] { "{", "{\"Accent\":999}", "{\"MonoFont\":null}", "{\"EditorSize\":-4}",
            "{\"LogScheme\":500}", "{\"UiFont\":\"invalid/face\"}", new string('x', 5000) })
        {
            File.WriteAllText(Path.Combine(directory.FullName, "appearance"), text);
            Assert.Equal(new Appearance(), Files.Preferences());
        }
    }

    [Fact]
    public void SocketTransportAgainstIsolatedUnixServer()
    {
        if (!OperatingSystem.IsLinux()) return;
        var p = Seed();
        using var server = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        server.Bind(new UnixDomainSocketEndPoint(p.LocalPath));
        server.Listen();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var token = deadline.Token;
        var fixture = Task.Run(async () =>
        {
            foreach (var body in new[] { "", """{"ApiVersion":"1.45"}""", "[]" })
            {
                using var socket = await server.AcceptAsync(token);
                using var stream = new NetworkStream(socket);
                using var input = new StreamReader(stream);
                calls.Enqueue((await input.ReadLineAsync(token))!);
                while (await input.ReadLineAsync(token) is { Length: > 0 }) { }
                await stream.WriteAsync(Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Length: {body.Length}\r\n\r\n{body}"), token);
            }
        }, token);

        using var ui = UITest.Mount(TestWindow(Files));
        var shell = Ready(ui);
        ViewContainers(ui, shell);
        Loaded(ui, shell);
        ui.Await(fixture);
        Assert.Equal(["HEAD /_ping HTTP/1.1", "GET /version HTTP/1.1", "GET /v1.45/containers/json?all=true HTTP/1.1"],
            calls.ToArray());
        Assert.Empty(shell.Page);
        ui.ExpectText(Expected("No items in Containers", "暂无容器")).IsVisible();
        ui.Expect("engine-caption").HasText("Docker · Unix");
        ChooseSection(ui, Section.Overview);
        ui.Expect("overview-access").HasText(Expected("Direct access", "直接操作"));
        var lease = shell.Engine!.Lease;
        Assert.True(lease.ReadOnly);
        Assert.True(ui.Await(AppWindow.Of(shell).Close()));
        Assert.True(lease.Lifetime.IsCancellationRequested);
    }

    [Fact]
    public void SearchRestoresSummaryAndCompactThemeWithoutNetworkTraffic()
    {
        Seed();
        Files.Save(new Appearance(ThemeMode.Dark, true));
        using var ui = Mount(500);
        var shell = Ready(ui);
        ViewContainers(ui, shell);
        Loaded(ui, shell);
        var table = ui.FindByTestId<TableViewNode<ResourceRow, ResourceRow>>("table");
        Assert.Equal(30, table.RowExtent);
        table.Rows.ScrollToIndex(400);
        ui.RunUntilIdle();
        Assert.InRange(ui.FindAll(n => n.TestIdentifier == "resource-name").Count, 2, 100);
        Capture(ui, "compact");
        ui.PressShortcut('k');
        ui.Type("command-query", "api-00412");
        Capture(ui, "commands");
        ui.Press(Key.Enter);
        Loaded(ui, shell);
        Assert.Equal(Surface.Workspace, shell.Screen);
        Assert.Single(shell.Page, r => r.Container != null);
        ui.Click(ui.FindByText("api-00412"));
        var selected = shell.Selected;
        Assert.NotNull(selected);
        ui.Click("back");
        Assert.Null(shell.Selected);
        ui.Click("forward");
        Assert.Same(selected, shell.Selected);
        Assert.Equal(3, calls.Count);
    }

    sealed class Denied : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("sensitive") });
    }

    [Fact]
    public void FailedConnectHasNoSessionAndKeepsBodiesPrivate()
    {
        Seed();
        using var ui = Mount(handler: () => new Denied());
        var shell = Ready(ui);
        ui.RunUntil(() => !shell.Connecting);
        Assert.Null(shell.Engine);
        Assert.Null(shell.Data);
        Assert.Contains(Expected("denied", "拒绝"), shell.Error);
        ui.Expect("retry-connection").IsVisible();
        ui.Click("edit-connection");
        ui.Expect("path").IsVisible();
        Assert.Empty(ui.FindAllContainingText("sensitive"));
    }

    [Fact]
    public void ProfileEditsPreserveUnrelatedTargetsAndRejectStaleReplacement()
    {
        var p = Seed();
        var other = Profile.ForTarget(new KubeconfigTarget(), Path.Combine(directory.FullName, "not-opened"), "demo");
        Files.Change(null, other);
        var edited = new Profile(p.Id, p.LocalPath, null, p.Target, "changed");
        Files.Change(p, edited);
        Assert.Throws<InvalidOperationException>(() => Files.Change(p, null));
        Assert.Contains(other, Files.Load());
        Assert.Contains(edited, Files.Load());
        using var ui = Mount();
        var shell = Ready(ui);
        Loaded(ui, shell);
        Assert.Equal(edited, shell.Engine!.Lease.Profile);
        Assert.Equal(3, calls.Count);
    }

    [Fact]
    public void TailBoundsAndPreservesRawLines()
    {
        var source = new Diagnostics.Instance("p", Guid.NewGuid(), "c", "c");
        var raw = string.Concat(Enumerable.Repeat("hello\n", 2010)) +
            "-----BEGIN PRIVATE KEY-----\nprivate\n-----END PRIVATE KEY-----\npassword=private\n" +
            "\u001b]52;c;private\a\nhttps://user:private@example.invalid";
        var lines = Tail.Snapshot([new(source, DateTimeOffset.UtcNow, null, Diagnostics.Channel.Combined, raw, null)]);
        Assert.Equal(2000, lines.Count);
        Assert.True(lines.Truncated);
        var keys = Enumerable.Range(0, lines.Count).Select(lines.KeyAt).ToArray();
        Assert.Equal(keys.Order(), keys);
        Assert.Equal(lines.Count, keys.Distinct().Count());
        Assert.Contains(keys.Select(lines.GetText), line => line.Contains("password=private"));
        Assert.Contains(keys.Select(lines.GetText), line => line.Contains('\u001b'));
        var replacement = Tail.Snapshot([new(source, DateTimeOffset.UtcNow, null, Diagnostics.Channel.Combined, "hello", null)]);
        Assert.True(replacement.KeyAt(0) > keys[^1]);
    }

    sealed class EngineApi(ConcurrentQueue<string> calls, int count) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            calls.Enqueue(path);
            var id = path.Split('/').ElementAtOrDefault(3);
            var body = path switch
            {
                "/v5.0.0/libpod/info" => """{"version":{"APIVersion":"5.0.0"} }""",
                "/v5.0.0/libpod/containers/json" => "[]",
                "/v5.0.0/libpod/pods/json" => $$"""[{"Id":"{{new string('a',64)}}","Name":"infra"}]""",
                "/_ping" => "",
                "/version" => """{"ApiVersion":"1.45"}""",
                "/v1.45/containers/json" => "[" + string.Join(",", Enumerable.Range(0, count).Select(Container)) + "]",
                "/v1.45/images/json" => $$"""[{"Id":"{{new string('f',64)}}","RepoTags":["api:local"],"Size":1024}]""",
                "/v1.45/networks" => """[{"Id":"bridge","Name":"bridge","Driver":"bridge"}]""",
                "/v1.45/volumes" => """{"Volumes":[{"Name":"cache","Driver":"local"}]}""",
                _ when path.EndsWith("/json") => $$"""
                    {"Id":"{{id}}","Config":{"Tty":true,"Env":["API_KEY=private"]},
                     "State":{"Status":"running","StartedAt":"2026-01-01T01:02:03Z"} }
                    """,
                _ when path.EndsWith("/logs") => "TOKEN=private\n" + string.Concat(Enumerable.Repeat("healthy output\n", 500)),
                _ when path.EndsWith("/stats") => """{"memory_stats":{"usage":1048576}}""",
                _ => throw new InvalidOperationException()
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }

        static string Container(int i) => $$$"""
            {"Id":"{{{i.ToString("x64")}}}","Names":["/api-{{{i:D5}}}"],"Image":"nginx:latest","State":"{{{(i % 4 == 1 ? "exited" : "running")}}}",
             "Labels":{"com.docker.compose.project":"store","com.docker.compose.service":"api"},
             "Ports":[{"PrivatePort":80,"PublicPort":{{{8080+i}}},"Type":"tcp"}]}
            """;
    }
}
