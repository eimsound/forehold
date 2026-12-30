using Forehold.Application;
using Fuju.Accessibility;
using Fuju.Editor;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    static string ImportTitle => Chinese ? "导入 Compose…" : "Import Compose…";
    Node ComposeEntry(ResourceRow row)
    {
        if (ComposeSupport is not { } access) return ProjectReference(row);
        return access.ShowReference ? Column(ComposeButtons(row), ProjectReference(row)).Gap(6) : ComposeButtons(row);
    }

    void ImportCompose()
    {
        if (Loading || ComposeSupport?.Import != true) return;
        ShowCompose(new("", []), false, false, importing: true);
    }

    void ShowCompose(ResourceRow row, bool failed, bool rebuild, bool importing = false)
    {
        if (!IsActiveWorkspace || Saving || Screen != Surface.Workspace ||
            !(Area == Section.Projects || Area == Section.Containers && !importing && row.Entries != null && Page.Contains(row)) ||
            Engine is not { } engine || WindowHost is not { } host || ComposeSupport is not { } access ||
            (importing ? !access.Import || Loading : !ReferenceEquals(Selected, row))) return;

        OpenCompose(engine.Lease, row, failed, rebuild, importing, () => ComposeFactory(this, engine));
    }

    void OpenNodeCompose()
    {
        if (Saving || NativeLease is not { } lease || !IsActiveWorkspace) return;
        OpenCompose(lease, new("", []), false, false, true, () => NodeCompose(lease));
    }

    void OpenCompose(Connections.SessionLease lease, ResourceRow row, bool failed, bool rebuild, bool importing,
        Func<IComposeHost> create)
    {
        if (WindowHost is not { } host) return;
        // Keep the modal alive to display revocation even if the inventory row disappears.
        var owner = new Scope(null);
        IComposeHost? adapter = null;
        Saving = true;
        try
        {
            adapter = create();
            owner.Run(() => host.ShowOverlay(new ComposeDialog(this, lease, row, failed, rebuild,
                importing, owner, adapter), modal: true));
        }
        catch
        {
            adapter?.Dispose();
            owner.Dispose();
            Saving = false;
            throw;
        }
    }

    internal sealed partial class ComposeDialog(Shell shell, Connections.SessionLease lease, ResourceRow row,
        bool hasFailures, bool rebuild, bool importing, Scope owner, IComposeHost host) : ModalDialog
    {
        enum Stage { Setup, Review, Edit, Actions, Impact, Deploy }
        [State] private partial Stage Page { get; set; }
        [State] internal partial string Busy { get; set; } = "";
        [State] internal partial string Error { get; set; } = "";
        [State] internal partial string Message { get; set; } = "";
        [State] private partial string EditPath { get; set; } = "";
        [State] private partial string SelectedPath { get; set; } = "";
        [State] private partial string DirectoryPath { get; set; } = "";
        [State] private partial string EnvironmentPath { get; set; } = "";
        [State] private partial string DockerPath { get; set; } = "";
        [State] private partial string Project { get; set; } = "";
        [State] private partial string Profiles { get; set; } = "";

        CancellationTokenRegistration expiration;
        CancellationTokenSource? work;
        ComposeReview review = null!;
        ComposeBaseline document = null!;
        string ActionBinding => review.ActionBinding;
        bool revoked;
        internal CodeDocument Draft { get; private set; } = null!;

        readonly ResourceRow? selection = importing ? shell.Selected : row;
        readonly Section origin = shell.Area;
        bool Current => !revoked && IsMounted && host.Current && shell.IsActiveWorkspace && (shell.NativeLease == lease || shell.Area == origin) &&
            shell.Screen == Surface.Workspace && shell.ActivityLease == lease &&
            SameConnection(shell.Target, lease.Profile) && ReferenceEquals(shell.Selected, selection) &&
            !lease.Lifetime.IsCancellationRequested;

        void Check()
        {
            if (!Current) throw new OperationCanceledException();
        }

        protected override void OnRelease()
        {
            revoked = true;
            _ = work?.CancelAsync();
            expiration.Dispose();
            EndActions();
            if (Draft != null) Draft.TextChanged -= DraftChanged;
            shell.Saving = false;
        }

        protected override void OnUnmount()
        {
            base.OnUnmount();
            host.Dispose();
            owner.Dispose();
        }

        void Close() => CloseOverlay();

        Node CancelButton()
        {
            var request = work;
            return Button(Words.Cancel, () =>
            {
                if (request != null && request == work && !savingFile) _ = request.CancelAsync();
            });
        }

        async Task Run(string label, Func<CancellationToken, Task> operation)
        {
            if (work != null || !IsMounted) return;
            using var request = work = CancellationTokenSource.CreateLinkedTokenSource(Unmounted, lease.Lifetime);
            int? version = Draft?.Version;
            Busy = label;
            Error = Message = "";
            try
            {
                Check();
                await operation(request.Token);
            }
            catch (Exception e)
            {
                if (!IsMounted) return;
                var failure = host.Describe(e, Page == Stage.Actions);
                if (Page >= Stage.Edit && failure.BlocksBaseline) Blocked = true;
                else if (Current && version != Draft?.Version) return;
                Error = Current ? failure.Message : Words.EditorConnectionExpired;
            }
            finally
            {
                if (work == request)
                {
                    work = null;
                    if (IsMounted)
                    {
                        Busy = "";
                        if (!Current && Report == null && Outcome == null) ExpireReview();
                    }
                }
            }
        }

        Task Pick(string title, Action<string> selected, bool folder = false, bool yaml = false) =>
            Run(Words.Selecting, async token =>
            {
                if (host is not IComposeFiles files) return;
                var path = await files.PickAsync(title, folder, yaml, token);
                token.ThrowIfCancellationRequested();
                Check();
                if (path != null) selected(path);
            });

        bool CanVerify => Page == Stage.Setup && Project != "" && (host is not IComposeFiles ||
            SelectedPath != "" && DirectoryPath != "" && DockerPath != "");

        Task Verify() => !CanVerify ? Task.CompletedTask : Run(Words.VerifyingDockerIdentity, async token =>
        {
            if (!importing && Project != row.Id) { Error = Words.ProjectMismatch; return; }
            ComposePaths? paths = host is IComposeFiles
                ? new(SelectedPath, DirectoryPath, EnvironmentPath, DockerPath, Profiles, EditPath == "" ? null : EditPath) : null;
            var result = await host.VerifyAsync(Project, paths, token);
            token.ThrowIfCancellationRequested();
            Check();
            review = result;
            Page = Stage.Review;
        });

        void Back()
        {
            if (work != null || Page != Stage.Review) return;
            host.Reset();
            review = null!;
            Page = Stage.Setup;
            Error = "";
        }

        Task Open() => Page != Stage.Review ? Task.CompletedTask : Run(Words.Opening, async token =>
        {
            var opened = await host.OpenAsync(token);
            token.ThrowIfCancellationRequested();
            Check();
            document = opened;
            Draft = new(opened.Text);
            Draft.TextChanged += DraftChanged;
            Page = Stage.Edit;
            if (rebuild && hasFailures && !importing) await AnalyzeImpact(token);
        });

        Node Setup()
        {
            Node PathRow(string label, Func<string> path, Action<string> choose, string id, bool folder = false, bool yaml = false) =>
                Row(Text(label).Wrap().Width(135), TextField(path, choose).MaxLength(32768).Grow().TestId(id + "-path"),
                    Button(Words.Choose, () => Pick(label, choose, folder, yaml)).TestId(id))
                    .Gap(12).AlignItems(Align.Center);

            var local = host is IComposeFiles;
            return Column(ScrollView(Column(
                    Show(() => local, () => Text(ActionText("Enter paths on the execution host. Separate ordered YAML files, env files and profiles with commas.",
                        "请输入执行主机上的路径。多个 YAML 文件、环境文件和配置档按顺序用逗号分隔。")).Wrap().Color(Muted)),
                    TextField(() => Project, s => Project = s).Header(Words.ConfirmProjectName).Placeholder(importing ? "my-project" : Words.ProjectNameHint)
                        .MaxLength(255).AlignSelf(Align.Stretch).TestId("yaml-project"),
                    Show(() => local, () => Column(
                        PathRow("Compose YAML", () => SelectedPath, s =>
                        {
                            SelectedPath = s;
                            EditPath = ComposePaths.Split(s).FirstOrDefault() ?? "";
                            DirectoryPath = Path.GetDirectoryName(EditPath) ?? "";
                        }, "yaml-file", yaml: true),
                        Dynamic(() => ComposePaths.Split(SelectedPath) is { Length: > 1 } paths
                            ? OpaqueComboBox(() => EditPath, value => EditPath = value, paths)
                                .AccessibleName(Words.Edit).TestId("yaml-selected") : Row()),
                        PathRow(Words.ProjectFolder, () => DirectoryPath, s => DirectoryPath = s, "yaml-folder", folder: true),
                        PathRow(Words.EnvironmentFile,
                            () => EnvironmentPath, s => EnvironmentPath = s, "yaml-env"),
                        PathRow(lease.Profile.Target is Connections.SocketTarget { Kind: Connections.SocketKind.Containerd } ? "nerdctl" : ApiName(lease.Profile) + " CLI", () => DockerPath, s => DockerPath = s, "yaml-cli"),
                        TextField(() => Profiles, s => Profiles = s).Header(Words.OptionalProfiles)
                            .MaxLength(32768).AlignSelf(Align.Stretch).TestId("yaml-profiles")).Gap(13)))
                .Gap(13).Padding(0, 10).Enabled(() => Busy == "")).Grow(),
                Row(Result(), AccentButton(Words.VerifyEngineIdentity, Verify).Enabled(() => Busy == "" && CanVerify).TestId("yaml-verify"))
                .Gap(12).AlignItems(Align.Center)).Grow();
        }

        Node ReviewFiles()
        {
            return Column(Title(Words.ReviewFiles),
                ScrollView(Text(review.Text).Wrap().Padding(14).SelectionArea()).Background(Side).Grow(),
                Row(Result(), Button(Words.BackToSelection, Back),
                    AccentButton(Words.OpenComposeYAML, Open).TestId("yaml-open"))
                .Gap(10).AlignItems(Align.Center).Enabled(() => Busy == "")).Gap(12).Grow();
        }

        void Revoke()
        {
            if (!IsMounted || revoked) return;
            revoked = true;
            if (work != null) _ = work.CancelAsync();
            else if (Report == null && Outcome == null) ExpireReview();
        }

        protected override Node Build()
        {
            var window = AppWindow.Current;
            expiration = lease.Lifetime.Register(() => window.Post(Revoke));
            Effect.Start(() =>
            {
                if (IsMounted && !Current) Revoke();
            });
            string Connection()
            {
                var ns = lease.Profile.Target is Connections.SocketTarget { Kind: Connections.SocketKind.Containerd }
                    ? $"  ·  {Words.Namespace}  {(Page == Stage.Setup ? shell.LiveProfile(lease).PreferredNamespace ?? "default" : Deployment.Binding.Namespace)}"
                    : "";
                return $"{shell.ConnectionLabel(lease)}{ns}  /  {(importing ? ImportTitle : row.Id)}  ·  {lease.Profile.LocalPath}";
            }
            return DialogSurface(Column(
                    Row(Text(() => DialogTitle).FontSize(20).FontWeight(600).Grow(),
                        ActionIcon(I.Dismiss20Regular, Words.CloseYAML, RequestClose).TestId("yaml-close"))
                        .AlignItems(Align.Center),
                    Text(Connection).FontSize(12).Color(Muted).MaxLines(1),
                    Dynamic(() => PageEntrance(Page switch
                    {
                        Stage.Setup => Setup(),
                        Stage.Review => ReviewFiles(),
                        Stage.Actions => ActionsPane(),
                        Stage.Impact => ImpactPane(),
                        Stage.Deploy => DeploymentPane(),
                        _ => EditorPane()
                    })))
                    .Width(() => Math.Min(960, window.Size.Width * .94f)).Height(() => Math.Min(760, window.Size.Height * .9f))
                    .Padding(24, 20).Gap(10).Background(Paper).CornerRadius(9).FontSize(13))
                .Provide(UiLocale.Key, UiText.Locale)
                .AccessibleName(Words.ComposeDialog)
                .Semantics(s => s.Role(SemanticRole.Dialog).Modal())
                .Shortcut(new(Key.Escape), RequestClose)
                .Shortcut(new(Key.FromNamed(NamedKey.F8)), () => _ = Diagnose())
                .Shortcut(new('s', KeyModifiers.Primary), () => _ = Save());
        }
    }
}
