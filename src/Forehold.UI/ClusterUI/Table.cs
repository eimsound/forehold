using Forehold.Desktop.Cluster;
using KState = Forehold.Clusters.State;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    [State] internal partial Observation<ResourcePage>? Snapshot { get; set; }
    [State] internal partial ResourceItem[] KPage { get; set; } = [];
    [State] internal partial IReadOnlySet<ResourceItem> KSelection { get; set; } = new HashSet<ResourceItem>();
    ResourceItem[] matches = [];
    KubeColumn[] columns = [];

    int tableRead;

    void ResetTable()
    {
        tableRead++;
        StopCollection();
        Cancel(ref filtering);
        ClearObject();
        Snapshot = null;
        matches = KPage = [];
        Count = Offset = 0;
        Query = Error = "";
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
        columns = KubeColumn.For(view);
        try
        {
            var result = await view.RowsAsync(refresh);
            if (!Live(owner) || id != tableRead || view != View || !view.IsCurrent) return;
            if (!result.IsCurrent) { Error = Words.SnapshotExpired; return; }
            Snapshot = result;
            Error = Problem(result.State);
            _ = Expire(result);
            if (view.UsesNamespacePage && NamespaceResult?.IsCurrent == false)
            {
                NamespaceMatches = [];
                NamespaceError = "";
                NamespaceResult = null;
            }
            await FilterRows(restore: Query == restore?.Filter && Sort.Equals(restore.Order) ? restore : null);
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
        var (query, order, fields) = (Query, Sort, columns);
        using var request = filtering = new();
        var token = request.Token;
        Filtering = true;
        try
        {
            if (delay) await Task.Delay(140, token);
            var result = await Task.Run(() => OrderedRows(page, query, order, fields, token), token);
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

    Node KTable(ResourceView view)
    {
        var compact = Options.Compact;
        Node Cell(ResourceItem item, KubeColumn column, int index)
        {
            var value = column.Show(item);
            if (index == 0)
                return Row(Glyph(ResourceIcon(view.Type), 16).Foreground(Muted), Title(value).Grow().TestId("k-name"))
                    .Gap(8).AlignItems(Align.Center).ToolTip(value);
            if (column.IsPhase)
            {
                var tone = item.Phase switch
                {
                    "Running" or "Succeeded" => ThemeColors.Success,
                    "Failed" => ThemeColors.Critical, "Pending" => ThemeColors.Caution, _ => Muted
                };
                return Row(Icon(I.Circle20Filled).Color(tone).Width(8).Height(8), Text(value).Color(tone))
                    .AlignItems(Align.Center).Gap(6);
            }
            return Text(value).MaxLines(1).ToolTip(value);
        }
        return TableView(() => KPage, item => item, columns.Select((col, i) =>
            TableViewColumn(col.Name, (ResourceItem item) => Cell(item, col, i),
                i == 0 ? Star.AtLeast(col.Width) : col.Width).Sortable()).ToArray())
            .RowHeight(compact ? 30 : 40).FrozenColumns(1)
            .Sort(() => Sort, order => { Sort = order; _ = FilterRows(); })
            .Selects(SelectionMode.Single, () => KSelection, set => ChooseRow(set.FirstOrDefault()))
            .OnRowInvoked(ChooseRow).Grow().TestId("k-table");
    }

    static ResourceItem[] OrderedRows(ResourcePage page, string query, TableViewSort order, KubeColumn[] fields,
        CancellationToken token)
    {
        var filtered = page.Filter(query, ClusterPresentation.MatchesLabel, token);
        if (order.Count == 0)
            return System.Runtime.InteropServices.ImmutableCollectionsMarshal.AsArray(filtered) ?? [];
        var rows = filtered.ToArray();
        Array.Sort(rows, RowComparer(order, fields, token));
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

    Node ObjectList(ResourceView view)
    {
        var filter = TextField(() => Query, text => { Query = text; _ = FilterRows(true); })
            .MaxLength(253).Placeholder(Words.FilterResources).Width(() => window.Size.Width < 1050 ? 135 : 224)
            .Height(30).TestId("k-filter");
        listFilter = new(filter);
        return Column(Row(Glyph(ResourceIcon(view.Type)), Title(ResourceName(view.Type)).Grow().ToolTip(view.Type.Kind),
            Text(() => Snapshot?.Value is { } p ? $"{Count} / {p.Items.Length}" : "").Color(Muted),
            Show(() => view.Type.Namespaced, NamespaceButton), filter,
            ActionIcon(I.ArrowSync20Regular, Words.RefreshList, () =>
                _ = ReadRows(true, Snapshot?.IsCurrent == true ? Here() : null))
                .Enabled(() => !Loading && !Inspecting).TestId("k-refresh"))
            .Height(48).Padding(12, 0).Gap(8).AlignItems(Align.Center), HRule(),
            Row(Caption($"{view.Type.GroupVersion} / {view.Type.Resource}").Grow(),
                WorkloadEntry(view, Clusters.WorkloadAction.Create),
                Text(CollectionStatus).Color(Muted).FontSize(12).LiveRegion().TestId("k-watch-result")
                    .ToolTip(() => Text(() => Snapshot is { } s ? Freshness(s) : "")),
                Show(() => view.Namespace != ResourceView.All && view.Type.Projection != Projection.Metrics,
                    () => SubtleButton(Words.GetByName, () => _ = Lookup(Query.Trim()))
                        .Enabled(() => !Loading && !Filtering && !Inspecting && !string.IsNullOrWhiteSpace(Query)).TestId("lookup")))
                .Padding(12, 2).Height(36).AlignItems(Align.Center).Gap(7).Background(Side),
            Show(() => Error != "", () => Text(() => Error).Wrap().Color(ThemeColors.Critical).Padding(14, 7)),
            HRule(), Row(Show(() => CurrentItem == null || SplitObjectView,
                () => Column(Show(() => KPage.Length > 0, () => KTable(view), EmptyTable),
                    Show(() => Count > Inventory.PageSize, Pager)).Grow()),
                Dynamic(() => CurrentItem is { } item ? ObjectDetail(item) : null)).Grow())
            .Shortcut(new('f', KeyModifiers.Primary), () => filter.Focus()).Grow();
    }

    Node EmptyTable() => Center(Glyph(I.BoxMultiple20Regular, 30).Foreground(Muted),
        Text(() => Loading || Filtering ? Words.Loading : Error != "" || Snapshot?.State != KState.Ok ?
            Words.CannotDisplayList : Query == "" ? Words.NoResourcesInScope : Words.NoMatchingResources),
        Show(() => Error != "", () => Button(Words.Retry, () => ReadRows(true)),
            () => Show(() => Query != "", () => Button(Words.ClearFilters, () => { Query = ""; _ = FilterRows(); }))));

    Node Pager() => Row(Text(() => $"{Offset + 1} – {Offset + KPage.Length} / {Count}").Grow(),
        ActionIcon(I.ChevronLeft20Regular, Words.PreviousPage, () => KSetPage(Offset - Inventory.PageSize)).Enabled(() => Offset > 0).TestId("k-prev-page"),
        ActionIcon(I.ChevronRight20Regular, Words.NextPage, () => KSetPage(Offset + Inventory.PageSize))
            .Enabled(() => Offset + KPage.Length < Count).TestId("k-next-page")).Height(36).Padding(12, 0).AlignItems(Align.Center);
}
