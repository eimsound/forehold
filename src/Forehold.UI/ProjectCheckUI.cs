using Forehold.Connections;
using Fuju.Accessibility;
using Fuju.Editor;
using static Fuju.Editor.EditorUI;
using Finding = Forehold.Desktop.ProjectCheck.Finding;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    Node ProjectReference(ResourceRow row) => Engine is { } engine
        ? new CheckEntry(this, engine.Lease, row) : Caption(Words.ReconnectRequired);

    static string ChooseReference => Chinese ? "选择本地工程…" : "Choose local project…";
    static string CheckSummary(ProjectCheck.Pin p) => Chinese
        ? $"同名服务 {p.Shared}/{p.Local} · 镜像名差异 {p.Differences} · 缺少 {p.Missing} · 待定 {p.Unresolved} · 一次性 {p.OneOffs}"
        : $"Shared service names {p.Shared}/{p.Local} · Image differences {p.Differences} · Missing {p.Missing} · Unresolved {p.Unresolved} · One-offs {p.OneOffs}";

    // The entry belongs to the mounted project selection. No cache keyed by project name.
    internal sealed partial class CheckEntry(Shell shell, SessionLease lease, ResourceRow row) : Component
    {
        [State] internal partial ProjectCheck.Pin? Pinned { get; set; }
        CancellationTokenRegistration expiry;
        CheckDialog? dialog;

        internal bool Current => IsMounted && shell.Engine?.Lease == lease && shell.slot?.Current == lease &&
            SameConnection(shell.Target, lease.Profile) && ReferenceEquals(shell.Selected, row) && !lease.Lifetime.IsCancellationRequested;

        void Open()
        {
            if (!Current || dialog != null || shell.Saving || WindowHost is not { } host) return;
            dialog = new(this, shell, lease, row);
            shell.Saving = true;
            try { host.ShowOverlay(dialog, modal: true); }
            catch { Closed(); throw; }
        }

        internal void Closed()
        {
            dialog = null;
            shell.Saving = false;
        }

        void ClearReference()
        {
            Pinned = null;
            if (dialog != null) WindowHost?.RemoveOverlay(dialog);
        }

        protected override void OnUnmount()
        {
            expiry.Dispose();
            ClearReference();
            base.OnUnmount();
        }

        protected override Node Build()
        {
            expiry = lease.Lifetime.Register(() => shell.window.Post(() => { if (IsMounted) ClearReference(); }));
            return Column(Row(Button(ChooseReference, Open).Enabled(FilePicker.IsSupported).TestId("project-check"),
                Show(() => Pinned != null, () => SubtleButton(Chinese ? "解除绑定" : "Unpin", ClearReference)
                    .TestId("project-unpin"))).Gap(6),
                Text(() => Pinned is { } pin
                    ? (Chinese ? "仅供参考" : "Reference only") + $" · {pin.Digest[..12]}\n" + CheckSummary(pin)
                    : Chinese ? "仅在本地核对，不授予写入权限。" : "Compare locally without granting write access.")
                    .Color(Muted).FontSize(12).Wrap().TestId("project-reference")).Gap(5).Padding(12, 0);
        }
    }

    internal sealed partial class CheckDialog(CheckEntry owner, Shell shell, SessionLease lease, ResourceRow project) : ModalDialog
    {
        [State] internal partial bool Busy { get; set; }
        [State] internal partial string Status { get; set; } = "";
        [State] private partial FileItem? SelectedFile { get; set; }
        [State] internal partial ProjectCheck.Review? Result { get; set; }
        [State] internal partial CodeDocument? Draft { get; set; }
        [State] private partial bool Discard { get; set; }
        [State] private partial bool Dirty { get; set; }
        string source = "";

        bool Current => !Released && IsMounted && owner.Current;

        void Close()
        {
            if (Busy) WindowHost?.RemoveOverlay(this);
            else CloseOverlay();
        }

        void RequestClose()
        {
            if (Dirty && Current) Discard = true;
            else Close();
        }

        protected override void OnRelease()
        {
            if (Draft != null) Draft.TextChanged -= Changed;
            owner.Closed();
        }

        protected override void OnUnmount()
        {
            base.OnUnmount();
            source = "";
            Draft = null;
            SelectedFile = null;
            Result = null;
        }

        async Task Run(Func<CancellationToken, Task> work)
        {
            if (Busy || !Current) return;
            using var request = CancellationTokenSource.CreateLinkedTokenSource(Unmounted, lease.Lifetime);
            Busy = true;
            Status = "";
            try { await work(request.Token); }
            catch (Exception e)
            {
                if (Current) Status = e switch
                {
                    OperationCanceledException or TimeoutException => Words.CanceledOrTimedOut,
                    InvalidDataException => Chinese ? "请选择符合限制的单份 UTF-8 Compose YAML（最多 256 KiB）。"
                        : "Choose a single UTF-8 Compose YAML document within the limits (256 KiB maximum).",
                    _ => Words.FileOperationFailed
                };
            }
            finally { if (IsMounted) Busy = false; }
        }

        Task Pick() => Run(async token =>
        {
            var file = await FilePicker.PickFile(new() { Title = ChooseReference, Types = [new("YAML", "yaml", "yml")] }, token);
            if (!Current || file == null) return;
            owner.Pinned = null;
            source = "";
            Result = null;
            SelectedFile = null;
            if (Path.GetExtension(file.Name).ToLowerInvariant() is not (".yaml" or ".yml"))
                throw new InvalidDataException();
            SelectedFile = file;
        });

        static string FileLabel(string name) => name;

        Task Compare() => Run(async token =>
        {
            if (SelectedFile is not { } file) return;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var stop = timeout.Token;
            var snapshot = await Task.Run(async () =>
            {
                await using var input = await YamlFiles.OpenProject(file, stop);
                return await ProjectCheck.Read(input, project, stop);
            }, stop).WaitAsync(stop);
            stop.ThrowIfCancellationRequested();
            if (!Current || SelectedFile != file) return;
            source = snapshot.Text;
            owner.Pinned = snapshot.Review.Summary;
            Result = snapshot.Review;
            SelectedFile = null;
        });

        void View()
        {
            if (!Current || Busy || Result == null || Draft != null) return;
            var draft = new CodeDocument(source);
            draft.TextChanged += Changed;
            Draft = draft;
        }

        void Back()
        {
            if (!Current || Busy || Dirty || Draft == null) return;
            Draft.TextChanged -= Changed;
            Draft = null;
        }

        void Changed(DocumentChange change)
        {
            Dirty = true;
            Status = "";
        }

        Task Export() => Run(async token =>
        {
            if (Draft is not { } draft || Discard) return;
            if (draft.Length > ProjectCheck.MaxBytes) throw new InvalidDataException();
            int version = draft.Version;
            var text = draft.Text;
            if (ProjectCheck.Utf8.GetByteCount(text) > ProjectCheck.MaxBytes || text.Contains('\0'))
                throw new InvalidDataException();
            var name = $"compose-{Guid.NewGuid():N}.yaml";
            if (!await YamlFiles.ExportProject(name, text, () => Current && draft.Version == version, token)) return;
            if (!Current || draft.Version != version) return;
#if FOREHOLD_WEB
            Status = Chinese ? "已请求导出本地副本。" : "Local export requested.";
#else
            Status = Words.Exported(name);
#endif
        });

        static string FindingText(Finding result) => result switch
        {
            Finding.SameText => Chinese ? "镜像名相同" : "Same image text",
            Finding.Different => Chinese ? "镜像名不一致" : "Image mismatch",
            Finding.NotLocal => Chinese ? "本地未列出" : "Missing locally",
            Finding.NotObserved => Chinese ? "未观察到" : "Not observed",
            Finding.Ambiguous => Chinese ? "多义或冲突" : "Ambiguous",
            Finding.OneOff => Chinese ? "一次性运行" : "One-off",
            _ => Words.Unknown
        };

        static Node Item(ProjectCheck.Line line)
        {
            var count = Chinese ? $"成员 {line.Members}" : $"Members {line.Members}";
            if (line.UncertainRoles > 0)
                count += Chinese ? $" · 一次性状态未知 {line.UncertainRoles}" : $" · One-off status unknown {line.UncertainRoles}";
            var tone = line.Result switch
            {
                Finding.Different => ThemeColors.Critical,
                Finding.SameText or Finding.OneOff => Muted,
                _ => ThemeColors.Caution
            };
            var images = (Chinese ? "本地  " : "Local  ") + (line.Local ?? "—") +
                (Chinese ? "    /    已观察  " : "    /    Observed  ") + (line.Observed ?? "—");
            return Column(Row(Title(line.Service ?? Words.Unknown).Grow(), Caption(count),
                    Text(FindingText(line.Result)).Color(tone).FontWeight(600)).Gap(12),
                Caption(images).ToolTip(images)).Padding(12, 7).Gap(3).Height(58).TestId("project-check-row");
        }

        Node Results(ProjectCheck.Review review) => Column(
            Text(CheckSummary(review.Summary)).Wrap().FontWeight(600),
            Text(Chinese ? "仅比较名称，不能证明工程或镜像身份。一次性运行单列。变量、继承、合并及无法安全显示的值视为未知。"
                : "Names cannot prove project or image identity. One-offs are separate. Variables, inheritance, merges and unsafe values are unknown.")
                .Wrap().Color(Muted),
            Text(Chinese ? "配置含外部引用、重复或无法解析的服务，无法完整核对。"
                : "External, duplicate or unresolved definitions prevent a complete comparison.")
                .Wrap().Color(ThemeColors.Caution).Visible(review.Incomplete),
            HRule(),
            List(() => review.Lines, item => (item.Service, item.Result == Finding.OneOff), Item)
                .ItemExtent(58).Grow().TestId("project-check-list"),
            Row(Button(ChooseReference, Pick).TestId("project-replace"),
                Text(Chinese ? "原文可能含密钥。" : "The source may contain secrets.").Color(ThemeColors.Caution).Wrap().Grow(),
                Button(Chinese ? "允许查看本地 YAML" : "Allow viewing local YAML", View).TestId("project-view"))
                .Gap(12).AlignItems(Align.Center).Enabled(() => !Busy)).Gap(8).Grow();

        Node Setup() => Column(
            Text(Chinese ? "选择你信任的本地 Compose 文件。点击核对并绑定后才读取文件，仅与当前缓存的服务和镜像名对比。"
                : "Choose a trusted local Compose file. Compare and pin reads it once against cached services and image names.").Wrap(),
            Text(Chinese ? "不使用标签路径，不展开变量或引用，不运行命令，不上传文件。仅为当前选择保留摘要。"
                : "No label paths, expansion, commands or uploads. Only a summary stays with this selection.").Wrap().Color(Muted),
            Row(Button(Words.Choose, Pick).TestId("project-file"),
                Text(() => SelectedFile is { } file ? FileLabel(file.Name) : Words.NotSelected).MaxLines(1).Grow())
                .Gap(10).AlignItems(Align.Center).Enabled(() => !Busy),
            Caption("Compose YAML · UTF-8 · ≤ 256 KiB"),
            Spacer(),
            Row(Spacer(), Button(Words.Cancel, Close),
                AccentButton(Chinese ? "核对并绑定" : "Compare and pin", Compare)
                    .Enabled(() => !Busy && SelectedFile != null).TestId("project-compare")).Gap(10)).Gap(14).Grow();

        Node Editor(CodeDocument draft) => Column(
            Text(Chinese ? "仅编辑本地副本。核对结果仍对应原文。导出可能包含密钥，请选择新的私密文件。"
                : "Local draft only. Results refer to the original. Exports may contain secrets. Choose a new private file.")
                .Wrap().Color(ThemeColors.Caution),
            Column(CodeEditor(draft).Language(SyntaxLanguage.Yaml).TabSize(2).InsertSpaces(true)
                .ReadOnly(() => Busy || Discard).AccessibleName("Compose YAML").TestId("project-code").Grow())
                .Theme(t => shell.Options.CodeTheme(t, shell.Options.EditorScheme, shell.Options.EditorSize))
                .Border(1, Line).Grow(),
            Row(Button(Chinese ? "返回核对结果" : "Back to comparison", Back)
                .Enabled(() => !Busy && !Dirty).TestId("project-back"), Spacer(), Dynamic(() => Discard
                ? Row(Button(Words.KeepEditing, () => Discard = false),
                    Button(Words.DiscardChanges, Close).TestId("project-discard")).Gap(8)
                : Button(Words.ExportYAML, Export).Enabled(() => !Busy && (OperatingSystem.IsBrowser() || FilePicker.CanPickFolder))
                    .TestId("project-export")))).Gap(10).Grow();

        protected override Node Build()
        {
            var window = AppWindow.Current;
            var title = Chinese ? "绑定本地工程 · 仅供参考" : "Local project · Reference only";
            return DialogSurface(Column(
                Row(Text(title).FontSize(19).FontWeight(600).Grow(),
                    ActionIcon(I.Dismiss20Regular, Words.Close, RequestClose).TestId("project-close")).AlignItems(Align.Center),
                Row(Text(() => $"{shell.ConnectionLabel(lease)}  /  {FileLabel(project.Id)}")
                        .FontSize(12).Color(Muted).MaxLines(1).Grow(),
                    Text(() => Result is { } result ? $"SHA-256 · {result.Summary.Digest[..12]}…" : "")
                        .Color(Muted).FontSize(12)),
                Text(Chinese ? "只读核对，不授予 Compose 或引擎写入权限。" :
                    "Read-only comparison. No Compose or engine write access is granted.").Color(Blue).Wrap(),
                Dynamic(() => PageEntrance(Draft is { } draft ? Editor(draft) : Result is { } review ? Results(review) : Setup())),
                Text(() => Busy ? Words.Working : Status).Color(Muted).LiveRegion().Wrap().TestId("project-status"))
                .Width(() => Math.Min(860, window.Size.Width * .94f))
                .Height(() => Math.Min(Result == null ? 390 : 720, window.Size.Height * .92f))
                .Padding(22, 18).Gap(10).Background(Paper).CornerRadius(9).FontSize(13))
                .Provide(UiLocale.Key, UiText.Locale).AccessibleName(title)
                .Semantics(s => s.Role(SemanticRole.Dialog).Modal()).Shortcut(new(Key.Escape), RequestClose);
        }
    }
}
