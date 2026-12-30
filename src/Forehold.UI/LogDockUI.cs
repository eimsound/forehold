using Forehold.Desktop.Cluster;
using Fuju.Animation;
using Fuju.Styling;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    static string OpenLogLabel => DockText("Open in log dock", "在日志面板中打开");
    static string ExpandLogs => DockText("Expand dock", "展开面板");

    void LogKey(KeyEventArgs e)
    {
        if (!IsActiveWorkspace || e.Modifiers != KeyModifiers.None || e.IsRepeat) return;
        bool terminal = e.Matches(new('s'));
        if ((!terminal && !e.Matches(new('l'))) || Saving || Picking || PickingLogs != null ||
            pickingTerminal || ReviewingPodLogs || reviewingTerminal != null || Screen != Surface.Workspace) return;
        for (Node? node = e.Target; node != null; node = node.Parent)
            if (node is TextEditorNode or Fuju.Editor.CodeEditorNode or Fuju.Editor.DiffEditorNode or Fuju.Terminal.TerminalNode ||
                node.TestIdentifier == "log-dock") return;
        if (terminal)
        {
            if (Selected?.Container != null || CurrentItem?.Type.Projection == Projection.Pod)
            {
                e.Handled = true;
                OpenSelectedTerminal();
            }
            return;
        }
        if (Selected is { Container: not null } row) OpenEngineLog(row);
        else if (Selected is { Members: not null } project) PickingLogs = project;
        else if (CurrentItem is { Type.Projection: Projection.Pod } pod && Browser?.CanReadLogs == true)
            OpenSelectedPod(pod);
        else return;
        e.Handled = true;
    }

    void OpenSelectedPod(ResourceItem pod)
    {
        if (CurrentItem != pod || Inspecting) return;
        if (Panel == ObjectTab.Logs && LogResult != null && LogContainer != "") OpenPodLog(pod, LogContainer, Previous);
        else if (pod.ContainerCount == 1 && pod.Data.Containers[0].HasRestarts)
            OpenPodLog(pod, pod.ContainerAt(0), false);
        else SwitchPanel(ObjectTab.Logs);
    }

    Node LogButton(Action open, string id = "open-log", string? attempt = null) =>
        ActionIcon(I.PanelBottom20Regular, OpenLogLabel + (attempt == null ? " (L)" : $" · {attempt}"), open)
            .TestId(id);

    sealed partial class ProjectLogPicker(Shell shell, ResourceRow project) : Component
    {
        [State] private partial ResourceRow[] Chosen { get; set; } = [];

        [State] private partial string Query { get; set; } = "";

        IEnumerable<ResourceRow> Members()
        {
            var query = Query.Trim();
            return query == "" ? project.Members! : project.Members!.Where(member =>
                member.Cells[0].Contains(query, StringComparison.OrdinalIgnoreCase) ||
                member.Container?.Service?.Contains(query, StringComparison.OrdinalIgnoreCase) == true);
        }

        void Toggle(ResourceRow member, bool check)
        {
            if (!check) Chosen = Chosen.Where(m => m != member).ToArray();
            else if (Chosen.Length < MemberLimit && !Chosen.Contains(member)) Chosen = [.. Chosen, member];
        }

        protected override Node Build() => Column(
            Row(ActionIcon(I.ArrowLeft20Regular, Words.Back, () => shell.PickingLogs = null).TestId("picker-back"),
                Title(DockText("Service logs", "服务日志")).Grow(),
                Text(() => $"{Chosen.Length} / {MemberLimit}"),
                AccentButton(OpenLogLabel, () => shell.OpenEngineLog(project, Chosen))
                    .Enabled(() => Chosen.Length > 0).TestId("open-members")).AlignItems(Align.Center).Gap(6),
            Row(TextField(() => Query, value => Query = value)
                    .Placeholder(DockText("Find a service or container", "查找服务或容器")).MaxLength(128)
                    .AccessibleName(Words.FilterResources).TestId("member-filter").Grow(),
                Show(() => Query.Length > 0, () => ActionIcon(I.Dismiss20Regular, Words.ClearFilters,
                    () => Query = "").TestId("member-clear"))).Gap(4).AlignItems(Align.Center),
            Caption(DockText("Only selected replicas will be read.", "仅读取已勾选副本的日志。")),
            Show(() => Query.Length > 0 && !Members().Any(), () => Caption(Words.NoMatchingResources)),
            List(Members, m => m.Id, m =>
                Row(CheckBox("", () => Chosen.Contains(m), value => Toggle(m, value))
                        .AccessibleName(m.Cells[0]).TestId("pick-member").Width(28)
                        .Enabled(() => Chosen.Length < MemberLimit || Chosen.Contains(m)),
                    Column(Title(m.Container?.Service ?? Inventory.Unknown).ToolTip(m.Container?.Service ?? Inventory.Unknown),
                        Caption(m.Cells[0]).ToolTip(m.Cells[0])).Grow(),
                    Caption(EngineState(m.Cells[1]))).Gap(8).Height(46).AlignItems(Align.Center)
                    .Background(() => Chosen.Contains(m) ? Tint : ClearFill)
                    .Transition(StyleProperties.Background, FluentMotion.ButtonBackground))
                .ItemExtent(46).Grow().TestId("log-members"))
            .Gap(6).Padding(12).Grow();
    }

    void ActivateLog(LogTab tab, bool collapsed = false)
    {
        if (!Attached(tab)) return;
        if (!collapsed) Dock = false;
        else LogsMaximized = false;
        ActiveLog = tab;
        LogsCollapsed = collapsed;
    }

    void ToggleLogs()
    {
        if (ActiveLog == null) return;
        var collapse = Screen == Surface.Workspace && !LogsCollapsed;
        Screen = Surface.Workspace;
        ActivateLog(ActiveLog, collapse);
    }

    string LogIdentity(LogTab tab)
    {
        if (tab.Terminal is { } terminal) return $"{ConnectionLabel(tab.Lease)} · {terminal.Description}";
        var source = tab.Pod is { } pod ? $"UID {pod.Uid}" : string.Join("\n", tab.Members.Select(m =>
        {
            var id = m.Source.WorkloadId;
            var execution = m.Attempt?.ContainerInstanceId;
            var started = execution != null && execution.StartsWith(id + "/", StringComparison.Ordinal) &&
                DateTimeOffset.TryParse(execution.AsSpan(id.Length + 1), out var time) ? $" · {time:O}" : "";
            return $"{m.Label} · {id[..Math.Min(id.Length, 12)]}{started}";
        }));
        return $"{ConnectionLabel(tab.Lease)} · {tab.Title}\n{source}";
    }

    TabViewItem LogHeader(LogTab tab)
    {
        Node Indicator()
        {
            if (tab.Busy.Value) return ProgressRing().Width(16).Height(16).AccessibleName(Words.Loading);
            if (tab.Ended.Value) return Glyph(I.Stop20Regular, 16).Foreground(Muted);
            if (tab.Paused.Value) return Glyph(I.Pause20Regular, 16).Foreground(ThemeColors.Caution);
            if (tab.Live.Value != null) return Glyph(I.Record20Regular, 16).Foreground(ThemeColors.Success);
            return Glyph(tab.Terminal == null ? I.DocumentText20Regular : I.WindowConsole20Regular, 16);
        }
        return TabViewItem(tab.Title, static () => Row(), () => CloseLog(tab), Slot(() => Dynamic(Indicator)));
    }

    string LogStatus(LogTab tab)
    {
        _ = AgeVersion;
        var observed = tab.Observed.Value;
        var status = tab.Busy.Value ? Words.Loading : tab.Ended.Value ? DockText("Attempt ended", "旧实例已结束") :
            tab.Paused.Value ? Words.Paused : "";
        if (observed != null)
        {
            var stale = tab.Error.Value != "" || DateTimeOffset.UtcNow - observed.Value >= TimeSpan.FromSeconds(30);
            status += $"  {(stale ? Words.Stale : Words.SnapshotLabel)} {observed.Value.LocalDateTime:HH:mm:ss}";
        }
        if (tab.Error.Value != "" && tab.Tried.Value is { } tried)
            status += $"  {Words.Tried} {tried.LocalDateTime:HH:mm:ss} · {tab.Error.Value}";
        return status;
    }

    Node LogPane(LogTab tab) => tab.Terminal is { } terminal ? TerminalContent(tab, terminal) :
        Dynamic(() => tab.Live.Value is { } feed ? LivePane(tab, feed) : SnapshotPane(tab));

    Node SnapshotPane(LogTab tab) => Column(
        Row(Glyph(I.Info20Regular, 16).Foreground(Muted)
                .ToolTip(tab.Pod == null ? Words.EngineLogsWarning : Words.MergedTailWarning)
                .AccessibleName(tab.Pod == null ? Words.EngineLogsWarning : Words.MergedTailWarning),
            Text(() => LogStatus(tab)).Color(() => tab.Error.Value != "" ? ThemeColors.Caution : Muted)
                .MaxLines(1).Grow().ToolTip(() => Text(LogStatus(tab))).LiveRegion().TestId("log-status"),
            Show(() => tab.Busy.Value,
                () => SubtleButton(Words.CancelRead, tab.Stop).TestId("log-cancel")),
            Show(() => tab.Ended.Value && tab.Pod?.HasReplacement(CurrentItem) == true, () =>
                SubtleButton(DockText("Open selected attempt", "打开所选实例"), () =>
                {
                    if (CurrentItem is { } item && tab.Pod is { } pod && pod.HasReplacement(item))
                        OpenPodLog(item, pod.Container, pod.Previous);
                }).Enabled(() => !Inspecting).TestId("log-replacement")),
            Show(() => !tab.Ended.Value, () => Row(
                Button(DockText("Live", "实时"), () => _ = ReviewLive(tab))
                    .Enabled(() => CanReviewLive(tab) && !tab.Busy.Value && !tab.Paused.Value)
                    .ToolTip(DockText("Requires a current running instance and active reads", "需要当前运行中的实例并启用读取")).TestId("log-live"),
                CheckBox(DockText("Pause reads", "暂停读取"), () => tab.Paused.Value, paused =>
                {
                    tab.Paused.Value = paused;
                    if (paused && tab.Busy.Value) tab.Stop();
                }).TestId("log-pause"),
                ActionIcon(I.ArrowSync20Regular, Words.RefreshLogs, () => _ = RefreshLog(tab))
                    .Enabled(() => !tab.Busy.Value && !tab.Paused.Value).TestId("dock-refresh"))
                .Gap(8).AlignItems(Align.Center))).AlignItems(Align.Center).Gap(8),
        Dynamic(() => tab.Snapshot.Value is { } snapshot
            ? new TailViewer(this, snapshot, "dock-lines", 128, tab).Grow()
            : Center(Show(() => tab.Busy.Value, () => ProgressRing().AccessibleName(Words.Loading)),
                Text(() => tab.Error.Value).Wrap().Color(Muted))))
        .Padding(12, 3).Gap(3).Grow().Visible(() => ActiveLog == tab);

    const float MinimumLogHeight = 212;
    float MaximumLogHeight => Math.Max(MinimumLogHeight, window.Size.Height - 320);
    float DockHeight => Math.Clamp(LogsHeight, MinimumLogHeight, MaximumLogHeight);

    Node LogDock()
    {
        var reveal = Animated.Create(Reactive.Untracked(() => LogsCollapsed ? 0f : 1f));
        Effect.Start(() =>
        {
            float target = LogsCollapsed ? 0 : 1;
            if (target == reveal.Target) return;
            _ = reveal.AnimateTo(target, EffectiveTheme.Get(LogsCollapsed
                ? ExpanderStyles.CollapseMotion : ExpanderStyles.ExpandMotion));
        });
        string CollapseLabel() => LogsCollapsed ? ExpandLogs : Words.Collapse;
        // A bottom dock opens upwards, the reverse of a top-aligned expander.
        var toggle = SubtleIconButton(Slot(() => ExpanderChevron(() => LogsCollapsed)), Slot(CollapseLabel), ToggleLogs)
            .Width(29).Height(29).Semantics(s => s.Expanded(!LogsCollapsed)).TestId("log-collapse");
        var strip = TabView(() => LogTabs, tab => tab, LogHeader, () => ActiveLog!,
                tab => { if (tab != ActiveLog) ActivateLog(tab); },
                move: (tab, index) => LogTabs = MoveTab(LogTabs, tab, index))
            .ItemContainer((tab, header) => ConfigureTab(header, "log-tab",
                () => Text(() => LogIdentity(tab)).Wrap().MaxWidth(480)))
            .StripFooter(Row(Show(() => !LogsCollapsed, () => Dynamic(() =>
                    ActionIcon(DockMaximized ? I.ArrowMinimize20Regular : I.ArrowMaximize20Regular,
                        DockMaximized ? DockText("Restore dock", "还原面板") : DockText("Maximize dock", "最大化面板"),
                        () => LogsMaximized = !LogsMaximized).TestId("log-maximize"))),
                toggle,
                ActionIcon(I.Dismiss20Regular, DockText("Close all dock tabs", "关闭全部面板标签页"), CloseLogs).TestId("logs-close"))
                .Padding(6, 0).AlignItems(Align.Center))
            .Height(TabStripHeight).Background(Bar).TestId("log-strip");
        const float gripHeight = 9;
        return Column(
            SplitGrip(() => DockHeight, height => LogsHeight = height, Orientation.Vertical,
                    minimum: static () => MinimumLogHeight, maximum: () => MaximumLogHeight, resizesEnd: true)
                .AlignSelf(Align.Stretch).Height(gripHeight).AccessibleName(DockText("Resize dock", "调整面板高度"))
                .Transition(StyleProperties.Background, FluentMotion.ButtonBackground).Hover(s => s.Background(Tint))
                .TestId("log-resize").Visible(() => !LogsCollapsed && !DockMaximized),
            strip,
            // Reveal a full-size pane through a clip. A terminal must not send a
            // remote window-size update on every frame of the transition.
            Column(For(() => LogTabs, tab => tab, LogPane)).Grow()
                .Height(() => DockMaximized ? float.NaN : DockHeight - TabStripHeight - gripHeight)
                .Enabled(() => !LogsCollapsed).Visible(() => !LogsCollapsed || reveal.Value > 0))
            .Clip().Height(() => DockMaximized ? float.NaN : TabStripHeight + reveal.Value * (DockHeight - TabStripHeight))
            .Grow(() => DockMaximized ? 1 : 0).Style(TabViewStyles.Content)
            .Visible(() => LogTabs.Length > 0 && Screen == Surface.Workspace).TestId("log-dock");
    }
}
