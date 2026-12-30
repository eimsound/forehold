using System.Net;
using System.Net.Sockets;
using Forehold.Connections;
using Fuju;
using Fuju.Input;
using Fuju.Editor;
using Fuju.Testing;
using Xunit;

namespace Forehold.Desktop.Tests;

[Collection(nameof(DesktopScreenshotCollection))]
public sealed partial class DialogTests : IDisposable
{
    readonly DirectoryInfo root = Directory.CreateTempSubdirectory("editor-");
    string Local(string file) => Path.Combine(root.FullName, file);
    static string? Screenshots => Environment.GetEnvironmentVariable("FOREHOLD_SCREENSHOTS");
#if FUJU_LINUX_TEST
    readonly Fuju.Linux.Typography.LinuxTextSystem? fonts = Screenshots == null ? null : new();
#endif
    EngineUI.SocketFixture? socket;
    bool yamlScreenshots;
    readonly Api api = new();

    public void Dispose()
    {
        socket?.Dispose();
#if FUJU_LINUX_TEST
        fonts?.Dispose();
#endif
        root.Delete(true);
    }

    sealed class Api
    {
        internal int IdentityReads, InventoryReads;
        internal string? Inventory;
        public string? Respond(string path) => path switch
        {
                "/v1.45/containers/json" when ++InventoryReads > 0 => Inventory ?? $$$"""
                    [{"Id":"{{{new string('a', 64)}}}","Names":["/web-1"],"State":"running",
                     "Labels":{"com.docker.compose.project":"store","com.docker.compose.service":"web"}}]
                    """,
                "/v1.45/info" when ++IdentityReads > 0 => """{"ID":"fixture"}""",
                _ => null
        };
    }

    static void Capture(UITest ui, string name)
    {
        if (Screenshots is not { Length: > 0 } path) return;
        Directory.CreateDirectory(path);
        ui.RunAnimations();
        ui.Capture().Save(Path.Combine(path, $"compose-{name}.png"));
    }

    const string Original = """
        # Store development
        name: store
        services:
          web:
            image: demo/web:1.2
            ports:
              - "8080:80"
            depends_on:
              - cache
          cache:
            image: redis:7
        """ + "\n";

    UITest Mount(string yaml = Original, SocketKind kind = SocketKind.Docker)
    {
        socket ??= new EngineUI.SocketFixture(Local("fixture.sock")) { Engine = "fixture", Response = api.Respond };
        var files = new DesktopFiles(root.FullName);
        files.Change(null, Profile.ForTarget(new SocketTarget(kind), Local("fixture.sock"), label: "开发环境"));
        File.WriteAllText(Local("store.yml"), yaml);
        File.WriteAllText(Local("test.env"), "PORT=8080");
        File.WriteAllText(Local("docker"), "#!/bin/sh\ncat > input.txt\nexit 0\n");
        if (OperatingSystem.IsLinux()) File.SetUnixFileMode(Local("docker"), UnixFileMode.UserRead | UnixFileMode.UserExecute);
        return UITest.Mount(TestWindow(files), new TestOptions
        {
            ImageDecoder = new Fuju.Imaging.PngDecoder(),
#if FUJU_LINUX_TEST
            TextSystem = fonts,
#endif
        });
    }

    static void Wait(UITest ui, Shell.ComposeDialog dialog, bool success = true)
    {
        ui.RunUntil(() => dialog.Busy == "");
        ui.RunUntilIdle();
        if (success) Assert.Equal("", dialog.Error);
    }

