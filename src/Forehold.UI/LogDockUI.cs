using Forehold.Desktop.Cluster;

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
            Caption(DockText("Select individual containers. Only checked replicas will be read.", "请选择容器。仅获取已勾选副本的日志。")),
            List(() => project.Members!, m => m.Id, m =>
                Row(CheckBox("", () => Chosen.Contains(m), value => Toggle(m, value))
                        .AccessibleName(m.Cells[0]).TestId("pick-member").Width(28)
                        .Enabled(() => Chosen.Length < MemberLimit || Chosen.Contains(m)),
                    Title(m.Container?.Service ?? Inventory.Unknown).Grow(), Caption(m.Cells[0]).Grow(),
                    Caption(EngineState(m.Cells[1]))).Gap(5).Height(36).AlignItems(Align.Center))
                .ItemExtent(36).Grow().TestId("log-members"))
            .Gap(6).Padding(12).Grow();
    }

    WeakReference<ListNode>? logStrip;

    void ActivateLog(LogTab tab, bool collapsed = false)
    {
        if (!Attached(tab)) return;
        if (!collapsed) Dock = false;
        ActiveLog = tab;
        LogsCollapsed = collapsed;
        // The keyed list reconciles its source on the next layout.
        int frames = 0;
        window.OnFrameTick(_ =>
        {
            if (!IsMounted || ActiveLog != tab || logStrip == null || !logStrip.TryGetTarget(out var list) || !list.IsMounted) return false;
            int index = Array.IndexOf(LogTabs, tab);
            if ((uint)index >= list.Count) return ++frames < 2;
            list.ScrollToIndex(index, ScrollAlignment.Nearest);
            return false;
        });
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

    Node LogHeader(LogTab tab) => Row(
        Hit(Row(Glyph(tab.Terminal == null ? I.PanelBottom20Regular : I.WindowConsole20Regular, 16),
                Text(() => (tab.Ended.Value ? "■ " : tab.Busy.Value ? "… " : tab.Paused.Value ? "Ⅱ " : "") + tab.Title)
                    .MaxLines(1).Grow()).Height(30).AlignItems(Align.Center).Gap(6).Padding(6, 0),
            () => ActivateLog(tab)).ToolTip(() => Text(() => LogIdentity(tab)).Wrap().MaxWidth(480)).Grow().TestId("log-tab"),
        ActionIcon(I.Dismiss20Regular, Words.Close + " · " + tab.Title, () => CloseLog(tab)).TestId("log-close"))
        .Width(218).Height(32).AlignItems(Align.Center).Border(1, () => tab == ActiveLog ? Blue : Line)
        .Background(() => tab == ActiveLog ? Tint : Side).CornerRadius(4);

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
        Row(Title(tab.Title).MaxWidth(() => window.Size.Width * .28f).ToolTip(() => Text(() => LogIdentity(tab)).Wrap().MaxWidth(480)),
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
                SubtleButton(DockText("Live", "实时"), () => _ = ReviewLive(tab))
                    .Enabled(() => CanReviewLive(tab) && !tab.Busy.Value && !tab.Paused.Value)
                    .ToolTip(DockText("Requires a current running instance and active reads", "需要当前运行中的实例并启用读取")).TestId("log-live"),
                CheckBox(DockText("Pause reads", "暂停读取"), () => tab.Paused.Value, paused =>
                {
                    tab.Paused.Value = paused;
                    if (paused && tab.Busy.Value) tab.Stop();
                }).TestId("log-pause"),
                ActionIcon(I.ArrowSync20Regular, Words.RefreshLogs, () => _ = RefreshLog(tab))
                    .Enabled(() => !tab.Busy.Value && !tab.Paused.Value).TestId("dock-refresh"))
                .AlignItems(Align.Center))).AlignItems(Align.Center).Gap(8),
        Caption(tab.Pod == null ? Words.EngineLogsWarning : Words.MergedTailWarning),
        Dynamic(() => tab.Snapshot.Value is { } snapshot
            ? new TailViewer(this, snapshot, "dock-lines", 128, tab).Grow()
            : Center(Text(() => tab.Error.Value).Wrap().Color(Muted))))
        .Padding(12, 3).Gap(3).Grow().Visible(() => ActiveLog == tab && !LogsCollapsed);

    float ClampLogs(float value) => Math.Clamp(value, 212, Math.Max(212, window.Size.Height - 320));

    Node LogDock()
    {
        var strip = List(() => LogTabs, tab => tab, LogHeader, Orientation.Horizontal).ItemExtent(220).Grow().Height(34).TestId("log-strip");
        logStrip = new(strip);
        void Move(int delta)
        {
            int next = Array.IndexOf(LogTabs, ActiveLog) + delta;
            if ((uint)next < LogTabs.Length) ActivateLog(LogTabs[next]);
        }
        return Column(
            Row().AlignSelf(Align.Stretch).Height(6).Background(Line).Hover(s => s.Background(Blue)).Cursor(CursorShape.ResizeRow)
                .Draggable(e =>
                {
                    if (e.Phase == DragPhase.Moved) LogsHeight = ClampLogs(ClampLogs(LogsHeight) - e.Delta.Y);
                }).TestId("log-resize").Visible(() => !LogsCollapsed),
            Row(ActionIcon(I.ChevronLeft20Regular, Words.PreviousPage, () => Move(-1))
                    .Enabled(() => LogTabs.Length > 0 && ActiveLog != LogTabs[0]).TestId("log-left"),
                strip,
                ActionIcon(I.ChevronRight20Regular, Words.NextPage, () => Move(1))
                    .Enabled(() => LogTabs.Length > 0 && ActiveLog != LogTabs[^1]).TestId("log-right"),
                Show(() => LogsCollapsed, () => ActionIcon(I.ChevronUp20Regular, ExpandLogs, ToggleLogs).TestId("log-collapse"),
                    () => ActionIcon(I.ChevronDown20Regular, Words.Collapse, ToggleLogs).TestId("log-collapse")),
                ActionIcon(I.Dismiss20Regular, DockText("Close all dock tabs", "关闭全部面板标签页"), CloseLogs).TestId("logs-close"))
                .Height(35).Padding(6, 0).AlignItems(Align.Center),
            For(() => LogTabs, tab => tab, LogPane))
            .Height(() => LogsCollapsed ? 36 : ClampLogs(LogsHeight)).Background(Side)
            .Visible(() => LogTabs.Length > 0 && Screen == Surface.Workspace).TestId("log-dock");
    }
}
