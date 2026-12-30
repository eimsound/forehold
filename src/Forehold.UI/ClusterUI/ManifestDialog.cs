using System.Text;
using Forehold.Desktop.Cluster;
using Fuju.Accessibility;
using Fuju.Editor;
using static Fuju.Editor.EditorUI;
using KState = Forehold.Clusters.State;
using Client = Forehold.Clusters.ClusterClient;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    static string ConfirmChanges => LocalText("Confirm changes?", "确认修改？");

    bool MatchesScope(ResourceView view) => !view.Type.Namespaced || ScopeName == view.Namespace;

    static string QualifiedName(string ns, string name, string separator = "/") =>
        ns == "" ? name : ns + separator + name;

    internal sealed partial class ManifestDialog(Shell shell, ClusterBrowser browser, ResourceItem row) : ModalDialog
    {
        enum Decision { None, DryRun, Save, Discard }
        [State] private partial Decision Confirm { get; set; }
        [State] private partial ManifestDocument? Document { get; set; }
        [State] internal partial bool Busy { get; set; }
        [State] internal partial bool Dirty { get; set; }
        [State] internal partial bool Blocked { get; set; }
        [State] internal partial string Error { get; set; } = "";
        [State] private partial string Message { get; set; } = "";
        [State] private partial string Outcome { get; set; } = "";
        [State] private partial bool Wrap { get; set; }
        [State] private partial string? Preview { get; set; }
        [State] private partial Node? Comparison { get; set; }
        internal CodeDocument Draft { get; private set; } = null!;
        CodeEditorNode editor = null!;
        CancellationTokenRegistration revoked;
        int version;

        bool Current => !Released && IsMounted && shell.Browser == browser && shell.CurrentItem == row &&
            SameConnection(shell.Target, browser.Lease.Profile) && !browser.RequiresApproval;
        bool Editable => !Blocked && OffersVerb(row.Type, "update") && Document is { } doc && browser.CanEditManifest(row, doc);
        string TargetIdentity => $"{row.Type.Kind} {QualifiedName(row.Namespace, row.Name)}";
        string TargetLabel => $"{shell.ConnectionLabel(browser.Lease)} · {TargetIdentity} · {browser.Lease.Profile.Context} · " +
            $"resourceVersion {Document?.Target.Revision ?? row.Revision}";
        string TargetText
        {
            get
            {
                var lease = browser.Lease;
                return $"{shell.ConnectionLabel(lease)} · {lease.Profile.Context} · {shell.Review?.Context.Server ?? lease.Endpoint}\n" +
                    $"{row.Type.GroupVersion} · {TargetIdentity}\n" +
                    $"UID {row.Uid} · resourceVersion {Document?.Target.Revision ?? row.Revision}";
            }
        }

        protected override void OnRelease()
        {
            revoked.Unregister();
            browser.CloseManifest(Document);
            if (Draft != null) Draft.TextChanged -= Changed;
            shell.Saving = false;
        }

        void Close() => CloseOverlay();

        void RequestClose()
        {
            if (Busy) return;
            if (Confirm != Decision.None) Confirm = Decision.None;
            else if (Dirty) Confirm = Decision.Discard;
            else Close();
        }

        void Changed(DocumentChange change)
        {
            if (!Draft.Diagnostics.IsEmpty) Draft.TrySetDiagnostics(LocalYaml.DiagnosticsSource, Draft.Version, []);
            Dirty = LocalYaml.Different(Draft, Document!.Yaml, change.Start);
            if (!Busy && !Blocked) Outcome = "";
            Confirm = Decision.None;
            Comparison = null;
            Preview = null;
            Message = Error = "";
        }

        void Expired()
        {
            if (!IsMounted) return;
            Confirm = Decision.None;
            Blocked = true;
            Preview = null;
            Comparison = null;
            Error = Draft == null ? Words.AuthorizationExpired : Words.EditorConnectionExpired;
        }

        async Task Run(Func<Task> operation)
        {
            if (!IsMounted || Busy) return;
            Busy = true;
            Message = Error = "";
            try { await operation(); }
            catch
            {
                if (IsMounted) Error = YamlText("Cannot verify the operation. Check the session and target.", "操作未能验证，请核对会话和目标。");
            }
            finally
            {
                if (IsMounted)
                {
                    Busy = false;
                    shell.UpdateTasks();
                    if (browser.RequiresApproval) shell.Live(browser);
                    if (!Current)
                    {
                        if (!Blocked) Expired();
                    }
                    else if (shell.Snapshot?.IsCurrent == false || shell.DetailResult?.IsCurrent == false)
                    {
                        shell.AgeVersion++;
                        shell.Error = Words.ListExpired;
                    }
                }
            }
        }

        Task Open() => Run(async () =>
        {
            if (Document != null || !Current || !browser.CanOpenManifest(row))
            {
                Blocked = true;
                Error = Words.ListExpired;
                return;
            }
            shell.Plan = null;
            shell.Targets = [];
            var result = await browser.OpenManifestAsync(row);
            if (!Current) return;
            if (result.Document is not { } doc)
            {
                Error = ManifestProblem(result.State);
                Blocked = !browser.CanOpenManifest(row);
                return;
            }
            Draft = new(doc.Yaml);
            Draft.TextChanged += Changed;
            Document = doc;
        });

        string? Snapshot()
        {
            if (Draft.Length <= Client.ManifestLimit)
            {
                var text = Draft.Text;
                if (new UTF8Encoding(false, true).GetByteCount(text) <= Client.ManifestLimit) return text;
            }
            Error = ManifestProblem(KState.Limit);
            return null;
        }

        async Task<bool> Syntax(string text, int revision)
        {
            var token = Unmounted;
            var target = Document!.Target;
            var issue = await Task.Run(() => Inspect(text, target, token), token);
            if (!Current || Draft.Version != revision ||
                !Draft.TrySetDiagnostics(LocalYaml.DiagnosticsSource, revision, issue is { } mark ? [mark] : []))
                return false;
            if (issue == null) return true;
            Error = issue.Value.Note!;
            Comparison = null;
            editor.Focus();
            editor.GoToDiagnostic(0);
            return false;
        }

        Task Diagnose() => Run(async () =>
        {
            if (!Current || Document == null || Confirm != Decision.None) return;
            if (Snapshot() is { } text && await Syntax(text, Draft.Version))
                Message = YamlText("YAML syntax passed. Server validation is separate.", "YAML 语法通过，尚未进行服务器校验。");
        });

        bool SaveTargetCurrent()
        {
            _ = shell.AgeVersion;
            return Current && shell.IsActiveWorkspace && shell.window.IsOnScreen &&
                shell.View is { IsCurrent: true } view && shell.MatchesScope(view) &&
                Document is { } doc && browser.CanSubmitManifest(row, doc);
        }

        bool CanSave() => !Busy && Dirty && !Blocked && SaveTargetCurrent();
        bool ReadyToSave() => Confirm == Decision.Save && CanSave() && Draft.Version == version;

        void DismissSave()
        {
            if (Confirm == Decision.Save) Confirm = Decision.None;
        }

        void Review(Decision decision)
        {
            if (Busy || !Editable || !Current || Confirm != Decision.None || decision == Decision.Save && !CanSave()) return;
            version = Draft.Version;
            if (decision == Decision.DryRun) Comparison = null;
            Message = Error = Outcome = "";
            Confirm = decision;
            if (decision == Decision.DryRun || !shell.Options.ConfirmChanges) _ = Submit(decision);
        }

        Task SubmitSave()
        {
            if (ReadyToSave()) return Submit(Decision.Save);
            DismissSave();
            return Task.CompletedTask;
        }

        Task Submit(Decision decision) => Run(async () =>
        {
            if (Confirm != decision || !Current || !Editable ||
                Draft.Version != version || Document is not { } original) return;
            bool save = decision == Decision.Save;
            Confirm = Decision.None;
            Comparison = null;
            Preview = null;
            if (Snapshot() is not { } text || !await Syntax(text, version)) return;
            if (!Current || Draft.Version != version || Document != original || save && !SaveTargetCurrent()) return;
            var result = await browser.SubmitManifestAsync(row, original, text, save);
            var state = result.State;
            if (!IsMounted) return;
            if (save && state is (KState.Submitted or KState.Uncertain))
            {
                Outcome = state == KState.Uncertain ? Words.SubmissionUnknown :
                    YamlText("Submitted. Check the returned YAML and verify rollout separately.",
                        "已提交，请核对服务器返回的 YAML，并另行验证发布情况。");
                shell.Notice = Words.VerifyUid($"{browser.Lease.Profile.Context} · {TargetIdentity} · UID {row.Uid}", Outcome);
            }
            if (!Current) return;
            if (state == KState.Submitted && result.Document is { } next)
            {
                bool unchanged = Draft.Version == version;
                Document = next;
                if (unchanged) Draft.Text = next.Yaml;
                Dirty = LocalYaml.Different(Draft, next.Yaml);
                if (!unchanged) Blocked = true;
                return;
            }
            if (state == KState.Ok && result.Preview is { } preview && Draft.Version == version)
            {
                Preview = preview;
                Message = YamlText("Dry Run passed. Nothing was saved.", "预演通过，未保存。");
                ShowPreview();
                return;
            }
            Blocked = state is KState.Uncertain or KState.Submitted or KState.Changed or KState.Conflict
                or KState.Expired or KState.Missing or KState.Unauthorized;
            if (!save || state != KState.Uncertain) Error = ManifestProblem(state);
        });

        Node Approval(bool open)
        {
            bool save = Confirm == Decision.Save;
            var warning = open ? Confidential : save
                ? UpdateRisk + " " + YamlText("Replace this object now. Omitted fields can be removed. The server response replaces your current edits, including comments.",
                    "立即替换此对象，省略的字段可能被移除。服务器返回的内容将替换当前修改，注释不会保留。")
                : YamlText("Send the current edits to the API server for validation and admission preview only.",
                    "将当前修改发送至 API 服务器，仅进行校验和准入预览。");
            return ScrollView(Column(Text(() => TargetText).Wrap().SelectionArea(),
                Text(warning).Color(ThemeColors.Caution).Wrap(),
                Text(() => $"{Words.User} · {shell.Review?.Context.User}   ·   SHA-256 {browser.Lease.Fingerprint}").Wrap().SelectionArea())
                .Gap(8).Padding(10)).Background(Side);
        }

        Node Status() => Text(() => Busy ? Words.Working : Error != "" ? Error : Message)
            .Color(() => Error != "" ? ThemeColors.Critical : Muted).LiveRegion().Wrap().Grow().TestId("manifest-status");

        Node EditActions()
        {
            var hint = !OffersVerb(row.Type, "update") ? $"Kubernetes · update · {Words.Unsupported}" :
                Blocked ? Words.ListExpired : Words.ReadOnly;
            var save = AccentButton(Words.Save, () => Review(Decision.Save)).MinWidth(80).Enabled(() => Editable && CanSave())
                .ToolTip(() => Text(() => Editable ? Dirty ? "Ctrl + S" : YamlText("Edit the YAML first", "请先修改 YAML") : hint)).TestId("manifest-save");
            var popup = ConfirmationCallout.Show(save, ConfirmChanges, () => Confirm == Decision.Save,
                ReadyToSave, SubmitSave, DismissSave, "manifest-confirm");
            return Row(Button(YamlText("Dry Run", "预演"), () => Review(Decision.DryRun))
                    .Enabled(() => Editable).ToolTip(() => Text(() => Editable ? YamlText("Validate with the API server", "由 API 服务器验证") : hint)).TestId("manifest-dry-run"),
                save, popup).Gap(8);
        }

        Node Footer() => Row(Status(),
            Show(() => Confirm == Decision.Discard, () => Row(Button(Words.KeepEditing, () => Confirm = Decision.None),
                Button(Words.DiscardChanges, Close).TestId("manifest-discard")).Gap(8),
            EditActions))
            .Gap(10).AlignItems(Align.Center).Enabled(() => !Busy);

        Node Editor()
        {
            editor = CodeEditor(Draft).Language(SyntaxLanguage.Yaml).TabSize(2).InsertSpaces(true)
                .WordWrap(() => Wrap).ReadOnly(() => Busy || !Editable || Confirm != Decision.None)
                .AccessibleName("Kubernetes YAML").TestId("manifest-code");
            shell.window.Post(() => { if (editor.IsMounted) editor.Focus(); });
            return Column(
                Text(() => TargetLabel).MaxLines(1).ToolTip(() => Text(() => TargetText)).FontSize(12).Color(Muted),
                Show(() => Confirm is Decision.DryRun or Decision.Save,
                    () => Approval(false).Height(() => Math.Min(180, shell.window.Size.Height * .28f)), Toolbar),
                Column(editor.Grow().Visible(() => Comparison == null),
                    Dynamic(() => Comparison is DiffEditorNode diff ? RenderDiff(diff) : Comparison),
                    Row(Caption(row.Name + ".yaml").Grow(),
                        Text(() => Words.LineCount(Draft.LineCount)).FontSize(12).Color(Muted),
                        CheckBox(Words.WordWrap, () => Wrap, value => Wrap = value).Visible(() => Comparison == null))
                        .Gap(12).Padding(10, 1).AlignItems(Align.Center).Background(Side))
                    .Theme(t => shell.Options.CodeTheme(t, shell.Options.EditorScheme, shell.Options.EditorSize))
                    .Border(1, Line).CornerRadius(6).Grow(),
                Text(Words.UnsavedWarning).Color(ThemeColors.Caution).Visible(() => Confirm == Decision.Discard),
                Text(() => Outcome).Wrap().Visible(() => Outcome != "").Color(() => Blocked ? ThemeColors.Caution : Muted),
                Text(YamlText("Export your current edits before closing. Refresh and verify UID and revision before further edits.",
                    "关闭前请导出当前修改。刷新并核对 UID 和版本后再编辑。")).Wrap().Visible(() => Blocked).Color(ThemeColors.Caution),
                Footer()).Gap(8).Grow();
        }

        protected override Node Build()
        {
            var window = AppWindow.Of(this);
            Effect.Start(() =>
            {
                if (Confirm == Decision.Save && !ReadyToSave()) DismissSave();
            });
            shell.uiContext.Post(state => { if (IsMounted && Document == null && !Busy) _ = Open(); }, null);
            revoked = browser.Lease.Lifetime.Register(() => window.Post(Expired));
            return DialogSurface(Column(
                Row(Text(() => Editable ? Words.EditYAML : ReadYamlLabel).FontSize(20).FontWeight(600).Grow(),
                    Text(Words.Unsaved).Color(ThemeColors.Caution).Visible(() => Dirty),
                    ActionIcon(I.Dismiss20Regular, Words.CloseYAML, RequestClose).Enabled(() => !Busy).TestId("manifest-close"))
                    .AlignItems(Align.Center).Gap(10),
                Dynamic(() => Document == null ? Column(Approval(true).Grow(),
                    Row(Status(), Button(Words.Cancel, Close),
                        AccentButton(ReadYamlLabel, Open).Enabled(() => !Blocked).TestId("manifest-open"))
                        .Enabled(() => !Busy).Gap(8).AlignItems(Align.Center)).Grow() : Editor()))
                .Width(() => Math.Min(1120, window.Size.Width * .95f)).Height(() => Math.Min(820, window.Size.Height * .92f))
                .Padding(18).Gap(8).Background(Paper).CornerRadius(9).FontSize(13))
                .AccessibleName("Kubernetes YAML")
                .Semantics(s => s.Role(SemanticRole.Dialog).Modal())
                .Shortcut(new(Key.Escape), RequestClose)
                .Shortcut(new(Key.FromNamed(NamedKey.F8)), () => _ = Diagnose())
                .Shortcut(new('s', KeyModifiers.Primary), () => Review(Decision.Save));
        }
    }
}