    Shell.ComposeDialog Setup(UITest ui, bool rebuild = false, bool import = false, bool profile = false)
    {
        var shell = ui.Find<Shell>();
        ui.RunUntil(() => shell.Ready);
        ui.RunUntil(() => !shell.Connecting && !shell.Loading && !shell.Filtering);
        ChooseSection(ui, Section.Projects);
        ui.RunUntil(() => !shell.Loading && !shell.Filtering);
        if (import)
        {
            ui.Window.Resize(new Size(800, 560), 1);
            Capture(ui, "deploy-header");
            ui.Click("compose-import");
            Capture(ui, "import-setup");
            ui.Window.Resize(new Size(1320, 820), 1);
        }
        else
        {
            ui.Click(ui.FindByText("store"));
            ui.Click(rebuild ? "compose-rebuild" : "compose-editor");
        }
        var dialog = ui.Find<Shell.ComposeDialog>();
        ui.Type("yaml-project", "store");
        foreach (var (id, file) in new[] { ("file", "store.yml"), ("env", "test.env"), ("cli", "docker") })
        {
            ui.Click("yaml-" + id);
            ui.AnswerFilePicker(Local(file));
            Wait(ui, dialog);
        }
        if (profile) ui.Type("yaml-profiles", "dev");
        Assert.Equal(0, api.IdentityReads);
        if (yamlScreenshots) Capture(ui, "setup");
        ui.Click("yaml-verify");
        Wait(ui, dialog);
        Assert.Equal(1, api.IdentityReads);
        Assert.Empty(dialog.Error);
        if (yamlScreenshots) Capture(ui, "review");
        return dialog;
    }

    Shell.ComposeDialog Open(UITest ui)
    {
        var dialog = Setup(ui);
        ui.Click("yaml-open");
        Wait(ui, dialog);
        ui.Expect("yaml-code").IsVisible();
        Assert.Same(SyntaxLanguage.Yaml, ui.Find<CodeEditorNode>().Language);
        return dialog;
    }

    [Fact]
    public void EditDiffTestSaveDiscard()
    {
        if (!OperatingSystem.IsLinux()) return;
        yamlScreenshots = true;
        using var ui = Mount();
        var dialog = Open(ui);
        Assert.True(ui.Find<Shell>().Engine!.Lease.ReadOnly);
        ui.ExpectText(Expected("Dry Run", "测试")).IsVisible();
        ui.PressShortcut('f');
        Capture(ui, "find");
        ui.Press(Key.Escape);
        ui.Expect("yaml-code").IsVisible();
        ui.Type("yaml-code", "# updated");
        Assert.True(dialog.Dirty);
        Capture(ui, "edit");
        ui.Click("yaml-diff");
        Wait(ui, dialog);
        ui.ExpectText(Expected("Saved → Current", "已保存 → 当前文本")).IsVisible();
        var diff = ui.Find<DiffEditorNode>();
        Assert.False(diff.Inline);
        Assert.Equal(1, diff.Hunks.Length);
        ui.Focus(diff);
        ui.Press(Key.FromNamed(NamedKey.F7));
        ui.PressShortcut('a');
        ui.PressShortcut('c');
        Assert.Equal(Original, ui.Platform.TestClipboard.Text);
        ui.Press(Key.FromNamed(NamedKey.F6));
        ui.PressShortcut('a');
        ui.PressShortcut('c');
        Assert.Equal(dialog.Draft.Text, ui.Platform.TestClipboard.Text);
        diff.GoToChange(0);
        Capture(ui, "diff");
        ui.Click("yaml-edit");
        ui.Click("yaml-test");
        Capture(ui, "test");
        Wait(ui, dialog);
        Assert.Contains(Expected("Dry run passed", "测试通过"), dialog.Message);
        Assert.Equal(dialog.Draft.Text, File.ReadAllText(Local("input.txt")));
        Assert.Equal(Original, File.ReadAllText(Local("store.yml")));
        ui.Type("yaml-code", "v2");
        Assert.Empty(dialog.Message);
        ui.PressShortcut('s');
        Wait(ui, dialog);
        Assert.False(dialog.Dirty);
        var saved = File.ReadAllText(Local("store.yml"));
        Assert.Equal(dialog.Draft.Text, saved);
        ui.Type("yaml-code", "more");
        ui.Press(Key.Escape);
        Assert.True(dialog.Discard);
        Assert.False(ui.Await(AppWindow.Of(dialog).Close()));
        ui.Click("yaml-continue");
        Assert.False(dialog.Discard);
        ui.Click("yaml-close");
        Capture(ui, "discard");
        ui.Click("yaml-discard");
        Assert.False(ui.Find<Shell>().Saving);
        ui.RunAnimations();
        ui.Expect("yaml-code").IsAbsent();
        Assert.Equal(1, api.IdentityReads);
        Assert.Equal(saved, File.ReadAllText(Local("store.yml")));
    }

