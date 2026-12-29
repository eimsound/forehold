using Forehold.Desktop.Cluster;
using KState = Forehold.Clusters.State;

namespace Forehold.Desktop;

internal enum ObjectTab { Summary, Logs, Scale, Forward }

internal sealed partial class Shell
{
    [State] internal partial ResourceItem? CurrentItem { get; set; }
    [State] internal partial ObjectTab Panel { get; set; }
    [State] internal partial Observation<ResourceItem>? DetailResult { get; set; }
    [State] internal partial Observation<PodLog>? LogResult { get; set; }
    [State] internal partial string LogContainer { get; set; } = "";
    [State] internal partial bool Previous { get; set; }
    int selectionId;

    void SwitchPanel(ObjectTab tab)
    {
        ++selectionId;
        ResetSummary();
        Panel = tab;
        Inspecting = Previous = ConfirmZero = false;
        DetailError = LogContainer = logSearch = Parameter = "";
        Plan = null;
        ResetForward();
        LogResult = null;
    }

    void ClearObject()
    {
        View?.ClearDetail();
        SwitchPanel(ObjectTab.Summary);
        CurrentItem = KForward = null;
        DetailResult = null;
        KSelection = new HashSet<ResourceItem>();
    }

    void SelectObject(ResourceItem? row)
    {
        if (row == CurrentItem || Loading || Filtering) return;
        ClearObject();
        if (row == null || !KPage.Contains(row) || Browser is not { } owner || !Live(owner)) return;
        CurrentItem = row;
        KSelection = new HashSet<ResourceItem> { row };
    }

    async Task InspectObject<T>(Func<ResourceView, Task<Observation<T>>> read, Action<Observation<T>> publish) where T : class
    {
        if (Browser is not { } owner || View is not { } view || Inspecting || !Live(owner)) return;
        Inspecting = true;
        DetailError = "";
        var id = ++selectionId;
        try
        {
            var result = await read(view);
            if (!Live(owner) || selectionId != id || !view.IsCurrent || !result.IsCurrent) return;
            DetailError = Problem(result.State);
            if (Snapshot?.IsCurrent == false)
            {
                AgeVersion++;
                Error = Words.ListExpired;
            }
            publish(result);
            _ = Expire(result);
        }
        catch
        {
            if (Live(owner) && id == selectionId) DetailError = Words.Reselect;
        }
        finally
        {
            if (id == selectionId)
            {
                Inspecting = false;
                if (CurrentItem == null && DetailError != "") Error = DetailError;
                UpdateTasks();
            }
        }
    }

    Task Lookup(string name)
    {
        ClearObject();
        return InspectObject(v => v.LookupAsync(name, refresh: true), result =>
        {
            if (result.State == KState.Ok) { DetailResult = result; CurrentItem = result.Value; }
        });
    }

    Task Reread(ResourceItem item)
    {
        SwitchPanel(ObjectTab.Summary);
        return InspectObject(v => v.DetailAsync(item, refresh: true), result =>
        {
            DetailResult = result;
            if (result.State == KState.Ok) CurrentItem = result.Value;
        });
    }

    bool SplitObjectView => window.Size.Width >= 1080;

