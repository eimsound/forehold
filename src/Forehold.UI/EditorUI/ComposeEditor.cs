using Lifecycle = Forehold.Projects.Operation;
using Forehold.Desktop.Manifests;
using Fuju.Editor;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using static Fuju.Editor.EditorUI;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    static string RebuildLabel => Chinese ? "重建失败的服务…" : "Rebuild failed services…";

    static bool NeedsAttention(ResourceRow member) => member.Container is { } c &&
        (c.Status?.Contains("(unhealthy)", StringComparison.OrdinalIgnoreCase) == true ||
         !string.IsNullOrWhiteSpace(c.State) && !c.State.Equals("running", StringComparison.OrdinalIgnoreCase) &&
         !c.State.Equals("unknown", StringComparison.OrdinalIgnoreCase));

    static bool Candidate(ResourceRow project, ResourceRow member) =>
        member.Container is { OneOff: not true, Service.Length: > 0 } c && c.Project == project.Id;

    Node ComposeButtons(ResourceRow row)
    {
        var failed = row.Members?.Any(m => Candidate(row, m) && NeedsAttention(m)) == true;
        void Open(bool rebuild) => ShowCompose(row, failed, rebuild);

        return Row(AccentButton(Words.EditYAML, () => Open(false)).TestId("compose-editor"),
            Button(RebuildLabel, () => Open(true)).Enabled(() => failed).TestId("compose-rebuild")
                .ToolTip(Chinese ? "核对工程后仅预览影响" : "Review the project to preview impact only"))
            .AlignItems(Align.Start).Gap(6).Padding(12, 0);
    }

    internal sealed partial class ComposeDialog
    {
        [State] internal partial bool Dirty { get; set; }
        [State] internal partial bool Discard { get; set; }
        [State] internal partial bool Blocked { get; set; }
        [State] private partial DiffEditorNode? Changes { get; set; }
        [State] private partial bool Wrap { get; set; }
        CodeEditorNode editor = null!;
        bool savingFile;
        int testVersion, navigateLine;
        bool CanSave => !Blocked && review.Capabilities.Save;
        bool CanTest => !Blocked && review.Capabilities.Test;
        bool Allows(Lifecycle operation) => !importing && review.Capabilities.Actions.Contains(operation);

        void DraftChanged(DocumentChange change)
        {
            if (Page is Stage.Actions or Stage.Impact or Stage.Deploy)
            {
                if (work != null) _ = work.CancelAsync();
                BackToDocument();
            }
            if (!Draft.Diagnostics.IsEmpty)
                Draft.TrySetDiagnostics(LocalYaml.DiagnosticsSource, Draft.Version, []);
            Message = Error = "";
            Changes = null;
            Discard = false;
            Dirty = LocalYaml.Different(Draft, document.Text, change.Start);
        }

        void RequestClose()
        {
            if (savingFile) return;
            if (work != null)
            {
                _ = work.CancelAsync();
                if (Page is Stage.Actions or Stage.Deploy) return;
            }
            if (Dirty)
            {
                Discard = true;
            }
            else Close();
        }

        void Edit()
        {
            Changes = null;
            Discard = false;
            editor.Focus();
        }

        bool SameRevision(int version)
        {
            Check();
            return Draft.Version == version;
        }

        Task Save()
        {
            if (Page != Stage.Edit || !Dirty || !CanSave || work != null) return Task.CompletedTask;
            return Run(Words.Saving, async token =>
            {
                savingFile = true;
                try
                {
                    if (Draft.Length > ComposeDocument.MaxBytes) throw new InvalidDataException();
                    int version = Draft.Version;
                    var text = Draft.Text;
                    var saved = await host.SaveAsync(text, token);
                    Check();
                    document = saved;
                    Changes = null;
                    Dirty = LocalYaml.Different(Draft, saved.Text);
                    if (Draft.Version != version) return;
                    Message = Words.FileSaved;
                    if (Discard && !Dirty) Close();
                }
                finally { savingFile = false; }
            });
        }

        Task Compare() => Run(Words.Comparing, token =>
        {
            // The native patience diff runs at node construction on the UI thread.
            // Bound both inputs before flattening the rope or allocating comparison rows.
            if (Draft.Length > LocalYaml.MaxChars || Draft.LineCount > LocalYaml.MaxLines || !LocalYaml.Fits(document.Text))
                Error = Words.DiffLimit;
            else if (Changes == null)
            {
                token.ThrowIfCancellationRequested();
                Changes = DiffEditor(document.Text, Draft.Text).AccessibleName(Words.SavedVsCurrent).TestId("yaml-comparison");
            }
            return Task.CompletedTask;
        });

        void ReviewTest()
        {
            if (Page != Stage.Edit || !CanTest || work != null || Discard) return;
            Changes = null;
            testVersion = Draft.Version;
            Error = Message = "";
            _ = Run(Words.TestingCompose, async token =>
            {
                if (Draft.Length > ComposeDocument.MaxBytes) throw new InvalidDataException();
                var text = Draft.Text;
                var version = testVersion;
                if (host is IComposeTestPreparation preparation)
                {
                    await preparation.PrepareAsync(text, token);
                    token.ThrowIfCancellationRequested();
                    if (!SameRevision(version)) return;
                }
                var code = await host.TestAsync(text, token);
                token.ThrowIfCancellationRequested();
                if (!SameRevision(version)) return;
                if (code == 0) Message = Words.TestPassed;
                else Error = Words.TestFailed(code.ToString());
            });
        }

        Task Diagnose() => Page != Stage.Edit || Changes != null
            ? Task.CompletedTask : Run(Words.CheckingYAMLSyntax, async token =>
        {
            if (Draft.Length > ComposeDocument.MaxBytes) throw new InvalidDataException();
            var text = Draft.Text;
            int version = Draft.Version;
            var issue = await Task.Run(() => LocalYaml.Inspect(text, token), token);
            token.ThrowIfCancellationRequested();
            if (!SameRevision(version)) return;
            if (!Draft.TrySetDiagnostics(LocalYaml.DiagnosticsSource, version, issue is { } item ? [item] : [])) return;
            if (issue == null) { Message = Words.SyntaxPassed; return; }
            Error = issue.Value.Note!;
            editor.Focus();
            editor.GoToDiagnostic(0);
        });

        Task Export() => Run(Words.Exporting, async token =>
        {
            var name = Path.GetFileNameWithoutExtension(document.FilePath) + ".export.yaml";
            int version = Draft.Version;
            bool CurrentDraft() => !token.IsCancellationRequested && SameRevision(version);
            if (await host.ExportAsync(name, Draft.Text, CurrentDraft, token) && CurrentDraft())
                Message = Words.Exported(name);
        });

        Node Result() => Text(() => Busy != "" ? Busy :
                Error != "" ? (Page == Stage.Edit && Draft.Diagnostics is [var mark] && mark.Note == Error ? Words.JumpToSyntaxError : Error) :
                Message != "" ? Message :
                Page == Stage.Edit ? Words.TestScope : "")
            .Color(() => Busy != "" ? Muted : Error != "" ? ThemeColors.Critical : Message != "" ? ThemeColors.Success : Muted)
            .FontSize(13).Wrap().Grow().LiveRegion().TestId("yaml-status");

        Node Diff(DiffEditorNode comparison)
        {
            int added = 0, removed = 0;
            foreach (var change in comparison.Hunks)
            {
                added += change.ModifiedCount;
                removed += change.OriginalCount;
            }
            Effect.Start(() => comparison.Inline = shell.window.Size.Width < 960);
            AppWindow.Current.Post(() => { if (comparison.IsMounted) comparison.Focus(); });
            return Column(
                Row(Caption(Words.SavedVsCurrent), Caption(EditorStrings.Current.DiffKeys).Grow(),
                    Text($"+ {added}").Color(ThemeColors.Success),
                    Text($"− {removed}").Color(ThemeColors.Critical))
                    .Gap(12).Padding(12, 7).Background(Side),
                comparison.Grow()).Grow();
        }

        Node Footer() => Row(Result(),
            Show(() => Busy != "", () => CancelButton().Visible(() => !savingFile),
                () => Dynamic(() =>
                {

                    return Row(Discard ? Row(Button(Words.KeepEditing, Edit).TestId("yaml-continue"),
                                Button(Words.DiscardChanges, Close).TestId("yaml-discard")).Gap(8)
                            : Button(Words.Test, ReviewTest).ToolTip(CliHint).Enabled(() => CanTest).TestId("yaml-test"),
                        AccentButton(Words.Save, Save).Enabled(() => Dirty && CanSave).ToolTip("Ctrl + S").TestId("yaml-save")).Gap(8);
                }))).Gap(10).AlignItems(Align.Center);

        Node EditorPane()
        {
            editor = CodeEditor(Draft).Language(SyntaxLanguage.Yaml)
                .TabSize(2).InsertSpaces(true).WordWrap(() => Wrap).ReadOnly(() => Busy != "")
                .AccessibleName(Words.ComposeEditor).TestId("yaml-code");
            var current = editor;
            AppWindow.Current.Post(() =>
            {
                if (!current.IsMounted) return;
                current.Focus();
                if (navigateLine > 0) current.GoToLine(navigateLine);
                navigateLine = 0;
            });
            var tabs = SelectorBar(() => Changes == null ? 0 : 1, index =>
            {
                if (index == 0) Edit();
                else if (Changes == null) _ = Compare();
            }, SelectorBarItem(Words.Edit).ItemContainer(button => button.TestId("yaml-edit")),
                SelectorBarItem(Words.CompareChanges).ItemContainer(button => button.TestId("yaml-diff")));
            var export = Button(Words.ExportYAML, Export).TestId("yaml-export");
            if (host is IComposeFiles) export.ToolTip(Words.ExportHint);
            return Column(
                Row(tabs,
                    Show(() => !importing, () => Button(ActionsTitle, BeginActions).ToolTip(CliHint)
                        .Enabled(() => HasActions && !Dirty && !Blocked && !Discard).TestId("compose-actions")),
                    Text(Words.Unsaved).Color(ThemeColors.Caution).Visible(() => Dirty), Spacer(),
                    Button(Words.CheckSyntax, Diagnose).ToolTip("F8").Visible(() => Changes == null).TestId("yaml-check"),
                    export)
                    .Gap(10).AlignItems(Align.Center).Enabled(() => Busy == ""),
                Column(editor.Grow().Visible(() => Changes == null),
                    Dynamic(() => Changes is { } comparison ? PageEntrance(Diff(comparison)) : Row()),
                    Row(Caption(Path.GetFileName(document.FilePath)).Grow().ToolTip(document.FilePath),
                        Show(() => host is IComposeDeployment, () => Button(DeployTitle, BeginDeployment).ToolTip(CliHint).TestId("compose-deploy")
                            .Enabled(() => CanTest && !Dirty && !Blocked && !Discard && Busy == "")),
                        Button(ImpactTitle, BeginImpact).TestId("compose-impact")
                            .Visible(() => !importing)
                            .Enabled(() => hasFailures && !Dirty && !Blocked && !Discard && Busy == ""),
                        Text(() => Words.LineCount(Draft.LineCount)).FontSize(12).Color(Muted),
                        CheckBox(Words.WordWrap, () => Wrap, value => Wrap = value).Visible(() => Changes == null))
                        .Gap(12).Padding(10, 1).AlignItems(Align.Center).Background(Side))
                    .Theme(t => shell.Options.CodeTheme(t, shell.Options.EditorScheme, shell.Options.EditorSize))
                    .Border(1, Line).CornerRadius(6).Grow(),
                Text(Words.UnsavedWarning).Color(ThemeColors.Caution).Visible(() => Discard),
                Text(Words.BaselineExpired).Wrap().Color(ThemeColors.Critical).Visible(() => Blocked),
                Footer()).Gap(10).Grow();
        }

        static string ActionText(string english, string chinese) => Chinese ? chinese : english;
        string DialogTitle => Page switch
        {
            Stage.Deploy => DeployTitle,
            Stage.Impact => ImpactTitle,
            Stage.Actions => ActionsTitle,
            Stage.Edit => Words.EditYAML,
            _ => importing ? ImportTitle : rebuild ? $"{ImpactTitle} · {Words.OpenComposeYAML}" : Words.OpenComposeYAML
        };

        static string ImpactTitle => ActionText("Rebuild impact preview", "重建影响预览");
        sealed record ServiceImpact(string Name, int Failed, ResourceRow[] Replicas, int Line);
        ServiceImpact[] affected = [];
        ComposeBaseline? analyzed;
        [State] private partial ServiceImpact? FocusedService { get; set; }

        // These literal locations are navigation hints only. Do not resolve includes, merges or profiles.
        internal static Dictionary<string, int> ServiceLines(string yaml, CancellationToken token)
        {
            var lines = new Dictionary<string, int>(StringComparer.Ordinal);
            using var reader = new StringReader(yaml);
            var parser = new Parser(reader);
            try
            {
                parser.Consume<StreamStart>();
                parser.Consume<DocumentStart>();
                parser.Consume<MappingStart>();
                bool found = false;
                while (!parser.TryConsume<MappingEnd>(out _))
                {
                    token.ThrowIfCancellationRequested();
                    if (parser.Consume<Scalar>().Value != "services")
                    {
                        parser.SkipThisAndNestedEvents();
                        continue;
                    }
                    if (found) return [];
                    found = true;
                    parser.Consume<MappingStart>();
                    while (!parser.TryConsume<MappingEnd>(out _))
                    {
                        token.ThrowIfCancellationRequested();
                        var key = parser.Consume<Scalar>();
                        if (!lines.TryAdd(key.Value, (int)key.Start.Line)) lines[key.Value] = 0;
                        parser.SkipThisAndNestedEvents();
                    }
                }
                parser.Consume<DocumentEnd>();
                parser.Consume<StreamEnd>();
                return lines;
            }
            catch (YamlException) { return []; }
        }

        Task BeginImpact()
        {
            if (Page != Stage.Edit || !hasFailures || Dirty || Blocked || Discard) return Task.CompletedTask;
            return Run(Words.PreparingPreview, AnalyzeImpact);
        }

        async Task AnalyzeImpact(CancellationToken token)
        {
            Changes = null;
            if (ReferenceEquals(analyzed, document))
            {
                Page = Stage.Impact;
                return;
            }
            var version = Draft.Version;
            var yaml = document.Text;
            var services = await Task.Run(() =>
            {
                var profile = lease.ProfileId.ToString();
                var lines = ServiceLines(yaml, token);
                var groups = (row.Members ?? []).Where(m => Candidate(row, m))
                    .GroupBy(m => m.Container!.Service!, StringComparer.Ordinal);
                var result = new List<ServiceImpact>();
                foreach (var group in groups)
                {
                    token.ThrowIfCancellationRequested();
                    int failed = group.Count(NeedsAttention);
                    if (failed == 0) continue;
                    if (group.Any(m => m.Container!.Source.Generation != lease.Generation ||
                        m.Container.Source.Profile != profile)) throw new OperationCanceledException();
                    result.Add(new(group.Key, failed, [.. group.OrderByDescending(NeedsAttention)
                        .ThenBy(m => m.Container!.Ordinal).ThenBy(m => m.Id, StringComparer.Ordinal)],
                        lines.GetValueOrDefault(group.Key)));
                }
                return result.OrderBy(s => s.Name, StringComparer.Ordinal).ToArray();
            }, token);
            token.ThrowIfCancellationRequested();
            if (!SameRevision(version) || Page != Stage.Edit || Dirty || Blocked || services.Length == 0) return;
            analyzed = document;
            affected = services;
            FocusedService = services[0];
            Page = Stage.Impact;
        }

        bool ImpactCurrent()
        {
            if (Page != Stage.Impact || work != null || Dirty || Blocked) return false;
            try { Check(); return true; }
            catch (OperationCanceledException) { Error = Words.EditorConnectionExpired; return false; }
        }

        void OpenReplica(ResourceRow member)
        {
            if (!ImpactCurrent() || shell.containers == null ||
                (shell.Area == Section.Projects ? shell.Data?.Source != shell.containers :
                    shell.Area != Section.Containers || !shell.Page.Contains(row))) return;
            Close();
            shell.Navigate(Section.Containers);
            if (shell.Area != Section.Containers) return;
            shell.FilterBy = InventoryFilter.All;
            shell.Query = member.Id;
            _ = shell.Project(member: member);
        }

        Node ImpactReplica(ResourceRow member)
        {
            var item = member.Container!;
            var state = EngineState(Known(item.State));
            bool failed = NeedsAttention(member);
            var reason = failed ? ActionText("Needs attention", "需关注") :
                ActionText("Same service", "同服务副本");
            var role = item.OneOff == null ? ActionText(" · One-off status unknown", " · 是否一次性运行未知") : "";
            return Column(HRule(),
                Row(Text($"{member.Cells[0]} · {state} · {reason}{role}").Wrap().Grow().FontWeight(600)
                        .Color(failed ? ThemeColors.Caution : ThemeColors.Foreground),
                    Button(ActionText("Container", "查看容器"), () => OpenReplica(member)).TestId("impact-container-" + member.Id))
                    .AlignItems(Align.Center).Gap(6),
                Text($"{Known(item.Image)} · {Known(item.Status)}").Wrap().Color(Muted),
                Text(member.Id).Wrap().FontSize(12)).Gap(4).Padding(6);
        }

        Node ServiceDetails(ServiceImpact service)
        {
            var line = service.Line;
            return Column(Text($"compose up -d · {service.Name}").Wrap().MaxLines(2).ToolTip(service.Name).FontWeight(600).SelectionArea(),
                line == 0 ? Text(ActionText("No unique YAML entry. Check syntax and included files.",
                        "未找到唯一的服务条目，请检查语法和引用文件。")).Wrap().Color(ThemeColors.Caution)
                    : Button(ActionText($"Show YAML · line {line}", $"查看 YAML · 第 {line} 行"), () =>
                    {
                        if (!ImpactCurrent()) return;
                        navigateLine = line;
                        BackToDocument();
                    }).TestId("impact-yaml"),
                List(() => service.Replicas, m => m.Id, ImpactReplica).SelectionArea().Grow()
                    .TestId("impact-replicas")).Gap(6).Grow();
        }

        Node ImpactPane()
        {
            var total = affected.Sum(s => s.Replicas.Length);
            var stamp = shell.Data?.At.ToString("yyyy-MM-dd HH:mm:ss");
            return Column(Text(ActionText(
                    "Analysis only. This preview runs no commands and creates no containers. It cannot predict replacements or dependency changes, or establish deployment safety.",
                    "仅分析影响，预览不会执行命令或创建容器。无法预测替换、依赖变更或证明部署安全。")).Wrap().Color(ThemeColors.Caution),
                ScrollView(Text(ActionBinding).Wrap().Padding(8).SelectionArea())
                    .Height(() => Math.Clamp(shell.window.Size.Height - 530, 45, 120)).Background(Side),
                Text(ActionText($"Cached inventory · {stamp} · Services {affected.Length} · Replicas {total}",
                    $"缓存清单 · {stamp} · {affected.Length} 个服务 · {total} 个副本")).FontWeight(600).Wrap(),
                Text(ActionText("A service with a non-running or unhealthy replica may be affected as a whole. Known one-offs excluded. Ownership unverified.",
                    "按未运行或不健康的成员筛选服务，影响可能涉及同服务全部副本。已排除已知一次性容器。标签和 YAML 位置无法证实归属。")).Wrap().Color(Muted),
                Row(ListView(() => affected, s => s, s =>
                        Column(Text(s.Name).MaxLines(1).ToolTip(s.Name).FontWeight(600),
                            Caption(ActionText("Needs attention", "需关注") + $" · {s.Failed} / {s.Replicas.Length}")).Gap(4))
                    .ItemHeight(58).TypeAheadText(s => s.Name)
                    .Selects(() => FocusedService, service => { if (service != null) FocusedService = service; })
                    .ItemContainer((s, row) => row.TestId("impact-service-" + s.Name))
                    .Width(() => Math.Min(260, shell.window.Size.Width * .26f)).TestId("impact-services"),
                    VRule(), Dynamic(() => ServiceDetails(FocusedService!))).Gap(10).Grow(),
                Row(Result(), Button(Words.BackToEditor, BackToDocument).TestId("impact-back"),
                    Button(Words.Test, () =>
                    {
                        if (!ImpactCurrent() || !CanTest) return;
                        BackToDocument();
                        ReviewTest();
                    }).Enabled(() => CanTest).ToolTip(CliHint).TestId("impact-test"))
                    .Gap(8).AlignItems(Align.Center)).Gap(10).Grow();
        }

        static string ActionsTitle => ActionText("Project actions", "项目操作");
        static string WholeProject => ActionText("Whole project", "整个项目");
        static string ActionLabel(Lifecycle operation) => operation switch
        {
            Lifecycle.Start => Words.Start,
            Lifecycle.Stop => Words.Stop,
            Lifecycle.Restart => Words.Restart,
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };

        static string ChoiceLabel(Choice choice) => $"{ActionLabel(choice.Operation)} · {choice.Service ?? WholeProject}";

        [State] private partial Choice? SelectedAction { get; set; }
        [State] private partial ActionPreview? Preview { get; set; }
        [State] private partial ActionOutcome? Report { get; set; }
        CancellationTokenSource? expiry;
        int actionVersion;
        static string CliHint => ActionText("Requires the host CLI and saved files", "需要宿主 CLI 和已保存的文件");
        bool HasActions => Allows(Lifecycle.Start) || Allows(Lifecycle.Stop) || Allows(Lifecycle.Restart);

        void BeginActions()
        {
            if (Page != Stage.Edit || !HasActions || Dirty || Blocked || Discard || work != null) return;
            Changes = null;
            Error = Message = "";
            actionVersion = Draft.Version;
            Page = Stage.Actions;
        }

        void EndActions()
        {
            expiry?.Cancel();
            expiry?.Dispose();
            expiry = null;
            EndDeployment();
            host.ReleaseWriter();
            Preview = null;
            Report = null;
            SelectedAction = null;
        }

        void BackToDocument()
        {
            EndActions();
            Error = Message = "";
            Page = Stage.Edit;
        }

        bool SameAction(Choice choice) => Page == Stage.Actions && ReferenceEquals(SelectedAction, choice) && !Dirty &&
            !Blocked && Draft.Version == actionVersion && Allows(choice.Operation);

        async Task PrepareAction(Choice choice)
        {
            if (!SameAction(choice) || work != null || Preview != null) return;
            await Run(Words.PreparingPreview, async token =>
            {
                try
                {
                    var plan = await host.PreviewAction(choice, token);
                    token.ThrowIfCancellationRequested();
                    Check();
                    if (!SameAction(choice)) return;
                    if (plan == null || !ReferenceEquals(plan.Choice, choice) || plan.Targets.IsDefaultOrEmpty ||
                        plan.Targets.DistinctBy(t => t.Id).Count() != plan.Targets.Length)
                    {
                        Error = ActionText("Cannot verify the project and its regular replicas. Check the saved file, profiles and ownership.",
                            "无法核对项目及其常规副本。请检查已保存文件、配置档及归属。");
                        return;
                    }
                    Preview = plan;
                    WatchExpiry(plan.Expires);
                }
                finally { if (Preview == null) host.ReleaseWriter(); }
            });
            if (!shell.Options.ConfirmChanges && Preview is { } ready && Current) await SubmitAction(ready);
        }

        void WatchExpiry(DateTimeOffset expires)
        {
            expiry = new();
            _ = ExpirePreview(expires, expiry.Token);
        }

        async Task ExpirePreview(DateTimeOffset expires, CancellationToken token)
        {
            var remaining = expires - DateTimeOffset.UtcNow;
            if (remaining > TimeSpan.FromMinutes(1)) remaining = TimeSpan.FromMinutes(1);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, lease.Lifetime, host.WriterLifetime);
            if (remaining > TimeSpan.Zero)
                await Task.Delay(remaining, stop.Token).ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext |
                    ConfigureAwaitOptions.SuppressThrowing);
            if (token.IsCancellationRequested || !IsMounted) return;
            ExpireReview();
        }

        void ExpireReview()
        {
            EndActions();
            Error = Current ? Words.PreviewExpired : Words.EditorConnectionExpired;
        }

        bool CanSubmit(DateTimeOffset expires)
        {
            expiry?.Cancel();
            if (Current && !host.WriterLifetime.IsCancellationRequested && DateTimeOffset.UtcNow < expires) return true;
            ExpireReview();
            return false;
        }

        // Beyond confirmation, a lost reply or canceled request cannot prove that nothing ran.
        async Task<T> Confirm<T>(Func<Task<T>> submit, T unknown, CancellationToken token)
        {
            try
            {
                var result = await submit();
                return Current && !token.IsCancellationRequested ? result : unknown;
            }
            catch { return unknown; }
            finally { host.ReleaseWriter(); }
        }

        Task SubmitAction(ActionPreview plan)
        {
            if (work != null || !ReferenceEquals(Preview, plan) || Report != null || !SameAction(plan.Choice) ||
                !CanSubmit(plan.Expires)) return Task.CompletedTask;
            return Run(ActionText("Submitting and checking replicas…", "正在提交并核对副本…"), async token =>
            {
                var result = await Confirm(() => host.ConfirmAction(plan, token), ActionOutcome.Unknown, token);
                if (!IsMounted || !ReferenceEquals(Preview, plan) || !SameAction(plan.Choice)) return;
                if (!Enum.IsDefined(result.State) || result.Observed.IsDefault ||
                    result.Observed.DistinctBy(t => t.Id).Count() != result.Observed.Length)
                    result = ActionOutcome.Unknown;
                Report = result;
                if (result.State == Projects.State.Ready && result.Exit == 0 &&
                    result.Observed.Select(t => t.Id).ToHashSet().SetEquals(plan.Targets.Select(t => t.Id)))
                    Message = ActionText("Command exited successfully. Check the observed states.", "命令成功退出。请核对实际状态。");
                else if (result.State is Projects.State.Unknown or Projects.State.Ready || result.Exit != null)
                    Error = ActionText("Outcome unknown or partial. Check the engine before taking further action.",
                        "结果未知或仅部分完成。请先核对引擎状态。");
                else Error = ActionText("No command submitted. Review the project again.", "未提交命令，请重新核对项目。");
            });
        }

        Node ActionPicker()
        {
            var services = (row.Members ?? []).Select(m => m.Container).Where(c => c?.OneOff != true)
                .Select(c => c?.Service).OfType<string>().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            Node ActionsFor(string? service)
            {
                Node Pick(Lifecycle op) => Button(ActionLabel(op), () =>
                {
                    if (work != null || Page != Stage.Actions || SelectedAction != null || !Allows(op)) return;
                    Error = "";
                    SelectedAction = new(op, service);
                    _ = PrepareAction(SelectedAction);
                }).Enabled(() => Allows(op)).ToolTip(CliHint).TestId($"compose-{op}-{(service == null ? "project" : "service-" + service)}");
                return Row(Text(service ?? WholeProject).Wrap().FontWeight(600).Grow(),
                    Pick(Lifecycle.Start), Pick(Lifecycle.Stop), Pick(Lifecycle.Restart))
                    .Padding(10, 6).Gap(8).AlignItems(Align.Center);
            }
            return Column(Text(ActionText("Choose an action for existing replicas. The preview verifies membership using the saved project.",
                    "选择现有副本的操作。预览时会根据已保存的项目核对归属。")).Wrap().Color(Muted),
                ActionsFor(null).Background(Side), Title(ActionText("Observed services", "已发现的服务")),
                List(() => services, service => service, ActionsFor).Grow().TestId("compose-services")).Gap(8).Grow();
        }

        Node ReviewAction(Choice choice)
        {
            return Column(Text(ChoiceLabel(choice)).Wrap(), Text(ActionBinding).Wrap()).Gap(8).Grow();
        }

        Node ActionDetails(ActionPreview plan)
        {
            var result = Report;
            var observed = result?.Observed.ToDictionary(t => t.Id);
            string StateOf(ReplicaInfo t) => EngineState(t.Status) + (t.Health == null ? "" : $" · {EngineHealth(t.Health)}");
            var heading = result == null
                ? $"{Words.Expires}  {plan.Expires.ToLocalTime():yyyy-MM-dd HH:mm:ss zzz}"
                : ActionText("Reconciliation", "核对结果") + " · " + ActionText("Exit code", "退出码") + " " + (result.Exit?.ToString() ?? "—");
            return Column(Text($"{ChoiceLabel(plan.Choice)}  ·  {plan.Targets.Length}").Wrap().FontWeight(600),
                ScrollView(Text($"{Words.Session}  {plan.Generation}\n{ActionBinding}").Wrap().Padding(8).SelectionArea())
                    .Height(() => Math.Min(180, shell.window.Size.Height * .22f)).Background(Side),
                Text(heading).Wrap().Color(Muted),
                List(() => plan.Targets, t => t.Id, t =>
                {
                    var state = StateOf(t);
                    if (observed != null) state += " → " + (observed.TryGetValue(t.Id, out var after)
                        ? StateOf(after) : ActionText("Unverified", "未核实"));
                    return Column(HRule(), Text($"{t.Service}  ·  {t.Name ?? "—"}  ·  {state}").Wrap().FontWeight(600),
                        Text(t.Id).Wrap().FontSize(12).Color(Muted)).Gap(4).Padding(6);
                }).SelectionArea().Grow().TestId("compose-targets")).Gap(8).Grow();
        }

        Node ActionsPane() => Column(
            Dynamic(() => Preview is { } plan ? ActionDetails(plan) :
                SelectedAction is { } choice ? ReviewAction(choice) : ActionPicker()).Enabled(() => Busy == ""),
            Row(Result(), Dynamic(() =>
            {
                if (Busy != "") return CancelButton().TestId("compose-cancel");
                if (Report != null || SelectedAction is not { } choice)
                    return Button(Words.BackToEditor, BackToDocument).TestId("compose-editor-back");
                return Row(Button(Words.BackToSelection, () => { EndActions(); Error = ""; }).TestId("compose-back"),
                    Preview is { } plan
                        ? AccentButton(Words.Confirm + " " + ActionLabel(choice.Operation), () => SubmitAction(plan)).TestId("compose-confirm")
                        : AccentButton(Words.Preview, () => PrepareAction(choice)).TestId("compose-preview")).Gap(8);
            })).Gap(10).AlignItems(Align.Center)).Gap(12).Grow();
    }
}
