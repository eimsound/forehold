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
    [State] private partial bool SecretRevealed { get; set; }
    int selectionId;

    void SwitchPanel(ObjectTab tab)
    {
        ++selectionId;
        ResetSummary();
        Panel = tab;
        Inspecting = Previous = ConfirmZero = false;
        SecretRevealed = false;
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
        ExpandedObject = false;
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

    Task Reread(ResourceItem item, bool revealSecret = false)
    {
        SwitchPanel(ObjectTab.Summary);
        return InspectObject(v => v.DetailAsync(item, refresh: true), result =>
        {
            DetailResult = result;
            if (result.State != KState.Ok) return;
            CurrentItem = result.Value;
            SecretRevealed = revealSecret && SummarySection == SummaryTab.Facts && IsActiveWorkspace &&
                result.Value is { RawJson.Length: > 0 } row && IsSecret(row) && row.Uid == item.Uid &&
                row.Namespace == item.Namespace && row.Name == item.Name;
        });
    }

    [State] internal partial bool ExpandedObject { get; set; }
    bool SplitObjectView => window.Size.Width >= 1080 && !ExpandedObject;

    static string SessionUnavailable => LocalText("This connection does not allow this action.", "当前连接未开放此操作。");

    static Node ClusterTabs<T>(string prefix, List<(T Key, string Label)> tabs, Func<T> current,
        Action<T> select, bool compact = false, Func<T, bool>? allowed = null) where T : struct, Enum
    {
        int Selected()
        {
            var key = current();
            return tabs.FindIndex(t => EqualityComparer<T>.Default.Equals(t.Key, key));
        }
        return SelectorBar(Selected, i => select(tabs[i].Key),
            tabs.Select(t => SelectorBarItem(t.Label, isEnabled: allowed == null ? null : () => allowed(t.Key))
                .ItemContainer(button =>
                {
                    button.TestId($"{prefix}-{t.Key}");
                    if (allowed?.Invoke(t.Key) == false)
                        button.ToolTip(SessionUnavailable).AccessibleDescription(SessionUnavailable);
                    if (compact) button.Padding(7, 5).FontSize(12);
                })).ToArray()).Padding(6, 0);
    }

    Node ObjectDetail(ResourceItem item)
    {
        var owner = Browser!;
        bool Allowed(ObjectTab tab) => tab switch
        {
            ObjectTab.Logs => owner.CanReadLogs,
            ObjectTab.Scale => owner.Direct || owner.Grants.Scale && item.Type.Gvr == ResourceType.Deployments.Gvr,
            ObjectTab.Forward => owner.Direct || owner.Grants.Forward &&
                (item.Type.Projection is Projection.Pod or Projection.Service || item.Type.Gvr == ResourceType.Deployments.Gvr),
            _ => true
        };
        void OpenTab(ObjectTab tab)
        {
            if (!IsActiveWorkspace || CurrentItem != item || Browser != owner || Panel == tab || !Allowed(tab)) return;
            SwitchPanel(tab);
        }

        var deploy = item.Type.Kind is "Deployment" or "StatefulSet" or "ReplicaSet";
        List<(ObjectTab, string)> tabs = [(ObjectTab.Summary, Words.Summary)];
        if (item.Type.Projection == Projection.Pod)
            tabs.Add((ObjectTab.Logs, Words.Logs));
        if (deploy || item.Type.Section == Cluster.Section.ApiGroups || item.Type.Kind == "ReplicationController")
            tabs.Add((ObjectTab.Scale, Words.Scale));
        if (deploy || item.Type.Projection is Projection.Pod or Projection.Service)
            tabs.Add((ObjectTab.Forward, Words.PortForward));

        string Source() => Parts(item.Namespace, DetailResult == null ? Words.ListSummary : Freshness(DetailResult));
        var pane = Column(Row(Glyph(ResourceIcon(item.Type)),
            Column(Text(item.Name).FontSize(16).FontWeight(600).MaxLines(1).ToolTip(item.Name),
                Text(Source).FontSize(12).Color(Muted).MaxLines(1).ToolTip(() => Text(Source))).Grow(),
            ManifestEntry(item),
            TerminalButton(item),
            Show(() => item.Type.Projection == Projection.Pod && Browser?.CanReadLogs == true,
                () => LogButton(() => OpenSelectedPod(item)).Enabled(() => !Inspecting)),
            Show(() => item.Uid != "" && item.Type.Projection != Projection.Metrics, () =>
                ActionIcon(I.ArrowSync20Regular, Words.ReloadByUID, () => _ = Reread(item))
                .Enabled(() => !Inspecting).TestId("reread")),
            Show(() => window.Size.Width >= 1080, () => Show(() => ExpandedObject,
                () => ActionIcon(I.PanelRight20Regular, Local("Show list", "显示列表"), () => ExpandedObject = false)
                    .TestId("k-restore"),
                () => ActionIcon(I.ArrowMaximize20Regular, Local("Expand details", "展开详情"), () => ExpandedObject = true)
                    .TestId("k-expand"))),
            ActionIcon(I.Dismiss20Regular, Words.CloseDetails, ClearObject).TestId("k-close"))
            .Gap(6).Padding(12, 0).AlignItems(Align.Center).Height(48),
            Show(() =>
            {
                _ = AgeVersion;
                return item.Type.Projection != Projection.Metrics &&
                    Snapshot is { State: KState.Ok, IsCurrent: true, IsStale: true } &&
                    DetailResult == null;
            }, () => SubtleButton(Local("Refresh to act", "刷新后操作"), () => ReadRows(true, Here()))
                .Enabled(() => !Inspecting && !Loading && !Saving && !Dispatching)
                .ToolTip(Words.RefreshList).TestId("refresh-selection")),
            Row(WorkloadEntry(View!, Clusters.WorkloadAction.Apply, item),
                Show(() => deploy || item.Type.Kind is "DaemonSet" or "Job", () =>
                    SubtleButton(Words.Logs, () => AggregateLogs(item)).Enabled(() => owner.Direct && Fresh(item))
                        .ToolTip(owner.Direct ? Words.RequireUidAndVersion : SessionUnavailable).TestId("aggregate-logs")),
                Show(() => item.Type.Kind is "Deployment" or "StatefulSet" or "DaemonSet" or "Pod",
                    () => MutationButton(item)), Spacer(),
                WorkloadEntry(View!, Clusters.WorkloadAction.Delete, item)).Gap(3).Padding(6, 0),
            Show(() => tabs.Count > 1, () => ClusterTabs("k", tabs, () => Panel, OpenTab, allowed: Allowed)),
            HRule(), Show(() => Inspecting || Dispatching, () => ProgressBar().AccessibleName(Words.Working)),
            Show(() => DetailError != "", () => Text(() => DetailError).Wrap().Color(ThemeColors.Critical).Padding(12, 6)),
            Dynamic(() => Panel switch
            {
                ObjectTab.Logs => PageEntrance(PodLogs(item)),
                ObjectTab.Scale => PageEntrance(ScalePanel(item)),
                ObjectTab.Forward => PageEntrance(PortPanel(item)),
                _ => SummaryPanel(item)
            })).Background(Paper).Grow();
        return Row(VRule(), PageEntrance(pane)).Grow().MaxWidth(() => SplitObjectView
            ? Math.Clamp(window.Size.Width * .36f, 432, 564) : window.Size.Width).TestId("k-detail");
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
                new TailViewer(this, LogSnapshot.From(log), "pod-log", 128, wrapTools: true).Grow()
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