    [Fact]
    public void DiagnosisAndNonzeroExitNeverClaimSuccess()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var ui = Mount();
        File.SetUnixFileMode(Local("docker"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.WriteAllText(Local("docker"), "#!/bin/sh\necho private-error >&2\nexit 17\n");
        var dialog = Open(ui);
        ui.Click("yaml-check");
        Wait(ui, dialog);
        Assert.Contains(Expected("syntax passed", "语法检查通过"), dialog.Message);
        dialog.Draft.Text = "services:\n  web: [unterminated\n";
        ui.Press(Key.FromNamed(NamedKey.F8));
        Wait(ui, dialog, false);
        Assert.Contains(Expected("syntax error", "语法错误"), dialog.Error);
        Assert.Equal(1, dialog.Draft.Diagnostics.Length);
        Assert.Equal(dialog.Draft.Length, dialog.Draft.Diagnostics[0].Start);
        Assert.Equal(dialog.Error, dialog.Draft.Diagnostics[0].Note);
        Assert.Equal(dialog.Draft.Length, ui.Find<CodeEditorNode>().Selection.Caret);
        ui.ExpectText(Expected("Error", "错误") + " — " + dialog.Error).IsVisible();
        Capture(ui, "diagnostic");
        dialog.Draft.Insert(0, "# edit\n");
        Assert.True(dialog.Draft.Diagnostics.IsEmpty);
        ui.Click("yaml-test");
        Wait(ui, dialog, false);
        Assert.Contains("17", dialog.Error);
        Assert.DoesNotContain("private", dialog.Error);
        Assert.Empty(dialog.Message);
        Assert.Equal(Original, File.ReadAllText(Local("store.yml")));
        dialog.Draft.Text = Original;
        Assert.False(dialog.Dirty);
        ui.Press(Key.Escape);
        Assert.False(ui.Find<Shell>().Saving);
        ui.RunAnimations();
        ui.Expect("yaml-code").IsAbsent();
    }

    [Fact]
    public void SyntaxCheckCannotPublishAfterEdit()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var ui = Mount(string.Concat(Enumerable.Repeat("- item\n", 100_000)) + "- @");
        var dialog = Open(ui);
        ui.Click("yaml-check");
        dialog.Draft.Text = Original;
        Wait(ui, dialog);
        Assert.True(dialog.Draft.Diagnostics.IsEmpty);
        Assert.Empty(dialog.Message);
    }

