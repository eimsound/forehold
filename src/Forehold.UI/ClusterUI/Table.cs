using Forehold.Desktop.Cluster;
using KState = Forehold.Clusters.State;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    [State] internal partial Observation<ResourcePage>? Snapshot { get; set; }
    [State] internal partial ResourceItem[] KPage { get; set; } = [];
    [State] internal partial bool IssuesOnly { get; set; }
    [State] internal partial IReadOnlySet<ResourceItem> KSelection { get; set; } = new HashSet<ResourceItem>();
    ResourceItem[] matches = [];
    [State] private partial KubeColumn[] KColumns { get; set; } = [];
    string? columnSchema;

    int tableRead;

    void ResetTable()
    {
        tableRead++;
        StopCollection();
        Cancel(ref filtering);
        ClearObject();
        Snapshot = null;
        columnSchema = null;
        KColumns = [];
        matches = KPage = [];
        Count = Offset = 0;
        Query = Error = "";
        IssuesOnly = false;
        Loading = Filtering = false;
        Sort = TableViewSort.None;
    }

    async Task ReadRows(bool refresh, Location? restore = null)
    {
        if (refresh && !IsActiveWorkspace) return;
        if (Browser is not { } owner || View is not { } view || Loading || !Live(owner)) return;
        var id = ++tableRead;
        StopCollection();
        Loading = true;
        ClearObject();
        Error = "";
        try
        {
            if (view.UsesNamespacePage) await ReadNamespaces(refresh);
            if (id != tableRead || view != View) return;
            var result = view.UsesNamespacePage
                ? new Observation<ResourcePage>(NamespaceResult ?? throw new IOException(), view)
                : await view.RowsAsync(refresh);
            if (!Live(owner) || id != tableRead || view != View || !view.IsCurrent) return;
            if (!result.IsCurrent) { Error = Words.SnapshotExpired; return; }
            var fields = KubeColumn.For(view, result.Value);
            var schema = view.Type.Section == Cluster.Section.ApiGroups ? string.Join('\n', fields.Select(c => c.Name)) : null;
            if (KColumns.Length == 0 || schema != columnSchema)
            {
                // A CRD can change its printer columns between lists. Do not apply the
                // old column index to an unrelated field after a refresh or history jump.
                if (schema != (columnSchema ?? restore?.Schema))
                {
                    Sort = TableViewSort.None;
                    if (restore != null) restore = restore with { Order = Sort };
                }
                KColumns = fields;
                columnSchema = schema;
            }
            Snapshot = result;
            Error = Problem(result.State);
            _ = Expire(result);
            if (view.UsesNamespacePage) WatchState = namespaceStatus;
            await FilterRows(restore: Query == restore?.Filter && IssuesOnly == restore.IssuesOnly &&
                Sort.Equals(restore.Order) ? restore : null);
        }
        catch { if (Live(owner) && id == tableRead && View == view) Error = Words.StaleReadFailure; }
        finally
        {
            if (id == tableRead && view == View) { Loading = false; UpdateTasks(); }
        }
    }

    async Task FilterRows(bool delay = false, Location? restore = null)
    {
        Cancel(ref filtering);
        Filtering = false;
        ClearObject();
        if (Snapshot is not { Value: { } page } snapshot || Browser is not { } owner) return;
        var (query, order, fields, issues) = (Query, Sort, KColumns, IssuesOnly);
        using var request = filtering = new();
        var token = request.Token;
        Filtering = true;
        try
        {
            if (delay) await Task.Delay(140, token);
            var result = await Task.Run(() => OrderedRows(page, query, order, fields, token, issues), token);
            if (!Live(owner) || request != filtering || snapshot != Snapshot || !snapshot.IsCurrent || View?.IsCurrent != true) return;
            matches = result;
            Count = matches.Length;
            if (restore == null) KSetPage(0);
            else RestorePage(restore);
        }
        catch { if (request == filtering && Live(owner)) Error = Words.UnableToFilterList; }
        finally { if (request == filtering) { filtering = null; Filtering = false; } }
    }

    void RestorePage(Location location)
    {
        var target = location.Target;
        var index = target == null || Snapshot is not { IsStale: false } ? -1 :
            Array.FindIndex(matches, r => r.Namespace == target.Namespace && r.Name == target.Name && r.Uid == target.Uid);
        var start = index >= 0 ? index : Math.Min(location.Start, Math.Max(0, matches.Length - 1));
        KSetPage(start / Inventory.PageSize * Inventory.PageSize);
        if (index >= 0)
        {
            Error = "";
            CurrentItem = matches[index];
            KSelection = new HashSet<ResourceItem> { CurrentItem };
            SummarySection = location.Tab;
        }
        else if (target != null && Error == "") Error = Words.Reselect;
    }

    void KSetPage(int start)
    {
        ClearObject();
        Offset = start;
        KPage = matches.Length <= Inventory.PageSize ? matches : matches[start..Math.Min(start + Inventory.PageSize, matches.Length)];
    }

    static Node StateBadge(ResourceItem item, string status)
    {
        var (text, fill) = item.Status switch
        {
            "Failed" or "NotReady" or "Lost" or "CrashLoopBackOff" or "ImagePullBackOff" =>
                (ThemeColors.Critical, FluentColors.SystemFillColorCriticalBackground),
            "Pending" or "Warning" or "Terminating" or "Suspended" =>
                (ThemeColors.Caution, FluentColors.SystemFillColorCautionBackground),
            _ when item.HasIssue => (ThemeColors.Caution, FluentColors.SystemFillColorCautionBackground),
            "Running" or "Succeeded" or "Ready" or "Complete" or "Normal" or "Bound" or "Available" or "Active" =>
                (ThemeColors.Success, FluentColors.SystemFillColorSuccessBackground),
            _ => (Muted, FluentColors.SystemFillColorNeutralBackground)
        };
        return Row(Text(status).MaxLines(1).FontSize(12).FontWeight(600).Padding(8, 3)
            .Color(text).Background(fill).CornerRadius(4)).AlignItems(Align.Center).ToolTip(status);
    }

    Node KTable()
    {
        var compact = Options.Compact;
        Node Cell(ResourceItem item, KubeColumn column, int index)
        {
            var value = column.Show(item);
            if (index == 0)
            {
                var cell = Row(Text(value).MaxLines(1).Color(ThemeColors.Link).FontWeight(600).Grow().TestId("k-name"))
                    .Gap(6).AlignItems(Align.Center).ToolTip(value);
                if (item.HasIssue) cell.Add(Glyph(I.Warning20Regular, 16).Foreground(ThemeColors.Caution)
                    .ToolTip(Guidance(item) ?? Local("Needs attention", "需要关注")));
                return cell;
            }
            if (value == "—") return Text(value).Color(Muted);
            if (column.IsStatus) return StateBadge(item, value);
            if (column.Name == Words.Ready && item.Ready is { } ready && item.Desired is > 0 and var desired)
                return Row(Text(value), ProgressBar(() => 100d * ready / desired, showPaused: () => ready < desired)
                    .Grow()).Gap(8).AlignItems(Align.Center).ToolTip($"{Words.Ready} {ready}/{desired}");
            return Text(value).MaxLines(1).ToolTip(value);
        }
        return TableView(() => KPage, item => item, KColumns.Select((col, i) =>
            TableViewColumn(col.Name, (ResourceItem item) => Cell(item, col, i),
                i == 0 ? Star.AtLeast(col.Width) : col.Width).Sortable()).ToArray())
            .RowHeight(compact ? 30 : 40).FrozenColumns(1)
            .Sort(() => Sort, order => { Sort = order; _ = FilterRows(); })
            .Selects(SelectionMode.Single, () => KSelection, set => ChooseRow(set.FirstOrDefault()))
            .OnRowInvoked(ChooseRow).Grow().TestId("k-table");
    }

    // Share one predicate between a full filter and a small watch update. A label query
    // must also work for metadata-only resources and never searches Secret data.
    readonly record struct ResourceFilter(string Query, bool IssuesOnly)
    {
        readonly string? key = Query.IndexOf('=') is > 0 and var i ? Query[..i] : null;
        public bool Empty => Query.Length == 0 && !IssuesOnly;

        public bool Matches(ResourceItem row) => (!IssuesOnly || row.HasIssue) &&
            (Query.Length == 0 || (key != null
                ? row.Data.Labels.TryGetValue(key, out var value) && Query.AsSpan(key.Length + 1).SequenceEqual(value)
                : row.Matches(Query, ClusterPresentation.MatchesLabel) ||
                    row.Type.Projection == Projection.Event && row.Message.Contains(Query, StringComparison.OrdinalIgnoreCase) ||
                    row.Type.Section == Cluster.Section.ApiGroups && MatchesColumn(row, Query)));

        static bool MatchesColumn(ResourceItem row, string query) =>
            row.Data.Columns.Values.Any(value => value.Contains(query, StringComparison.OrdinalIgnoreCase));
    }

    static ResourceItem[] OrderedRows(ResourcePage page, string query, TableViewSort order, KubeColumn[] fields,
        CancellationToken token, bool issues)
    {
        var filter = new ResourceFilter(query.Trim(), issues);
        ResourceItem[] rows;
        if (filter.Empty)
        {
            if (order.Count == 0)
                return System.Runtime.InteropServices.ImmutableCollectionsMarshal.AsArray(page.Items) ?? [];
            rows = page.Items.ToArray();
        }
        else
        {
            List<ResourceItem> filtered = [];
            foreach (var row in page.Items)
            {
                token.ThrowIfCancellationRequested();
                if (filter.Matches(row)) filtered.Add(row);
            }
            rows = [.. filtered];
        }
        if (order.Count > 0) Array.Sort(rows, RowComparer(order, fields, token));
        return rows;
    }

    static IComparer<ResourceItem> RowComparer(TableViewSort order, KubeColumn[] fields, CancellationToken token) =>
        Comparer<ResourceItem>.Create((a, b) =>
        {
            token.ThrowIfCancellationRequested();
            for (int i = 0; i < order.Count; i++)
            {
                var key = order[i];
                var n = fields[key.Column].Compare(a, b);
                if (n != 0) return key.Descending ? -n : n;
            }
            return StringComparer.Ordinal.Compare(a.Uid, b.Uid);
        });

    static bool TracksIssues(Projection projection) => projection is Projection.Pod or Projection.Replicas
        or Projection.StatefulSet or Projection.DaemonSet or Projection.Job or Projection.Autoscaler or Projection.Event
        or Projection.Node or Projection.Namespace or Projection.EndpointSlice or Projection.Claim or Projection.Volume;

    Node ObjectList(ResourceView view)
    {
        var name = ResourceName(view.Type);
        var api = $"{view.Type.GroupVersion} / {view.Type.Resource}";
        var searchHint = Local("Filter resources or enter a label (key=value)", "筛选资源或输入标签（key=value）");
        var filter = TextField(() => Query, text => { Query = text; _ = FilterRows(true); })
            .MaxLength(384).Placeholder(() => window.Size.Width < 1080 ? Words.FilterResources : searchHint)
            .ToolTip(searchHint).Width(() => window.Size.Width < 1080 ? 163 : 308).TestId("k-filter");
        listFilter = new(filter);
        return Column(Row(
                Row(Text(name).FontSize(() => window.Size.Width < 1070 && name.Length > 18 ? 16 : 20)
                        .FontWeight(600).MaxLines(1),
                    Show(() => window.Size.Width >= 990 || name.Length <= 15, () =>
                        Text(() => Snapshot?.Value is { } p ? Count == p.Items.Length ? $"{Count}" : $"{Count} / {p.Items.Length}" : "")
                            .Color(Muted).MaxLines(1)),
                    Show(() => window.Size.Width >= 1200, () => Caption(api).Grow()))
                    .Grow().Clip().Gap(12).AlignItems(Align.Center).ToolTip($"{name} · {api}"),
                WorkloadEntry(view, Clusters.WorkloadAction.Create), NamespaceButton())
                .Height(52).Padding(16, 0).Gap(10).AlignItems(Align.Center),
            Row(filter,
                Show(() => view.Namespace != ResourceView.All && view.Type.Projection != Projection.Metrics,
                    () => SubtleButton(() => window.Size.Width < 960 ? Local("Get", "获取") : Words.GetByName,
                        () => _ = Lookup(Query.Trim())).ToolTip(Words.GetByName)
                        .Enabled(() => !Loading && !Filtering && !Inspecting && !string.IsNullOrWhiteSpace(Query)
                            && Query.Trim().Length <= 253 && !Query.Contains('=')).TestId("lookup")),
                Show(() => TracksIssues(view.Type.Projection), () =>
                    CheckBox(Local("Issues only", "仅看异常"), () => IssuesOnly, check =>
                    {
                        IssuesOnly = check;
                        _ = FilterRows();
                    }).TestId("k-issues")),
                Show(() => KPage.Length > 0 && (Loading || Filtering), () => ProgressRing().Width(16).Height(16)),
                Text(CollectionStatus).Color(() => WatchState == KState.Ok && !Loading && !Filtering
                            && Snapshot?.IsCurrent == true ? ThemeColors.Success : Muted)
                    .FontSize(12).MaxLines(1).LiveRegion().TestId("k-watch-result")
                    .Grow().TextAlign(TextAlignment.End).ToolTip(() => Text(() => Snapshot is { } s
                        ? $"{CollectionStatus()}\n{Freshness(s)}" : CollectionStatus())),
                ActionIcon(I.ArrowSync20Regular, Words.RefreshList, () =>
                    _ = ReadRows(true, Snapshot?.IsCurrent == true ? Here() : null))
                    .Enabled(() => !Loading && !Inspecting).TestId("k-refresh"))
                .Padding(start: 16, end: 16, bottom: 10).AlignItems(Align.Center).Gap(8),
            Show(() => Error != "", () => Text(() => Error).Wrap().Color(ThemeColors.Critical).Padding(14, 7)),
            Show(() => CurrentItem != null && !SplitObjectView, HRule),
            Row(Show(() => CurrentItem == null || SplitObjectView,
                () => Column(Show(() => KPage.Length > 0, () => Dynamic(KTable), EmptyTable),
                    InventoryPager(name, () => Count, () => Offset, KSetPage, "k-next-page", previousId: "k-prev-page")).Grow()),
                Dynamic(() => CurrentItem is { } item ? ObjectDetail(item) : null)).Grow())
            .Shortcut(new('f', KeyModifiers.Primary), () => filter.Focus()).Grow();
    }

    Node EmptyTable() => Center(Show(() => Loading || Filtering, () => ProgressRing(),
            () => Glyph(I.BoxMultiple20Regular, 30).Foreground(Muted)),
        Text(() => Loading || Filtering ? Words.Loading : Error != "" || Snapshot?.State != KState.Ok ?
            Words.CannotDisplayList : Query == "" && !IssuesOnly ? Words.NoResourcesInScope : Words.NoMatchingResources),
        Show(() => Error != "", () => Button(Words.Retry, () => ReadRows(true)),
            () => Show(() => Query != "" || IssuesOnly, () => Button(Words.ClearFilters, () =>
            {
                Query = "";
                IssuesOnly = false;
                _ = FilterRows();
            }).TestId("k-clear-filters"))));
}