    Node ObjectDetail(ResourceItem item)
    {
        void OpenTab(ObjectTab tab)
        {
            if (!IsActiveWorkspace || CurrentItem != item || Browser == null) return;
            SwitchPanel(tab);
        }
        Node TabButton(string title, ObjectTab tab) => Hit(Column(Text(title).Padding(7, 6),
            Row().Height(2).Background(() => Panel == tab ? Blue : ClearFill))
            .Foreground(() => Panel == tab ? Blue : Muted), () => OpenTab(tab)).TestId($"k-{tab}");

        var deploy = item.Type.Kind is "Deployment" or "StatefulSet" or "ReplicaSet";
        var pane = Column(Row(Glyph(ResourceIcon(item.Type)), Title(item.Name).Grow().ToolTip(item.Name),
            ManifestEntry(item),
            TerminalButton(item),
            Show(() => item.Type.Projection == Projection.Pod && Browser?.CanReadLogs == true,
                () => LogButton(() => OpenSelectedPod(item)).Enabled(() => !Inspecting)),
            Show(() => item.Uid != "" && item.Type.Projection != Projection.Metrics, () =>
                ActionIcon(I.ArrowSync20Regular, Words.ReloadByUID, () => _ = Reread(item))
                .Enabled(() => !Inspecting).TestId("reread")),
            ActionIcon(I.Dismiss20Regular, Words.CloseDetails, ClearObject).TestId("k-close"))
            .Gap(8).Padding(12, 0).AlignItems(Align.Center).Height(42),
            Row(WorkloadEntry(View!, Clusters.WorkloadAction.Apply, item),
                WorkloadEntry(View!, Clusters.WorkloadAction.Delete, item),
                Show(() => item.Type.Kind is "Deployment" or "StatefulSet" or "DaemonSet" or "Pod",
                    () => MutationButton(item)),
                Show(() => deploy || item.Type.Kind is "DaemonSet" or "Job", () =>
                    SubtleButton(Words.Logs, () => AggregateLogs(item)).Enabled(() => Fresh(item))
                        .ToolTip(Words.RequireUidAndVersion).TestId("aggregate-logs"))).Gap(5).Padding(6, 0),
            Row(Text(() => (item.Namespace == "" ? "" : $"{item.Namespace}  ·  ") +
                    (DetailResult == null ? Words.ListSummary : Freshness(DetailResult)))
                .FontSize(12).Color(Muted).MaxLines(1).Grow(),
                Show(() =>
                {
                    _ = AgeVersion;
                    return item.Type.Projection != Projection.Metrics &&
                        Snapshot is { State: KState.Ok, IsCurrent: true, IsStale: true } &&
                        DetailResult == null;
                }, () => SubtleButton(Local("Refresh to act", "刷新后操作"), () => ReadRows(true, Here()))
                    .Enabled(() => !Inspecting && !Loading && !Saving && !Dispatching)
                    .ToolTip(Words.RefreshList).TestId("refresh-selection"))).AlignItems(Align.Center).Padding(12, 2),
            Row(TabButton(Words.Summary, ObjectTab.Summary),
#if FOREHOLD_WEB
                Show(() => item.Type.Projection == Projection.Pod && Browser?.CanReadLogs == true,
                    () => TabButton(Words.Logs, ObjectTab.Logs)),
#else
                Show(() => item.Type.Projection == Projection.Pod, () => TabButton(Words.Logs, ObjectTab.Logs)),
#endif
                Show(() => deploy || item.Type.Section == Cluster.Section.ApiGroups || item.Type.Kind == "ReplicationController", () => TabButton(Words.Scale, ObjectTab.Scale)),
                Show(() => (deploy || item.Type.Projection is Projection.Pod or Projection.Service),
                    () => TabButton(Words.PortForward, ObjectTab.Forward))).Gap(6).Padding(6, 0),
            HRule(), Show(() => Inspecting, () => Caption(Words.Working).Padding(12, 6)),
            Show(() => DetailError != "", () => Text(() => DetailError).Wrap().Color(ThemeColors.Critical).Padding(12, 6)),
            Dynamic(() => Panel switch
            {
                ObjectTab.Logs => PodLogs(item),
                ObjectTab.Scale => ScalePanel(item),
                ObjectTab.Forward => PortPanel(item),
                _ => SummaryPanel(item)
            })).Background(Side).Grow();
        return Row(VRule(), pane).Width(() => SplitObjectView ? Math.Min(510, window.Size.Width * .35f)
            : window.Size.Width - (window.Size.Width < 1000 ? 245 : 289)).TestId("k-detail");
    }

    Task TailPod(ResourceItem item, string name, bool previous, bool refresh = false)
    {
        LogContainer = name;
        Previous = previous;
        LogResult = null;
        return InspectObject(v => v.LogsAsync(item, name, previous, refresh), result =>
        {
            LogResult = result;
            if (result.State is KState.Changed or KState.Missing) ExpirePodOverview(item.Namespace);
        });
    }

    Node PodLogs(ResourceItem item) => Column(
        Text(Words.MergedTailWarning).Wrap().FontSize(12).Color(Muted),
        Dynamic(() => LogResult is { } result ? Column(
            Row(ActionIcon(I.ArrowLeft20Regular, Words.Back, () =>
                {
                    LogResult = null;
                    DetailError = "";
                }).TestId("log-back"),
                Title(LogContainer).ToolTip(LogContainer).Grow(), Caption(Previous ? Words.Previous : Words.Current),
                // When detail replaces the table, the header has room for both timestamps.
                Show(() => !SplitObjectView, () => Text(() => Freshness(result)).FontSize(12).Color(Muted)),
                ActionIcon(I.ArrowSync20Regular, Words.RefreshLogs, () => _ = TailPod(item, LogContainer, Previous, true))
                    .TestId("log-refresh")).Gap(6).AlignItems(Align.Center),
            Show(() => SplitObjectView, () => Text(() => Freshness(result)).FontSize(12).Color(Muted)),
            result.Value is { Count: > 0 } log ?
                new TailViewer(this, LogSnapshot.From(log), "pod-log", 128).Grow()
                : Center(Caption(result.State == KState.Ok ? Words.NoLogs : Words.LogsUnavailable))).Gap(6).Grow()
            : Column(Text(Words.ChooseAttempt).Wrap().FontSize(12).Color(Muted),
                List(() => item.Data.Containers, c => c.Name, c =>
                    Row(Title(c.HasRestarts ? Words.ContainerRestarts(c.Name, c.Restarts) : c.Name).ToolTip(c.Name).Grow(),
                        SubtleButton(Words.Current, () => TailPod(item, c.Name, false))
                            .Enabled(c.HasRestarts && c.Restarts >= 0).TestId("current-log"),
                        LogButton(() => OpenPodLog(item, c.Name, false), "dock-current", Words.Current)
                            .Enabled(c.HasRestarts && c.Restarts >= 0),
                        SubtleButton(Words.Previous, () => TailPod(item, c.Name, true))
                            .Enabled(c.HasRestarts && c.Restarts > 0).TestId("previous-log"),
                        LogButton(() => OpenPodLog(item, c.Name, true), "dock-previous", Words.Previous)
                            .Enabled(c.HasRestarts && c.Restarts > 0))
                        .Height(36).AlignItems(Align.Center)).ItemExtent(36).Grow().Enabled(() => !Inspecting))
                .Gap(6).Grow())).Gap(4).Padding(12, 5).Grow();
}
