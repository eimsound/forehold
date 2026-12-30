using Forehold.Clusters;
using Forehold.Connections;
using Forehold.Desktop.Cluster;
using Fuju;
using Fuju.Accessibility;
using Fuju.Editor;
using Fuju.Platform;
using Fuju.Testing;
using Fuju.Theming;
using Xunit;

namespace Forehold.Desktop.Tests.ClusterUI;

public sealed partial class Interactions
{
    static void OpenCreate(UITest ui, Shell.WorkloadDialog dialog)
    {
        var editor = ui.Find<CodeEditorNode>();
        ui.Click("workload-create");
        Assert.False(dialog.Busy);
        Assert.Empty(dialog.Error);
        Assert.Null(dialog.Preview);
        Assert.Same(editor, ui.Find<CodeEditorNode>());
        Assert.Empty(ui.FindAll(n => n is DiffEditorNode));
        ui.Expect("workload-back").IsAbsent();
        CheckCallout(ui, "workload-create", "workload-confirm", Expected("Confirm creation?", "确认创建？"));
    }

    static void CheckCallout(UITest ui, string anchor, string confirm, string? question = null)
    {
        question ??= Expected("Confirm changes?", "确认修改？");
        var callout = ui.FindByRole(SemanticRole.Dialog, question);
        Assert.Same(ui.FindByTestId(confirm), Assert.Single(ui.Within(callout).FindAllByRole(SemanticRole.Button)));
        ui.Expect(confirm).IsEnabled().HasText(Expected("Confirm", "确认"));
        ui.Expect(confirm + "-question").IsFocused().HasText(question);
        ui.RunAnimations();
        var popup = Assert.Single(ui.Window.Popups);
        Assert.Equal(PopupSide.Above, popup.Placement.Side);
        var button = UITest.BoundsOf(ui.FindByTestId(anchor));
        var bounds = popup.Placement.Bounds;
        Assert.InRange(button.Y - bounds.Bottom, 1, 10);
        Assert.InRange(Math.Abs(button.X + button.Width / 2 - bounds.X - bounds.Width / 2), 0, 1);
        Assert.InRange(bounds.Right, 0, ui.Window.Size.Width);
        Assert.InRange(bounds.Width, 140, 240);
        Assert.InRange(bounds.Height, 70, 130);

        // Near the tip only the pointer should be opaque, with shadow on either side.
        var surface = popup.TestRenderer.Capture();
        int x = (int)(button.X + button.Width / 2 + ui.Window.Origin.X - popup.Origin.X);
        int y = (int)(bounds.Bottom + ui.Window.Origin.Y - popup.Origin.Y) - 3;
        Assert.True(surface[x, y].A > 220);
        Assert.True(surface[x - 6, y].A < 160 && surface[x + 6, y].A < 160);
    }

    static void ShotCallout(UITest ui, string name)
    {
        if (Shots is not { Length: > 0 } path) return;
        ui.RunAnimations();
        // Native popups render separately. Composite the two captured surfaces at their screen origins.
        var window = ui.Capture();
        var popup = Assert.Single(ui.Window.Popups);
        var image = popup.TestRenderer.Capture();
        int left = (int)(popup.Origin.X - ui.Window.Origin.X), top = (int)(popup.Origin.Y - ui.Window.Origin.Y);
        Assert.Equal((800, 560), (window.Width, window.Height));
        for (int y = 0; y < image.Height; y++)
        for (int x = 0; x < image.Width; x++)
        {
            if (x + left < 0 || x + left >= window.Width || y + top < 0 || y + top >= window.Height) continue;
            int src = (y * image.Width + x) * 4, dst = ((y + top) * window.Width + left + x) * 4;
            for (int c = 0; c < 4; c++)
                window.Bytes[dst + c] = (byte)(image.Bytes[src + c] + window.Bytes[dst + c] * (255 - image.Bytes[src + 3]) / 255);
        }
        window.Save(Path.Combine(path, $"cluster-{name}.png"));
    }