    [Fact]
    public void ConflictPreservesDraftAndExportDoesNotOverwrite()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var ui = Mount();
        var dialog = Open(ui);
        ui.Type("yaml-code", "hello");
        string draft = dialog.Draft.Text;
        File.WriteAllText(Local("store.yml"), "external");
        ui.Click("yaml-save");
        Wait(ui, dialog, false);
        Assert.True(dialog.Dirty && dialog.Blocked);
        Assert.Equal(draft, dialog.Draft.Text);
        ui.PressShortcut('s');
        Assert.Equal("external", File.ReadAllText(Local("store.yml")));
        ui.Click("yaml-export");
        ui.AnswerFilePicker(root.FullName);
        Wait(ui, dialog);
        Assert.Contains("store.export.yaml", dialog.Message);
        Assert.Equal(draft, File.ReadAllText(Local("store.export.yaml")));
        ui.Type("yaml-code", "other");
        ui.Click("yaml-export");
        ui.AnswerFilePicker(root.FullName);
        Wait(ui, dialog, false);
        Assert.NotEmpty(dialog.Error);
        Assert.Equal(draft, File.ReadAllText(Local("store.export.yaml")));
    }

    [Fact]
    public void SocketReplacementCannotAuthorizeTestOrSave()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var ui = Mount();
        var dialog = Open(ui);
        ui.Type("yaml-code", "hello");
        File.Move(Local("fixture.sock"), Local("old.sock"));
        using var replacement = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        replacement.Bind(new UnixDomainSocketEndPoint(Local("fixture.sock")));
        ui.Click("yaml-test");
        Wait(ui, dialog, false);
        Assert.NotEmpty(dialog.Error);
        Assert.False(File.Exists(Local("input.txt")));
        ui.Click("yaml-save");
        Wait(ui, dialog, false);
        Assert.NotEmpty(dialog.Error);
        Assert.Equal(Original, File.ReadAllText(Local("store.yml")));
    }

    [Fact]
    public void ConfigTestCannotPublishAcrossRevisions()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var ui = Mount();
        var dialog = Open(ui);
        ui.Click("yaml-test");
        dialog.Draft.Insert(0, "# updated\n");
        Wait(ui, dialog);
        Assert.Empty(dialog.Message);
        Assert.True(dialog.Dirty);
        ui.Click("yaml-test");
        Wait(ui, dialog);
        Assert.Equal(dialog.Draft.Text, File.ReadAllText(Local("input.txt")));
        ui.Click("yaml-save");
        Wait(ui, dialog);
        ui.Click("yaml-close");
        Assert.False(ui.Find<Shell>().Saving);
        ui.RunAnimations();
        Assert.False(dialog.IsMounted);
        Assert.Equal(dialog.Draft.Text, File.ReadAllText(Local("store.yml")));
    }

    [Theory]
    [InlineData("", "services: {}\n")]
    [InlineData("services: {}\n", "")]
    [InlineData("name: 中文", "name: 中文\n")]
    public void SaveFromComparisonUsesDraft(string before, string after)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var ui = Mount(before);
        var dialog = Open(ui);
        dialog.Draft.Text = after;
        ui.Click("yaml-diff");
        Wait(ui, dialog);
        Assert.Equal(1, ui.Find<DiffEditorNode>().Hunks.Length);
        ui.Click("yaml-save");
        Wait(ui, dialog);
        Assert.False(dialog.Dirty);
        ui.Expect("yaml-comparison").IsAbsent();
        Assert.Equal(after, File.ReadAllText(Local("store.yml")));
        Assert.False(File.Exists(Local("input.txt")));
    }

    [Fact]
    public void DiffVirtualizesAndLimitsBothVersions()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var ui = Mount(string.Concat(Enumerable.Repeat("# line\n", 1999)));
        var dialog = Open(ui);
        ui.Window.Resize(new Size(800, 560), 1);
        dialog.Draft.Insert(0, "# header");
        ui.Click("yaml-diff");
        Wait(ui, dialog);
        var diff = ui.Find<DiffEditorNode>();
        Assert.True(diff.Inline);
        Assert.InRange(ui.AccessibleElementOf(diff)!.Children.Count, 1, 100);
        Capture(ui, "narrow");
        ui.Window.Resize(new Size(1320, 820), 1);
        ui.RunUntilIdle();
        Assert.False(diff.Inline);
        ui.Click("yaml-edit");
        dialog.Draft.Insert(0, "\n");
        ui.Click("yaml-diff");
        Wait(ui, dialog, false);
        Assert.Contains(Expected("limited", "上限"), dialog.Error);
        ui.Click("yaml-save");
        Wait(ui, dialog);
        dialog.Draft.Text = Original;
        ui.Click("yaml-diff");
        Wait(ui, dialog, false);
        Assert.Contains(Expected("limited", "上限"), dialog.Error);
    }

    [Fact]
    public void EscapeCancelsActiveTestAndKeepsUnsavedDraft()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var ui = Mount();
        File.SetUnixFileMode(Local("docker"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.WriteAllText(Local("docker"), "#!/bin/sh\ntouch started\nsleep 10\n");
        var dialog = Open(ui);
        ui.Type("yaml-code", "# change");
        ui.Click("yaml-test");
        ui.RunUntil(() => File.Exists(Local("started")));
        ui.Press(Key.Escape);
        Wait(ui, dialog, false);
        Assert.True(dialog.Discard && dialog.Dirty);
        Assert.Contains(Expected("Canceled", "取消"), dialog.Error);
        Assert.Empty(dialog.Message);
        Assert.Equal(Original, File.ReadAllText(Local("store.yml")));
    }

    [Fact]
    public void LostSelectionRejectsFurtherActions()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var ui = Mount();
        var dialog = Open(ui);
        ui.Type("yaml-code", "x");
        var shell = ui.Find<Shell>();
        shell.Selected = null;
        ui.PressShortcut('s');
        Wait(ui, dialog, false);
        Assert.Contains(Expected("expired", "失效"), dialog.Error);
        Assert.Equal(Original, File.ReadAllText(Local("store.yml")));
        Assert.True(dialog.Dirty);
    }

    [Fact]
    public void ApprovalPrecedesOpenAndCannotSurviveRevocation()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var ui = Mount();
        var dialog = Setup(ui);
        File.WriteAllText(Local("store.yml"), "services: {}\n");
        ui.Click("yaml-open");
        Wait(ui, dialog);
        Assert.Equal("services: {}\n", dialog.Draft.Text);
        ui.Type("yaml-code", "unsaved");
        var shell = ui.Find<Shell>();
        // Simulate the host tearing down the slot despite the normal modal close guard.
        var parent = shell.Engine!.Lease;
        shell.Saving = false;
        Assert.True(ui.Await(shell.CloseAsync()));
        Assert.True(parent.Lifetime.IsCancellationRequested);
        ui.PressShortcut('s');
        Wait(ui, dialog, false);
        Assert.Contains(Expected("expired", "失效"), dialog.Error);
        Assert.Equal("services: {}\n", File.ReadAllText(Local("store.yml")));
    }

    static string Replica(int id, string service, string state, string status = "", bool once = false) => $$$"""
        {"Id":"{{{id:x64}}}","Names":["/{{{service}}}-{{{id}}}"],"State":"{{{state}}}","Status":"{{{status}}}","Image":"demo:1",
         "Labels":{"com.docker.compose.project":"store","com.docker.compose.service":"{{{service}}}","com.docker.compose.oneoff":"{{{once}}}"}}
        """;

    [Fact]
    public void RebuildShowsFailedServicesAndSiblingsWithoutDispatch()
    {
        if (!OperatingSystem.IsLinux()) return;
        api.Inventory = "[" + string.Join(",", Replica(1, "web", "running", "Up (healthy)"),
            Replica(2, "web", "running", "Up (unhealthy)"), Replica(3, "web", "exited", once: true),
            Replica(4, "cache", "running"), Replica(5, "cache", "dead", once: true),
            Replica(6, "worker", "exited", "Exited (1)"), Replica(7, "Web", "running")) + "]";
        using var ui = Mount();
        var dialog = Setup(ui, rebuild: true);
        ui.Expect("impact-services").IsAbsent();
        ui.Click("yaml-open");
        Wait(ui, dialog);
        ui.ExpectText(Expected("Rebuild impact preview", "重建影响预览")).IsVisible();
        ui.Expect("impact-service-cache").IsAbsent();
        ui.Expect("impact-service-Web").IsAbsent();
        ui.ExpectText($"{1:x64}").IsVisible();
        ui.ExpectText($"{2:x64}").IsVisible();
        ui.ExpectText($"{3:x64}").IsAbsent();
        ui.ExpectText("demo:1 · Up (healthy)").IsVisible();
        ui.ExpectText("demo:1 · Up (unhealthy)").IsVisible();
        Capture(ui, "impact");
        ui.Click("impact-service-worker");
        ui.ExpectText($"{6:x64}").IsVisible();
        ui.Window.Resize(new Size(800, 560), 1);
        Capture(ui, "impact-narrow");
        ui.Window.Resize(new Size(1320, 820), 1);
        ui.Expect("impact-yaml").IsAbsent();
        ui.Expect("compose-confirm").IsAbsent();
        ui.Expect("compose-trust").IsAbsent();
        ui.Click("impact-service-web");
        ui.Click("impact-yaml");
        ui.RunUntilIdle();
        Assert.Equal(Original.IndexOf("  web:", StringComparison.Ordinal), ui.Find<CodeEditorNode>().Selection.Caret);
        ui.Click("compose-impact");
        Wait(ui, dialog);
        ui.Click("impact-test");
        Wait(ui, dialog);
        Assert.Equal(Original, File.ReadAllText(Local("input.txt")));
        Assert.Equal(Original, File.ReadAllText(Local("store.yml")));
        ui.Click("compose-impact");
        Wait(ui, dialog);
        ui.Click($"impact-container-{1:x64}");
        var shell = ui.Find<Shell>();
        ui.RunUntil(() => !shell.Filtering && shell.Area == Section.Containers);
        Assert.Equal($"{1:x64}", shell.Selected?.Id);
        Assert.True(shell.Engine!.Lease.ReadOnly);
        Assert.Equal(1, api.IdentityReads);
        Assert.Equal(1, api.InventoryReads);
    }

    [Fact]
    public void RebuildRequiresAnObservedFailure()
    {
        if (!OperatingSystem.IsLinux()) return;
        api.Inventory = "[" + Replica(1, "web", "running") + "," + Replica(2, "web", "dead", once: true) + "]";
        using var ui = Mount();
        Open(ui);
        ui.Expect("compose-impact").IsDisabled();
        Assert.False(File.Exists(Local("input.txt")));
    }

    [Fact]
    public void RebuildUsesNewLocationsAfterSaveAndRechecksBeforeDryRun()
    {
        if (!OperatingSystem.IsLinux()) return;
        api.Inventory = "[" + Replica(1, "web", "exited") + "]";
        using var ui = Mount();
        var dialog = Open(ui);
        ui.Click("compose-impact");
        Wait(ui, dialog);
        ui.Expect("impact-yaml").IsVisible();
        ui.Click("impact-back");
        dialog.Draft.Text = "services: {}\n";
        ui.Click("yaml-save");
        Wait(ui, dialog);
        ui.Click("compose-impact");
        Wait(ui, dialog);
        ui.Expect("impact-yaml").IsAbsent();
        ui.ExpectText($"{1:x64}").IsVisible();
        File.AppendAllText(Local("store.yml"), "# changed");
        ui.Click("impact-test");
        Wait(ui, dialog, false);
        Assert.True(dialog.Blocked);
        ui.Expect("compose-impact").IsDisabled();
        Assert.False(File.Exists(Local("input.txt")));
    }

    [Fact]
    public void RebuildVirtualizesAndRejectsStaleSelection()
    {
        if (!OperatingSystem.IsLinux()) return;
        api.Inventory = "[" + string.Join(",", Enumerable.Range(1, 1000)
            .Select(i => Replica(i, i <= 500 ? "api" : "worker" + i, "restarting"))) + "]";
        using var ui = Mount();
        var dialog = Open(ui);
        dialog.Draft.Insert(0, "# edit");
        ui.Expect("compose-impact").IsDisabled();
        dialog.Draft.Text = Original;
        ui.Click("compose-impact");
        Wait(ui, dialog);
        ui.Expect("impact-service-api").IsVisible();
        ui.Expect("impact-service-worker999").IsAbsent();
        ui.Expect($"impact-container-{500:x64}").IsAbsent();
        ui.Find<Shell>().Selected = null;
        ui.Click("impact-test");
        ui.Expect("yaml-run").IsAbsent();
        Assert.Contains(Expected("expired", "失效"), dialog.Error);
        Assert.Equal(1, api.InventoryReads);
        Assert.False(File.Exists(Local("input.txt")));
    }

    [Theory]
    [InlineData("", 0)]
    [InlineData("services: {'web': {}, cache: {}}", 1)]
    [InlineData("services: {web: {}, web: {}}", 0)]
    [InlineData("services: {web: {}}\nservices: {}", 0)]
    [InlineData("x: {services: {web: {}}}", 0)]
    [InlineData("services: {web: [", 0)]
    [InlineData("services: {web: {}}\n---\nother: true", 0)]
    public void RebuildLocatesOnlyUnambiguousServiceKeys(string text, int line) =>
        Assert.Equal(line, Shell.ComposeDialog.ServiceLines(text, default).GetValueOrDefault("web"));

    [Fact]
    public void ChangedBaselineCannotAuthorizePreview()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var ui = Mount();
        var dialog = Open(ui);
        ui.Click("compose-actions");
        File.AppendAllText(Local("store.yml"), "# changed");
        ui.Click("compose-Start-project");
        Wait(ui, dialog, false);
        Assert.True(dialog.Blocked);
        Assert.Empty(socket!.Writes);
        Assert.False(File.Exists(Local("input.txt")));
        ui.Expect("compose-confirm").IsAbsent();
    }

    [Theory]
    [InlineData("Restart-project", "restart", false)]
    [InlineData("Stop-service-web", "stop", true)]
    public void LifecycleRequiresSeparatePreviewAndConfirmation(string action, string verb, bool cancel)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var ui = Mount();
        var id = EngineUI.SocketFixture.Id;
        File.SetUnixFileMode(Local("docker"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.WriteAllText(Local("docker"), $$$$"""
            #!/bin/sh
            dir=${0%/*}
            case "$3 $4" in
              "info "*) echo fixture ;;
              "compose version") echo 2.40 ;;
              "compose "*) cat > input.txt; echo '{"name":"store","services":{"web":{}}}' ;;
              "ps "*) echo '{{{{id}}}}' ;;
              "container inspect") printf '[{"Id":"{{{{id}}}}","Name":"/store-web-1","State":{"Status":"running"},"Config":{"Labels":{"com.docker.compose.project":"store","com.docker.compose.service":"web","com.docker.compose.oneoff":"False","com.docker.compose.project.config_files":"%s/store.yml","com.docker.compose.project.working_dir":"%s"}}}]' "$dir" "$dir" ;;
              "container "*) echo "$4 $5" >> submitted; if [ "$4" = stop ]; then sleep 20; fi ;;
              *) exit 7 ;;
            esac
            """);
        var dialog = Open(ui);
        ui.Click("compose-actions");
        ui.Click("compose-" + action);
        Wait(ui, dialog);
        Assert.False(File.Exists(Local("input.txt")));
        ui.Expect("compose-targets").IsVisible();
        ui.ExpectText(id).IsVisible();
        Assert.False(File.Exists(Local("submitted")));
        ui.Click("compose-confirm");
        if (cancel)
        {
            ui.RunUntil(() => File.Exists(Local("submitted")));
            ui.Click("compose-cancel");
        }
        Wait(ui, dialog, !cancel);
        if (cancel) Assert.Contains(Expected("unknown", "未知"), dialog.Error);
        else Assert.NotEmpty(dialog.Message);
        ui.Expect("compose-confirm").IsAbsent();
        Assert.Equal(verb + " " + id, Assert.Single(File.ReadAllLines(Local("submitted"))));
        Assert.Empty(socket!.Writes);
        Assert.True(ui.Find<Shell>().Engine!.Lease.ReadOnly);
        ui.Click("compose-editor-back");
        ui.Expect("yaml-code").IsVisible();
    }
}
