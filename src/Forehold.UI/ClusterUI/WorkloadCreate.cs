using Forehold.Desktop.Cluster;
using Fuju.Accessibility;
using Fuju.Editor;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using static Fuju.Editor.EditorUI;
using WorkloadAction = Forehold.Clusters.WorkloadAction;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    internal sealed partial class WorkloadDialog
    {
        enum CreateStep { Idle, DryRun, Passed, Submitting }
        [State] private partial CreateStep Step { get; set; }
        [State] private partial bool CreateOpen { get; set; }
        [State] private partial string? Replacement { get; set; }

        bool CanCreate
        {
            get
            {
                _ = shell.AgeVersion;
                return Current && shell.ScopeName == view.Namespace && owner.Granted(WorkloadAction.Create, view.Namespace);
            }
        }

        // Forget cancels either check even if the previous target later becomes current again.
        bool ReviewCurrent => action == WorkloadAction.Create
            ? (Step is CreateStep.DryRun or CreateStep.Submitting) && CanCreate : Current;

        // Inspect has already ruled out aliases, duplicate keys and multiple documents.
        static string? CreateName(string yaml)
        {
            using var reader = new StringReader(yaml);
            var parser = new Parser(reader);
            parser.Consume<StreamStart>();
            parser.Consume<DocumentStart>();
            parser.Consume<MappingStart>();
            while (parser.TryConsume<Scalar>(out var key))
            {
                if (key.Value != "metadata")
                {
                    parser.SkipThisAndNestedEvents();
                    continue;
                }
                parser.Consume<MappingStart>();
                while (parser.TryConsume<Scalar>(out var field))
                {
                    if (field.Value == "name") return parser.TryConsume<Scalar>(out var name) ? name.Value : null;
                    parser.SkipThisAndNestedEvents();
                }
                break;
            }
            return null;
        }

        Task OpenFile() => Run(async () =>
        {
            Step = CreateStep.Idle;
            var draft = Draft!;
            int before = draft.Version;
            try
            {
                var text = await PickYaml(FileLabel, Unmounted);
                if (text == null || !CanCreate || before != draft.Version) return;
                if (before == 0) ReplaceDraft(text);
                else Replacement = text;
            }
            catch { if (IsMounted) Error = ManifestDialog.InvalidComparison; }
        });

        void ReplaceDraft(string text)
        {
            // A single undo step also restores the template or previous draft.
            Replacement = null;
            Draft!.Replace(0, Draft.Length, text);
            editor!.Select(0, 0);
            editor.Focus();
        }

        void CancelCreate()
        {
            if (Replacement == null) Cancel();
            else
            {
                Replacement = null;
                editor!.Focus();
            }
        }

        bool CreateEnabled() => !Busy && !Finished && !Discarding && Replacement == null && CanCreate;
        bool ReadyToCreate() => CreateOpen && CreateEnabled();

        WorkloadDiff? CurrentCreateReview(CreateStep expected)
        {
            if (!IsMounted) return null;
            var diff = Preview;
            if (Step != expected || !CanCreate || Draft?.Version != version || diff == null)
            {
                Forget();
                return null;
            }
            if (diff.Expires <= DateTimeOffset.UtcNow || !owner.CanConfirmWorkload(view, diff))
            {
                Forget();
                Error = WorkloadProblem(Clusters.State.Expired);
                return null;
            }
            return diff;
        }

        Task DryRunCreate() => Run(async () =>
        {
            if (CreateOpen || !CanCreate) return;
            Step = CreateStep.DryRun;
            await ReviewChanges(prepare: false);
            if (CurrentCreateReview(CreateStep.DryRun) == null) return;
            Forget();
            Step = CreateStep.Passed;
        });

        Task SubmitCreate()
        {
            if (!ReadyToCreate()) return Task.CompletedTask;
            CreateOpen = false;
            return Run(async () =>
            {
                Step = CreateStep.Submitting;
                // Submission preparation only. Never reuse a standalone dry run.
                await ReviewChanges(prepare: true);
                if (CurrentCreateReview(CreateStep.Submitting) is { } diff) await Submit(diff);
            });
        }

        Node CreateActions()
        {
            if (Replacement is { } text)
                return Row(Button(Words.KeepEditing, CancelCreate),
                    Button(LocalText("Replace", "替换"), () => ReplaceDraft(text)).TestId("workload-replace")).Gap(8);
            if (Finished) return Button(Words.Close, Close).TestId("workload-close");
            if (Discarding) return Row(Button(Words.KeepEditing, Cancel),
                Button(Words.DiscardChanges, Close).TestId("workload-discard")).Gap(8);

            var create = AccentButton(() => Step == CreateStep.Submitting ? Words.Working : WorkloadLabel(action),
                () =>
                {
                    CreateOpen = CreateEnabled();
                    if (!shell.Options.ConfirmChanges) _ = SubmitCreate();
                }).MinWidth(104).Enabled(CreateEnabled).TestId("workload-create");
            var popup = ConfirmationCallout.Show(create, LocalText("Confirm creation?", "确认创建？"),
                () => CreateOpen, ReadyToCreate, SubmitCreate, () => CreateOpen = false, "workload-confirm");
            return Row(Button(Words.Cancel, Cancel).MinWidth(80).Enabled(() => !Busy).TestId("workload-abort"),
                Button(() => Step == CreateStep.DryRun ? Words.Working : LocalText("Dry Run", "预演"),
                    DryRunCreate).MinWidth(104).Enabled(CreateEnabled).TestId("workload-preview"),
                create, popup).Gap(8);
        }

        Node BuildCreate()
        {
            var window = AppWindow.Of(this);
            var title = $"{WorkloadLabel(action)} {view.Type.Kind}";
            if (Draft == null) Load(WorkloadTemplate(view.Type, view.Namespace));
            editor = CodeEditor(Draft!).Language(SyntaxLanguage.Yaml).TabSize(2).InsertSpaces(true)
                .ReadOnly(() => Busy || Finished || Discarding || Replacement != null)
                .AccessibleName("Kubernetes YAML").TestId("workload-code");
            window.Post(() => { if (editor.IsMounted) editor.Focus(); });
            var lifetime = CancellationTokenSource.CreateLinkedTokenSource(owner.Lease.Lifetime, view.Queue);
            Unmounted.Register(lifetime.Dispose);
            revoked = lifetime.Token.Register(() => window.Post(() =>
            {
                if (!IsMounted) return;
                Forget();
                Error = Words.EditorConnectionExpired;
            }));
            Effect.Start(() =>
            {
                if (CanCreate || Finished) return;
                Forget();
                if (!lifetime.IsCancellationRequested) Error = "";
            });
            return Column(Column(
                Row(Text(title).FontSize(19).FontWeight(600).Grow(),
                    SubtleButton(FileLabel, OpenFile).Enabled(() => FilePicker.IsSupported && CanCreate &&
                        !Busy && !Finished && !Discarding && Replacement == null).TestId("workload-file"),
                    ActionIcon(I.Dismiss20Regular, Words.Close, CancelCreate).Enabled(() => !Busy).TestId("workload-cancel"))
                    .Gap(8).AlignItems(Align.Center),
                Column(editor.Grow()).Theme(t => shell.Options.CodeTheme(t, shell.Options.EditorScheme, shell.Options.EditorSize))
                    .Border(1, Line).CornerRadius(6).Grow(),
                Row(Text(() => Replacement != null ? LocalText("Replace unsaved edits?", "替换未保存的更改？") :
                        Discarding ? Words.UnsavedWarning : Error != "" ? Error : !CanCreate ? Words.ListExpired :
                        Step == CreateStep.Passed ? LocalText("Dry run passed.", "预演通过。") : "")
                        .Color(() => Step == CreateStep.Passed && !Discarding ? ThemeColors.Success : ThemeColors.Critical)
                        .Grow().Wrap().LiveRegion().TestId("workload-status"),
                    Dynamic(CreateActions)).Gap(8).AlignItems(Align.Center))
                .Width(() => Math.Min(1120, window.Size.Width * .95f)).Height(() => Math.Min(780, window.Size.Height * .92f))
                .Padding(18).Gap(9).Background(Paper).CornerRadius(9).FontSize(13))
                .AlignItems(Align.Center).Justify(Justify.Center).Background(Color.Hex(0x000000).WithAlpha(.4f))
                .FocusScope(contain: true).AccessibleName(title)
                .Semantics(s => s.Role(SemanticRole.Dialog).Modal()).Shortcut(new(Key.Escape), CancelCreate);
        }
    }
}