    [Fact]
    public void WorkloadCreateClusterScopedNodeWithSelectedNamespace()
    {
        using var session = new Session();
        using var ui = MountNode(session, out var io, out var shell);
        var dialog = AllowWorkload(ui, shell, "Create");
        Assert.DoesNotContain("namespace:", dialog.Draft!.Text);
        ui.Expect("workload-status").HasText("");
        ui.Expect("workload-file").IsEnabled();
        ui.Expect("workload-preview").IsEnabled();
        ui.Click("workload-preview");
        Wait(ui, () => !dialog.Busy);
        ui.Expect("workload-status").HasText(Expected("Dry run passed.", "预演通过。"));
        Assert.Empty(io.Submitted);
        OpenCreate(ui, dialog);
        ui.Click("workload-confirm");
        Wait(ui, () => !shell.Saving);
        Assert.Equal(WorkloadAction.Create, Assert.Single(io.Submitted));
        Assert.Contains("Node example-node ·", shell.Notice);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WorkloadCreateKeyboardConfirmation(bool dark)
    {
        Files.Save(new Appearance(dark ? ThemeMode.Dark : ThemeMode.Light));
        using var api = new PodStreamFixture(Path.Combine(dir.FullName, "config"));
        var server = new Controllers { Empty = true };
        using var ui = Workloads(api, server, out var s);
        var dialog = AllowWorkload(ui, s, "Create");
        var before = api.Requests.Count;
        OpenCreate(ui, dialog);
        ui.Press(Key.Escape);
        ui.Expect("workload-confirm").IsAbsent();
        OpenCreate(ui, dialog);
        ui.Window.Click(UITest.CenterOf(ui.FindByTestId("workload-code")));
        ui.Expect("workload-confirm").IsAbsent();
        OpenCreate(ui, dialog);
        Assert.Equal(before, api.Requests.Count);
        ShotCallout(ui, dark ? "workload-create-dark" : "workload-create-light");
        ui.Press(Key.Enter);
        ui.Press(Key.Space);
        ui.Expect("workload-confirm-question").IsFocused();
        Assert.Empty(server.Mutations);
        Assert.Equal(0, server.Writes);
        ui.Press(Key.Tab);
        ui.Expect("workload-confirm").IsFocused();
        ui.Press(Key.Enter);
        Wait(ui, () => !s.Saving);
        Assert.Equal(1, server.Writes);
        Assert.DoesNotContain("dryRun", Assert.Single(server.Mutations).Request);
    }

    [Fact]
    public void WorkloadCreateFileReplacementIsUndoable()
    {
        using var api = new PodStreamFixture(Path.Combine(dir.FullName, "config"));
        var server = new Controllers { Empty = true };
        using var ui = Workloads(api, server, out var s);
        var dialog = AllowWorkload(ui, s, "Create");
        var draft = dialog.Draft!;
        draft.Insert(0, "# edits\n");
        var edited = draft.Text;
        ui.Click("workload-file");
        ui.CancelFilePicker();
        Wait(ui, () => !dialog.Busy);
        Assert.Equal(edited, draft.Text);
        var path = Path.Combine(dir.FullName, "fixture.yaml");
        File.WriteAllBytes(path, [0xff]);
        ui.Click("workload-file");
        ui.AnswerFilePicker(path);
        Wait(ui, () => !dialog.Busy);
        Assert.NotEmpty(dialog.Error);
        Assert.Equal(edited, draft.Text);
        File.WriteAllText(path, "# new\r\n");
        ui.Click("workload-file");
        ui.AnswerFilePicker(path);
        Wait(ui, () => !dialog.Busy);
        Assert.Equal(edited, draft.Text);
        ui.Press(Key.Escape);
        ui.Expect("workload-replace").IsAbsent();
        Assert.Equal(edited, draft.Text);
        ui.Click("workload-file");
        ui.AnswerFilePicker(path);
        Wait(ui, () => !dialog.Busy);
        ui.Click("workload-replace");
        Assert.Equal("# new\n", draft.Text);
        ui.Expect("workload-code").IsFocused();
        Assert.True(draft.Undo());
        Assert.Equal(edited, draft.Text);
        Assert.Empty(server.Mutations);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WorkloadCreateValidationAndDeniedCheckReturnToEditor(bool submit)
    {
        using var api = new PodStreamFixture(Path.Combine(dir.FullName, "config"));
        var server = new Controllers { Empty = true, Denied = true };
        using var ui = Workloads(api, server, out var s);
        var dialog = AllowWorkload(ui, s, "Create");
        var draft = dialog.Draft!;
        var yaml = draft.Text;
        void Check()
        {
            if (submit)
            {
                OpenCreate(ui, dialog);
                Assert.True(draft.Diagnostics.IsEmpty);
                Assert.Empty(server.Mutations);
                ui.Click("workload-confirm");
            }
            else ui.Click("workload-preview");
            Wait(ui, () => !dialog.Busy);
            ui.Expect("workload-confirm").IsAbsent();
            Assert.Null(dialog.Preview);
            Assert.Empty(ui.FindAll(n => n is DiffEditorNode));
        }

        draft.Text = "metadata: [";
        Check();
        ui.Expect("workload-code").IsFocused();
        Assert.False(draft.Diagnostics.IsEmpty);
        Assert.Empty(server.Mutations);

        draft.Text = yaml;
        Assert.True(draft.Diagnostics.IsEmpty);
        Check();
        Assert.Equal(UiText.Words.PermissionDenied, dialog.Error);
        ui.Expect("workload-status").HasText(dialog.Error);
        ui.Expect("workload-preview").IsEnabled();
        if (!submit) Shot(ui, "workload-create-denied");
        Assert.Equal(yaml, draft.Text);
        Assert.Single(server.Mutations);
        Assert.Equal(submit ? 1 : 0, server.WriteAttempts);
        Assert.Equal(0, server.Writes);
        draft.Insert(0, "# edited\n");
        ui.RunUntilIdle();
        ui.Expect("workload-status").HasText("");
        ui.Click("workload-abort");
        ui.Click("workload-discard");
        Assert.False(s.Saving);
    }

    sealed partial class Fixture : IWorkloadIO
    {
        internal readonly TaskCompletionSource Checked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TimeSpan Lifetime = TimeSpan.FromMinutes(1);
        internal int Checks, Prepares, Discards;
        internal string Name = "example-deployment";
        internal bool IncludeYaml;
        internal string? CheckedYaml;

        public Task<(State, WorkloadDiff?)> PreviewWorkloadAsync(WorkloadAction action, ManifestTarget? target, string yaml)
            => CheckDraft(yaml, false);

        public Task<(State, WorkloadDiff?)> PrepareWorkloadAsync(WorkloadAction action, ManifestTarget? target, string yaml)
            => CheckDraft(yaml, true);

        async Task<(State, WorkloadDiff?)> CheckDraft(string yaml, bool prepare)
        {
            if (prepare) Interlocked.Increment(ref Prepares);
            CheckedYaml = yaml;
            Interlocked.Increment(ref Checks);
            await Checked.Task;
            return (State.Ok, new(new ManifestTarget
            {
                Group = "apps", Version = "v1", Resource = "deployments", Kind = "Deployment",
                Namespace = "demo", Name = Name
            }, "", prepare && !IncludeYaml ? "" : yaml, DateTimeOffset.UtcNow + Lifetime, () =>
            {
                Confirms++;
                return Task.FromResult<(State, ManifestTarget?)>((State.Submitted, null));
            }, () => Interlocked.Increment(ref Discards)));
        }
    }

    static Shell.WorkloadDialog StartCreate(UITest ui, Shell s, Fixture io)
    {
        var browser = new ClusterBrowser(io, new(Workloads: new("demo", Create: true)), null, TimeProvider.System);
        s.ActivateBrowser(browser, "demo");
        ui.RunUntilIdle();
        ui.Click("nav-Deployment");
        Idle(ui, s);
        ui.Click("workload-Create");
        return ui.Find<Shell.WorkloadDialog>();
    }

    [Theory]
    [InlineData("edit")]
    [InlineData("escape")]
    [InlineData("outside")]
    [InlineData("target")]
    [InlineData("grant")]
    [InlineData("session")]
    [InlineData("scope")]
    public void WorkloadCreateDismissalKeepsEdits(string reason)
    {
        using var session = new Session();
        var io = Transport(session);
        using var ui = Mount(out var s);
        var dialog = StartCreate(ui, s, io);
        var draft = dialog.Draft!;
        ui.Type("# keep\n");
        var edited = draft.Text;
        Assert.Contains("# keep", edited);
        ui.Focus(ui.FindByTestId("workload-create"));
        ui.Press(Key.Enter);
        ui.Expect("workload-confirm").IsEnabled();
        ui.Expect("workload-confirm-question").IsFocused();
        Assert.False(dialog.Busy);
        switch (reason)
        {
            case "edit": draft.Text = edited = "# revised\n" + edited; break;
            case "escape": ui.Press(Key.Escape); break;
            case "outside": ui.Window.Click(UITest.CenterOf(ui.FindByTestId("workload-code"))); break;
            case "target": s.Target = null; break;
            case "scope": s.ScopeName = "other"; break;
            case "grant": s.Browser = new ClusterBrowser(io, default, null, TimeProvider.System); break;
            case "session": session.Invalidate(io.Lease); break;
        }
        // A dismissed flyout must leave input and accessibility immediately.
        // Its native window survives until Fuju's exit animation has finished.
        Wait(ui, () => ui.Host.OpenPopupHosts.Count == 0);
        ui.Expect("workload-confirm").IsAbsent();
        ui.RunAnimations();
        Assert.Empty(ui.Window.Popups);
        Assert.Same(dialog, ui.Find<Shell.WorkloadDialog>());
        Assert.Equal(edited, draft.Text);
        Assert.Equal(0, io.Checks);
        Assert.Equal(0, io.Discards);
        Assert.Equal(0, io.Confirms);
        if (reason == "scope")
        {
            ui.Expect("workload-status").HasText(UiText.Words.ListExpired);
            ui.Expect("workload-preview").IsDisabled();
            ui.Expect("workload-file").IsDisabled();
        }
        if (reason is "target" or "grant" or "session" or "scope") ui.Expect("workload-create").IsDisabled();
        else if (reason != "edit") ui.Expect("workload-create").IsFocused();
    }

    [Fact]
    public void WorkloadCreateDryRunDiscardsAndCanRepeat()
    {
        using var session = new Session();
        var io = Transport(session);
        using var ui = Mount(out var s);
        var dialog = StartCreate(ui, s, io);
        var draft = dialog.Draft!;
        draft.Insert(0, "# exact draft\n");
        ui.DoubleClick(ui.FindByTestId("workload-preview"));
        Wait(ui, () => io.Checks > 0);
        ui.Expect("workload-preview").IsDisabled();
        ui.Expect("workload-create").IsDisabled();
        ui.Expect("workload-confirm").IsAbsent();
        Assert.True(ui.Find<CodeEditorNode>().IsReadOnly);
        io.Checked.SetResult();
        for (int i = 1; i <= 3; i++)
        {
            if (i > 1) ui.Click("workload-preview");
            Wait(ui, () => !dialog.Busy);
            Assert.Equal(draft.Text, io.CheckedYaml);
            Assert.Equal(i, io.Checks);
            Assert.Equal(0, io.Prepares);
            Assert.Equal(i, io.Discards);
            Assert.Equal(0, io.Confirms);
            Assert.Null(dialog.Preview);
            Assert.Empty(ui.Window.Popups);
            Assert.Empty(ui.FindAll(n => n is DiffEditorNode));
            Assert.False(ui.Find<CodeEditorNode>().IsReadOnly);
            ui.Expect("workload-status").HasText(Expected("Dry run passed.", "预演通过。"));
            if (i == 2)
            {
                draft.Insert(0, "# revised\n");
                ui.RunUntilIdle();
                ui.Expect("workload-status").HasText("");
            }
        }
        session.Invalidate(io.Lease);
        Wait(ui, () => dialog.Error == UiText.Words.EditorConnectionExpired);
        ui.Expect("workload-status").HasText(dialog.Error);
        ui.Expect("workload-preview").IsDisabled();
        ui.Expect("workload-create").IsDisabled();
    }

    [Theory]
    [InlineData(false, "edit")]
    [InlineData(false, "session")]
    [InlineData(false, "expired")]
    [InlineData(true, "edit")]
    [InlineData(true, "target")]
    [InlineData(true, "session")]
    [InlineData(true, "expired")]
    [InlineData(true, "identity")]
    [InlineData(true, "yaml")]
    public void WorkloadCreateDropsStaleCheck(bool submit, string reason)
    {
        using var session = new Session();
        var io = Transport(session);
        using var ui = Mount(out var s);
        var dialog = StartCreate(ui, s, io);
        if (submit) ui.Click("workload-create");
        ui.Click(submit ? "workload-confirm" : "workload-preview");
        Wait(ui, () => io.Checks > 0);
        Assert.True(dialog.Busy);
        ui.Expect("workload-confirm").IsAbsent();
        ui.Expect("workload-create").IsDisabled();
        switch (reason)
        {
            case "edit": dialog.Draft!.Insert(0, "# revised\n"); break;
            case "target":
                var target = s.Target;
                s.Target = null;
                ui.RunUntilIdle();
                s.Target = target;
                break;
            case "session": session.Invalidate(io.Lease); break;
            case "identity": io.Name = "different"; break;
            case "yaml": io.IncludeYaml = true; break;
            case "expired": io.Lifetime = TimeSpan.Zero; break;
        }
        io.Checked.SetResult();
        Wait(ui, () => !dialog.Busy);
        Assert.Null(dialog.Preview);
        Assert.Equal(1, io.Checks);
        Assert.Equal(submit ? 1 : 0, io.Prepares);
        Assert.True(io.Discards > 0);
        Assert.Equal(0, io.Confirms);
        ui.Expect("workload-confirm").IsAbsent();
        ui.Expect("workload-status").HasText(dialog.Error);
        if (!submit && reason == "expired")
        {
            Assert.NotEmpty(dialog.Error);
            ui.Expect("workload-preview").IsEnabled();
            Assert.False(ui.Find<CodeEditorNode>().IsReadOnly);
        }
    }
}
