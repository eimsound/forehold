using System.Text;
using Forehold.Desktop.Cluster;
using Fuju.Accessibility;
using Fuju.Editor;
using static Fuju.Editor.EditorUI;
using Client = Forehold.Clusters.ClusterClient;
using KState = Forehold.Clusters.State;
using WorkloadAction = Forehold.Clusters.WorkloadAction;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    internal sealed partial class WorkloadDialog(Shell shell, ClusterBrowser owner, ResourceView view,
        WorkloadAction action, ResourceItem? row) : Component
    {
        [State] internal partial bool Busy { get; set; }
        [State] internal partial string Error { get; set; } = "";
        [State] internal partial CodeDocument? Draft { get; set; }
        [State] internal partial WorkloadDiff? Preview { get; set; }
        [State] private partial bool Finished { get; set; }
        [State] private partial bool Discarding { get; set; }
        [State] private partial bool ApplyOpen { get; set; }
        [State] private partial bool CheckingDelete { get; set; }
        [State] private partial bool DeletePassed { get; set; }
        ManifestDocument? baseline;
        CancellationTokenRegistration revoked;
        CodeEditorNode? editor;
        int version;
        CancellationTokenSource? expiry;

        bool Current => IsMounted && shell.IsActiveWorkspace && shell.window.IsOnScreen &&
            shell.Browser == owner && SameConnection(shell.Target, owner.Lease.Profile) && shell.View == view &&
            view.IsCurrent && (row == null || shell.CurrentItem == row) && !owner.RequiresApproval;
        static string FileLabel => LocalText("Open YAML file", "打开 YAML 文件");
        static string DryRunLabel => LocalText("Server dry run", "服务器预演");
        bool Deleting => action == WorkloadAction.Delete;
        string TitleText => Deleting ? $"{WorkloadLabel(action)} {view.Type.Kind}" :
            $"{WorkloadLabel(action)} · {view.Type.GroupVersion} · {view.Type.Kind}";
        string Identity()
        {
            var target = Preview?.Target;
            var name = row?.Name ?? target?.Name;
            var address = name == null ? view.Namespace : $"{row?.Namespace ?? view.Namespace}/{name}";
            return $"{owner.Lease.Profile.Context} · {shell.Review?.Context.Server ?? owner.Lease.Endpoint} · {address}" +
                (row == null ? "" : $"\nUID {row.Uid} · resourceVersion {row.Revision}");
        }

        protected override void OnUnmount()
        {
            revoked.Unregister();
            expiry?.Cancel();
            if (Preview != null) owner.DiscardWorkload(view, Preview);
            owner.CloseManifest(baseline);
            if (Draft != null) Draft.TextChanged -= Changed;
            shell.Saving = false;
            base.OnUnmount();
        }

        void Close() => WindowHost?.RemoveOverlay(this);

        void Cancel()
        {
            if (Busy) return;
            if (ApplyOpen) ApplyOpen = false;
            else if (Deleting) Close();
            else if (Discarding) Discarding = false;
            else if (Preview != null) Forget();
            else if (!Finished && Draft is { Version: > 0 }) Discarding = true;
            else Close();
        }

        void Forget()
        {
            DeletePassed = false;
            ApplyOpen = false;
            CreateOpen = false;
            Step = CreateStep.Idle;
            Replacement = null;
            expiry?.Cancel();
            expiry = null;
            if (Preview is { } diff) owner.DiscardWorkload(view, diff);
            Preview = null;
        }

        void Changed(DocumentChange change)
        {
            Forget();
            Discarding = false;
            if (!Finished) Error = "";
            Draft!.TrySetDiagnostics(LocalYaml.DiagnosticsSource, Draft.Version, []);
        }

        void Load(string text)
        {
            Draft = new CodeDocument(text);
            Draft.TextChanged += Changed;
        }

        static string WorkloadProblem(KState state) => state switch
        {
            KState.Denied => Words.PermissionDenied,
            KState.Changed => LocalText("Target, configuration or preview changed. Refresh and review again.",
                "目标、配置或预览已更改，请刷新并重新核对。"),
            KState.Expired => LocalText("Review expired. Refresh and start again.", "预览已过期，请刷新后重试。"),
            KState.Invalid => LocalText("Check the workload identity, metadata and spec.", "请核对工作负载身份、元数据和 spec。"),
            _ => ManifestProblem(state)
        };

        static string DeleteProblem(KState state) => state switch
        {
            KState.Denied => LocalText("Permission denied.", "权限不足。"),
            KState.Expired => LocalText("Review expired. Refresh and try again.", "预演已过期，请刷新后重试。"),
            KState.Changed or KState.Conflict or KState.Missing =>
                LocalText("Target changed. Refresh and try again.", "目标已更改，请刷新后重试。"),
            KState.Uncertain => LocalText("Outcome unknown. Check the cluster.", "结果不明，请核实集群状态。"),
            _ => LocalText("Delete check failed.", "删除检查失败。")
        };

        void Fail(KState state)
        {
            Forget();
            Finished = Deleting || state is KState.Submitted or KState.Uncertain or KState.Expired or KState.Changed
                or KState.Conflict or KState.Missing or KState.Unauthorized;
            Error = Deleting ? DeleteProblem(state) : WorkloadProblem(state);
        }

        async Task Run(Func<Task> operation)
        {
            if (Busy || Finished || Discarding || !Current) return;
            Busy = true;
            Error = "";
            try { await operation(); }
            catch { if (IsMounted) Fail(KState.Unavailable); }
            finally
            {
                if (IsMounted) Busy = false;
                if (shell.IsMounted && shell.Browser == owner)
                {
                    shell.UpdateTasks();
                    if (owner.RequiresApproval) shell.Live(owner);
                    if (shell.View == view && (shell.Snapshot?.IsCurrent == false || shell.DetailResult?.IsCurrent == false))
                        shell.AgeVersion++;
                }
            }
        }

        Task Read() => Run(async () =>
        {
            if (Draft != null || row == null || !owner.CanOpenManifest(row)) { Fail(KState.Expired); return; }
            var result = await owner.OpenManifestAsync(row);
            if (!Current) { owner.CloseManifest(result.Document); return; }
            if (result.Document is not { } doc) { Fail(result.State); return; }
            baseline = doc;
            if (!doc.Target.Equals(ClusterBrowser.TargetFor(row))) { Fail(KState.Changed); return; }
            var text = await Task.Run(() => ApplyDraft(doc.Yaml));
            if (Current) Load(text);
        });

        Task DryRun() => Run(() => ReviewChanges(prepare: false));

        async Task ReviewChanges(bool prepare)
        {
            if (Preview != null)
            {
                // A leftover preview must never become a prepared submission.
                if (prepare) Fail(KState.Expired);
                return;
            }
            string yaml = "";
            string? name = null;
            if (!Deleting)
            {
                if (Draft is not { } draft) return;
                version = draft.Version;
                if (draft.Length > Client.ManifestLimit) { Fail(KState.Limit); return; }
                yaml = draft.Text;
                if (new UTF8Encoding(false, true).GetByteCount(yaml) > Client.ManifestLimit)
                {
                    Fail(KState.Limit);
                    return;
                }
                var target = baseline?.Target ?? new Clusters.ManifestTarget
                {
                    Group = view.Type.Group, Version = view.Type.Version, Kind = view.Type.Kind, Namespace = view.Namespace
                };
                var token = Unmounted;
                var issue = await Task.Run(() =>
                {
                    var problem = ManifestDialog.Inspect(yaml, target, token, row == null);
                    if (problem == null && row == null) name = CreateName(yaml);
                    return problem;
                }, token);
                if (!ReviewCurrent || draft.Version != version) return;
                if (issue is { } mark)
                {
                    draft.TrySetDiagnostics(LocalYaml.DiagnosticsSource, version, [mark]);
                    Error = mark.Note!;
                    editor?.Focus();
                    editor?.GoToDiagnostic(0);
                    return;
                }
            }
            var result = prepare
                ? await owner.PrepareWorkloadAsync(view, action, row, yaml)
                : await owner.PreviewWorkloadAsync(view, action, row, baseline, yaml);
            if (!ReviewCurrent || Deleting && Finished || Draft != null && Draft.Version != version)
            {
                if (result.Diff != null) owner.DiscardWorkload(view, result.Diff);
                return;
            }
            if (result.Diff is not { } diff)
            {
                // A standalone check never attempted a write. The draft remains editable.
                if (Step == CreateStep.DryRun) Error = WorkloadProblem(result.State);
                else Fail(result.State);
                return;
            }
            if (!SafeText(diff.Target.Name) || action == WorkloadAction.Create && diff.Target.Name != name ||
                !prepare && action != WorkloadAction.Create &&
                (!LocalYaml.Fits(diff.Before) || !LocalYaml.Fits(diff.After)))
            {
                owner.DiscardWorkload(view, diff);
                if (Deleting) Fail(KState.Limit);
                else Error = action == WorkloadAction.Create ? WorkloadProblem(KState.Invalid) : Words.DiffLimit;
                return;
            }
            Preview = diff;
            if (action == WorkloadAction.Apply) _ = ExpirePreview(diff);
        }

        async Task ExpirePreview(WorkloadDiff diff)
        {
            using var timer = expiry = new();
            var delay = diff.Expires - DateTimeOffset.UtcNow;
            try { if (delay > TimeSpan.Zero) await Task.Delay(delay, timer.Token); }
            catch (OperationCanceledException) { return; }
            finally { if (expiry == timer) expiry = null; }
            if (IsMounted && Preview == diff && !Busy)
            {
                Forget();
                Error = LocalText("Preview expired. Run another dry run.", "预览已过期，请重新预演。");
            }
        }

        Task Confirm(WorkloadDiff diff) => Run(() => Submit(diff));

        async Task Submit(WorkloadDiff diff)
        {
            if (Preview != diff || Draft != null && Draft.Version != version) return;
            var result = await owner.ConfirmWorkloadAsync(view, diff);
            if (!IsMounted) return;
            Forget();
            var target = result.Target ?? diff.Target;
            var outcome = result.State == KState.Submitted ?
                LocalText("Submitted. Refresh to verify.", "已提交，请刷新核实。") : WorkloadProblem(result.State);
            if (shell.Browser == owner)
            {
                var pin = SafeText(target.Uid) && SafeText(target.Revision) && target.Uid.Length > 0
                    ? $" · UID {target.Uid} · resourceVersion {target.Revision}" : "";
                shell.Notice = $"{WorkloadLabel(action)} · {target.Kind} {target.Namespace}/{target.Name}{pin} · {outcome}";
                shell.ResetOverview();
            }
            if (result.State == KState.Submitted) Close();
            else
            {
                Error = Deleting ? DeleteProblem(result.State) : outcome;
                Finished = action != WorkloadAction.Create || result.State != KState.Denied;
            }
        }

        Node Content()
        {
            if (Preview is { } diff)
            {
                var label = LocalText("Current → Server preview", "当前 → 服务器预览");
                return RenderDiff(shell, DiffEditor(diff.Before, diff.After).AccessibleName(label)
                    .TestId("workload-diff"), label);
            }
            if (Draft is { } draft)
            {
                editor = CodeEditor(draft).Language(SyntaxLanguage.Yaml).TabSize(2).InsertSpaces(true)
                    .ReadOnly(() => Busy || Finished || Discarding).AccessibleName("Kubernetes YAML").TestId("workload-code");
                shell.window.Post(() => { if (editor.IsMounted) editor.Focus(); });
                return editor.Grow();
            }
            return ScrollView(Column(Text(Confidential).Wrap(),
                Text(LocalText("Dry run sends the request to Kubernetes for admission and shows the proposed change without saving.",
                    "预演将请求发送至 Kubernetes 进行准入检查，显示拟议变更，不会保存。")).Wrap(),
                Text(() => $"{Words.User} · {shell.Review?.Context.User}   ·   SHA-256 {owner.Lease.Fingerprint}").Wrap().Color(Muted))
                .Padding(16).Gap(12)).Grow().Background(Side);
        }

        bool CanApply(WorkloadDiff diff)
        {
            _ = shell.AgeVersion;
            return !Busy && !Finished && Current && shell.ScopeName == view.Namespace && row != null &&
                owner.Granted(WorkloadAction.Apply, row.Namespace) && Preview == diff &&
                Draft?.Version == version && owner.CanConfirmWorkload(view, diff);
        }

        Node ApplyActions(WorkloadDiff diff)
        {
            bool Ready() => ApplyOpen && CanApply(diff);
            Task SubmitApply()
            {
                bool ready = Ready();
                ApplyOpen = false;
                return ready ? Confirm(diff) : Task.CompletedTask;
            }

            var apply = AccentButton(WorkloadLabel(action), () =>
            {
                ApplyOpen = CanApply(diff);
                if (!shell.Options.ConfirmChanges) _ = SubmitApply();
            }).MinWidth(80)
                .Enabled(() => CanApply(diff)).TestId("workload-apply");
            var popup = ConfirmationCallout.Show(apply, ConfirmChanges, () => ApplyOpen, Ready,
                SubmitApply, () => ApplyOpen = false, "workload-confirm");
            return Row(Button(Words.Cancel, Cancel).TestId("workload-back"), apply, popup).Gap(8);
        }

        Node Controls()
        {
            if (Finished) return Button(Words.Close, Close).TestId("workload-close");
            if (Discarding) return Row(Button(Words.KeepEditing, Cancel),
                Button(Words.DiscardChanges, Close).TestId("workload-discard")).Gap(8);
            if (Preview is { } diff) return ApplyActions(diff);
            if (Draft != null)
                return AccentButton(DryRunLabel, DryRun).TestId("workload-preview");
            return AccentButton(ReadYamlLabel, Read).TestId("workload-read");
        }

        bool CanDelete => Current && shell.ScopeName == view.Namespace && row != null && shell.Fresh(row) &&
            owner.Granted(action, row.Namespace) && owner.CanOpenManifest(row);

        // Keep one busy interval across both requests. Only the Delete click can reach Submit.
        Task CheckDelete(bool submit) => Run(async () =>
        {
            if (!CanDelete) { Fail(KState.Expired); return; }
            CheckingDelete = !submit;
            DeletePassed = false;
            await ReviewChanges(prepare: submit);
            if (!IsMounted || Finished) return;
            if (!CanDelete || Preview is not { } diff || !owner.CanConfirmWorkload(view, diff))
            {
                Fail(KState.Expired);
                return;
            }
            if (!submit)
            {
                Forget();
                DeletePassed = true;
                return;
            }
            Finished = true;
            await Submit(diff);
        });

        Node DeletePanel(AppWindow window)
        {
            var target = $"{row!.Namespace} / {row.Name}";
            var cancel = Button(Words.Cancel, Cancel).TestId("workload-cancel");
            window.Post(() => { if (cancel.IsMounted && !Busy) cancel.Focus(); });
            Effect.Start(() =>
            {
                var enabled = !Busy;
                cancel.Enabled(enabled);
                if (enabled && cancel.IsMounted) cancel.Focus();
            });
            Effect.Start(() =>
            {
                if (!Finished && !CanDelete) Fail(KState.Expired);
            });

            return Column(
                Text(TitleText).FontSize(16).FontWeight(600),
                Column(Text(LocalText($"Delete {target}?", $"确认删除 {target} 吗？")).Wrap(),
                    Show(() => !Busy && (Error != "" || DeletePassed), () =>
                        Text(() => Error != "" ? Error : LocalText("Dry run passed.", "预演通过。")).LiveRegion()
                            .Color(() => Error != "" ? ThemeColors.Critical : ThemeColors.Success)
                            .TestId("workload-status"))).Gap(6),
                Row(Spacer(), cancel.MinWidth(80),
                    Show(() => Busy || !Finished, () => Row(
                        Button(() => Busy && CheckingDelete ? Words.Working : LocalText("Dry Run", "预演"),
                            () => CheckDelete(false)).MinWidth(104).Enabled(() => !Busy && !DeletePassed)
                            .TestId("workload-preview"),
                        AccentButton(() => Busy && !CheckingDelete ? Words.Working : WorkloadLabel(action),
                            () => CheckDelete(true)).MinWidth(104).Enabled(() => !Busy)
                            .TestId("workload-confirm")).Gap(8))).Gap(8))
                .Width(() => Math.Min(380, window.Size.Width * .95f))
                .Padding(20).Gap(16).Background(Paper).CornerRadius(9).FontSize(14);
        }

        Node EditorPanel(AppWindow window)
        {
            // The diff outlives a dismissed popup. Never restore its submit intent on a target switch.
            Effect.Start(() =>
            {
                if (ApplyOpen && (Preview is not { } diff || !CanApply(diff))) ApplyOpen = false;
            });
            return Column(
                Row(Text(TitleText).FontSize(19).FontWeight(600).Grow(),
                    ActionIcon(I.Dismiss20Regular, Words.Close, Cancel).Enabled(() => !Busy).TestId("workload-cancel"))
                    .AlignItems(Align.Center),
                ScrollView(Column(Text(Identity).FontWeight(600).Wrap().SelectionArea(),
                    Text(WorkloadRisk(action, row)).Color(ThemeColors.Caution).Wrap()).Gap(5))
                    .Height(row == null ? 86 : 112),
                Column(Dynamic(Content)).Theme(t => shell.Options.CodeTheme(t, shell.Options.EditorScheme, shell.Options.EditorSize))
                    .Border(1, Line).CornerRadius(6).Grow(),
                Row(Text(() => Busy ? Words.Working : !Current ? Words.ListExpired : Error != "" ? Error :
                        Discarding ? Words.UnsavedWarning : Preview is { } d ?
                            LocalText($"One use · expires {d.Expires.LocalDateTime:HH:mm:ss}", $"仅限一次 · {d.Expires.LocalDateTime:HH:mm:ss} 到期") :
                            Draft != null ? LocalText("Dry run sends YAML to Kubernetes.", "预演会将 YAML 发送至 Kubernetes。") : "")
                        .Color(() => Error == "" ? Muted : ThemeColors.Critical).Grow().Wrap().LiveRegion().TestId("workload-status"),
                    Show(() => !Current && !Discarding, () => Button(Words.Close, Cancel),
                        () => Dynamic(Controls)).Enabled(() => !Busy)).Gap(8).AlignItems(Align.Center))
                .Width(() => Math.Min(1120, window.Size.Width * .95f)).Height(() => Math.Min(780, window.Size.Height * .92f))
                .Padding(18).Gap(9).Background(Paper).CornerRadius(9).FontSize(13);
        }

        protected override Node Build()
        {
            if (action == WorkloadAction.Create) return BuildCreate();
            var window = AppWindow.Of(this);
            revoked = owner.Lease.Lifetime.Register(() => window.Post(() =>
            {
                if (!IsMounted) return;
                if (Deleting || Draft == null) Close();
                else Forget();
            }));
            return Column(Deleting ? DeletePanel(window) : EditorPanel(window))
                .AlignItems(Align.Center).Justify(Justify.Center).Background(Color.Hex(0x000000).WithAlpha(.4f))
                .FocusScope(contain: true).AccessibleName(TitleText)
                .Semantics(s => s.Role(SemanticRole.Dialog).Modal()).Shortcut(new(Key.Escape), Cancel);
        }
    }
}
