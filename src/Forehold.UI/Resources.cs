using System.Collections.Immutable;
using Forehold.Runtime;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    [State] internal partial ResourceRow? ForwardRow { get; set; }
    [State] internal partial ResourceRow? Selected { get; set; }
    [State] internal partial IReadOnlySet<ResourceRow> Selection { get; set; } = new HashSet<ResourceRow>();

    static string[] Headers(Section section) => section switch
    {
        Section.Containers => [Words.Name, Words.Status, Words.PublishedPorts, ExposedLabel, Words.Image, "Compose", Words.RuntimeStatus],
        Section.Images => [Words.Image, Words.Size, Words.ImageID],
        Section.Networks => [Words.Network, Words.Driver, "Compose", Words.NetworkID],
        Section.Volumes => [Words.Volume, Words.Driver, "Compose", Insight("Mount point", "挂载点")],
        Section.Projects => ["Compose", Words.RunningTotal, Words.LabeledServices, AttentionLabel, Words.Networks, Words.Volumes],
        _ => ["Pod", Words.Status, Words.InfraContainerID]
    };

    [State] private partial ImmutableHashSet<(Section, int)> HiddenColumns { get; set; } =
        [(Section.Containers, 3), (Section.Containers, 5), (Section.Containers, 6)];

    Node ChooseColumns(Section area) =>
        SubtleIconButton(I.TableSettings20Regular, Insight("Choose columns", "选择列")).TestId("inventory-columns")
            .Flyout(() =>
            {
                var labels = Headers(area);
                return Column(Enumerable.Range(1, labels.Length - 1).Select(i =>
                    CheckBox(labels[i], () => !HiddenColumns.Contains((area, i)), visible =>
                    {
                        HiddenColumns = visible ? HiddenColumns.Remove((area, i)) : HiddenColumns.Add((area, i));
                        if (!visible && Sort.IndexOf(i) >= 0)
                        {
                            Sort = TableViewSort.None;
                            _ = Project();
                        }
                    }).TestId($"column-{i}")).ToArray()).Gap(6);
            }, FlyoutPlacement.Bottom);

    // Sort the original fields regardless of the current column visibility.
    static TableViewSort MapColumns(TableViewSort sort, Func<int, int> map)
    {
        var result = TableViewSort.None;
        for (var i = 0; i < sort.Count; i++)
        {
            var column = map(sort[i].Column);
            if (column >= 0) result = result.ThenBy(column, sort[i].Descending);
        }
        return result;
    }

    Node ResourceTable(Section area)
    {
        var compact = Options.Compact;
        var subtitle = !compact && area is Section.Containers or Section.Pods or Section.Images;
        var headers = Headers(area);
        var indices = Enumerable.Range(0, headers.Length).Where(i => !HiddenColumns.Contains((area, i))).ToArray();
        var combineStatus = area == Section.Containers && subtitle && !indices.Contains(6);
        var combinePorts = area == Section.Containers && !indices.Contains(3);
        if (combinePorts) headers[2] = Insight("Ports", "端口");
        Node Cell(ResourceRow row, int col)
        {
            if (area == Section.Containers && row.Entries != null) return GroupCell(row, col);
            var value = row.Cells[col];
            if (col == 0)
            {
                string Name() => area == Section.Images ? row.DisplayName(Query) : value;
                var note = row.Container != null ? ContainerLabel(row) : row.Subtitle ?? "";
                if (containers != null && row.RelatedContainers is { Length: > 0 } related)
                    note += Insight($" · {related.Length} linked", $" · 关联 {related.Length} 个容器");
                if (row.Tags is { Length: > 1 } tags) note += $"  ·  +{tags.Length - 1} {Words.ImageTag}";
                return Row(Show(() => area == Section.Containers && row.Container?.Project != null && Data?.Collapsed != null,
                        () => ComposeBranch(row)),
                    Row(Row(Glyph(Label(area).Icon, 17).Foreground(Muted)).Width(area == Section.Containers ? 24 : 17)
                        .Justify(Justify.Center).AlignItems(Align.Center),
                    Column(Text(Name).FontWeight(600).MaxLines(1).TestId("resource-name"),
                        Show(() => subtitle, () => Caption(note).ToolTip(note))).Grow().Gap(2))
                    .Gap(8).AlignItems(Align.Center).Grow()).AlignItems(Align.Center).ToolTip(() => Text(Name));
            }
            if (area == Section.Containers && col == 2 && row.Container is { } item)
            {
                var exposed = combinePorts && !item.ExposedPorts.IsEmpty;
                if (item.Ports.IsEmpty && exposed)
                    return Text($"{ExposedLabel} · {row.Cells[3]}").FontSize(12).Color(Muted).MaxLines(1).ToolTip(row.Cells[3]);
                if (!item.Ports.IsEmpty)
                    return Dynamic(() =>
                    {
                        var query = PortQuery.Parse(Query.Trim());
                        var port = Publication(item.Ports.FirstOrDefault(query.Published) ?? item.Ports[0]);
                        var count = item.Ports.Length - 1;
                        var hint = string.Join("\n", item.Ports.Take(12).Select(p => Publication(p)));
                        return Column(Text(count == 0 ? port : $"{port}  +{count}").MaxLines(1).ToolTip(hint),
                            Show(() => exposed && !compact, () => Caption($"{ExposedLabel} · {row.Cells[3]}").ToolTip(row.Cells[3]))).Gap(2);
                    });
            }
            if (area == Section.Projects && col == 3 && row.Attention > 0)
                return Row(Glyph(I.Warning20Regular, 15), Text(value).FontWeight(600))
                    .AlignItems(Align.Center).Gap(5).Foreground(ThemeColors.Caution);
            if (col == 1 && area is Section.Containers or Section.Pods)
            {
                var unhealthy = row.Container != null && Inventory.Unhealthy(row.Container);
                var label = unhealthy ? Words.Unhealthy : EngineState(value);
                var tone = unhealthy ? ThemeColors.Critical : value switch
                {
                    "running" or "Running" => ThemeColors.Success,
                    "paused" or "Paused" or "restarting" or "degraded" or "Degraded" => ThemeColors.Caution,
                    "dead" or "Dead" or "error" or "Error" => ThemeColors.Critical,
                    _ => Muted
                };
                return Column(Row(Icon(I.Circle20Filled).Color(tone).Width(8).Height(8),
                        Text(label).MaxLines(1).Color(tone)).AlignItems(Align.Center).Gap(6),
                    Show(() => combineStatus && row.Container?.Status != null,
                        () => Caption(row.Cells[6]).ToolTip(row.Cells[6]))).Gap(2);
            }
            return Text(value).MaxLines(1).FontSize(13).ToolTip(value);
        }

        GridTrack Width(int index) => (area, index) switch
        {
            (Section.Containers, 0) => Star.AtLeast(224),
            (_, 0) => Star.AtLeast(175),
            (Section.Containers, 1) => 132,
            (Section.Containers, 2) => 218,
            (Section.Containers, 3) => 130,
            (Section.Containers, 4) => Star.AtLeast(152),
            (Section.Containers, 5) => 134,
            (Section.Containers, 6) => 164,
            (Section.Projects, 4 or 5) => 98,
            (Section.Projects, _) => 133,
            (Section.Images or Section.Networks or Section.Volumes or Section.Pods, 1) => 128,
            _ => Star.AtLeast(148)
        };
        var columns = indices.Select(i => TableViewColumn(headers[i], (ResourceRow r) => Cell(r, i), Width(i)).Sortable())
            .Append(TableViewColumn(Words.Action, (ResourceRow r) => RowActions(r, area),
                area is Section.Containers or Section.Images or Section.Projects ? 124 : 94).Resizable(false)).ToArray();
        return TableView(() => Page, r => r, columns)
            .FrozenColumns(1).RowHeight(compact ? 30 : subtitle ? 50 : 42)
            .Sort(() => MapColumns(Sort, i => Array.IndexOf(indices, i)),
                sort => { Sort = MapColumns(sort, i => indices[i]); _ = Project(); })
            .Selects(SelectionMode.Single, () => Selection, rows => Select(rows.FirstOrDefault()))
            .OnRowInvoked(Select).Grow().TestId("table");
    }

    void Select(ResourceRow? row)
    {
        if (row == Selected) return;
        CloseDetail();
        if (row == null || !Page.Contains(row)) return;
        Selected = row;
        Selection = new HashSet<ResourceRow> { row };
    }

    Node ResourceFilters(Section area)
    {
        InventoryFilter[] values = area switch
        {
            Section.Containers or Section.Pods => [InventoryFilter.All, InventoryFilter.Running, InventoryFilter.Stopped, InventoryFilter.Attention],
            Section.Projects => [InventoryFilter.All, InventoryFilter.Attention],
            Section.Images => [InventoryFilter.All, InventoryFilter.Tagged, InventoryFilter.Untagged],
            _ => [InventoryFilter.All, InventoryFilter.Compose]
        };
        return SelectorBar(() => values, v => v, v => SelectorBarItem(v switch
        {
            InventoryFilter.Running => Words.Running,
            InventoryFilter.Stopped => Words.Stopped,
            InventoryFilter.Attention => Insight("Issues", "需要关注"),
            InventoryFilter.Tagged => Insight("Tagged", "有标签"),
            InventoryFilter.Untagged => Words.Untagged,
            InventoryFilter.Compose => "Compose",
            _ => Insight("All", "全部")
        }).ItemContainer(node => node.TestId(v == InventoryFilter.Running ? "running" : $"filter-{v}")),
        () => FilterBy, value =>
        {
            if (FilterBy == value) return;
            FilterBy = value;
            _ = Project();
        })
            .AccessibleName(Words.FilterResources).TestId("inventory-filters");
    }

    static Node InventoryPager(string label, Func<int> count, Func<int> offset, Action<int> setOffset,
        string nextId, int pageSize = Inventory.PageSize, string? previousId = null) => Show(() => count() > pageSize, () =>
    {
        int Pages() => (count() + pageSize - 1) / pageSize;
        string Range() => $"{offset() + 1} – {Math.Min(offset() + pageSize, count())} / {count()}";
        var pager = PagerControl(Pages, () => offset() / pageSize, page => setOffset(page * pageSize),
            prefixText: "", suffixText: Slot(() => $"/ {Pages()}"));
        pager.NextButton.TestId(nextId);
        if (previousId != null) pager.PreviousButton.TestId(previousId);
        return Row(Text(Range).MaxLines(1).FontSize(12).Color(Muted).ToolTip(() => Text(Range)).Grow(),
                pager.AccessibleName($"{label} · {Words.Page}"))
            .AlignItems(Align.Center).Gap(6).Padding(10, 3);
    });

    Node Resources()
    {
        var area = Area;
        if (area == Section.Overview) return Dashboard();
        var hint = area switch
        {
            Section.Containers => Words.ContainerFilter,
            Section.Images => Insight("Image, tag, digest or container", "镜像、标签、摘要或关联容器"),
            Section.Projects => Insight("Project, service or port", "项目、服务或端口"),
            Section.Networks => Insight("Name, driver or Compose", "名称、驱动或 Compose"),
            Section.Volumes => Insight("Name, driver or mount point", "名称、驱动或挂载点"),
            _ => Insight("Pod name, ID, status or container", "Pod 名称、ID、状态或关联容器")
        };
        var filter = TextField(() => Query, value => { Query = value; _ = Project(true); })
            .MaxLength(128).Placeholder(() => window.Size.Width < 980 ? Words.FilterResources : hint)
            .AccessibleName(hint).ToolTip(hint).ClearButton(true)
            .Width(() => window.Size.Width < 980 ? 158 : 248).Height(32).TestId("filter");
        listFilter = new(filter);
        bool active() => Query.Length > 0 || FilterBy != InventoryFilter.All;
        string count()
        {
            if (Data is not { } data) return "";
            if (!active()) return $"{data.Rows.Length}";
            return $"{MatchedResources} / {data.Rows.Length}";
        }
        return Column(Row(Text(Label(area).Title).FontSize(20).FontWeight(600).MaxLines(1),
                Text(count).Color(Muted).FontSize(13).MaxLines(1).TestId("inventory-count")
                    .Visible(() => window.Size.Width >= 920 || area is not (Section.Projects or Section.Images)), Spacer(),
                Show(() => Filtering, () => ProgressRing().Width(16).Height(16).AccessibleName(Words.Filtering)),
                Show(() => window.Size.Width >= 1170 && Data != null,
                    () => Text(() => Insight($"Updated {Data?.At:HH:mm:ss}", $"更新于 {Data?.At:HH:mm:ss}"))
                        .FontSize(12).Color(Muted)),
                Show(() => area == Section.Images, () => WriteButton(RuntimeAction.Pull)),
                Show(() => area == Section.Projects && ComposeSupport?.Import == true,
                    () => AccentButton(() => window.Size.Width < 920 ? Insight("Import…", "导入…") : ImportTitle, ImportCompose)
                        .ToolTip(ImportTitle).Enabled(() => !Loading && !Saving).TestId("compose-import")),
                filter, ChooseColumns(area),
                Show(() => Loading, () => ActionIcon(I.Dismiss20Regular, Words.CancelRead, () =>
                    { Clear(false); Error = Words.ReadCanceled; }).TestId("cancel-read"),
                    () => ActionIcon(I.ArrowSync20Regular, Words.RefreshList, () => _ = Refresh()).TestId("refresh")))
            .Height(52).AlignItems(Align.Center).Padding(16, 0).Gap(8),
            Row(ResourceFilters(area), Spacer(),
                Show(() => area == Section.Containers, ContainerTools),
                Show(() => area == Section.Projects, ProjectTools)).AlignItems(Align.Center).Padding(start: 4, end: 16),
            Show(() => area == Section.Projects && Data?.Scan != null, ProjectSources),
            HRule(),
            Row(Show(() => Selected == null || SplitDetail, () => Column(
                    Show(() => Error.Length > 0,
                        () => Center(Glyph(I.Warning20Regular, 32).Foreground(ThemeColors.Caution), Title(Words.FailedToLoadList),
                            Text(() => Error).Wrap(), Button(Words.Retry, () => Refresh())),
                        () => Show(() => Loading || (Filtering && Page.Length == 0),
                            () => Center(ProgressRing(), Caption(Words.LoadingList)),
                            () => Show(() => Page.Length != 0, () => Dynamic(() => ResourceTable(area)).Grow(),
                                () => Show(active,
                                    () => Center(Glyph(I.Search20Regular, 28).Foreground(Muted), Title(Words.NoMatchingResources),
                                        Show(() => area == Section.Projects && Data?.Scan == null && Query.Length > 0,
                                            () => Text(Insight("Choose “Read networks & volumes” to include projects without containers.",
                                                "选择“读取网络和卷”可查找没有容器的项目。")).FontSize(12).Color(Muted).Wrap()),
                                        Button(Words.ClearFilters, () =>
                                        { Query = ""; FilterBy = InventoryFilter.All; _ = Project(); }).TestId("clear-filters")),
                                    () => Center(Glyph(Label(area).Icon, 36).Foreground(Muted),
                                        Title(Words.EmptySection(Label(area).Title)),
                                        Show(() => area == Section.Containers, () =>
                                            Button(Words.Images, () => Navigate(Section.Images)))))))),
                    InventoryPager(Label(area).Title, () => Count, () => Offset, SetPage, "next")).Grow()),
                Dynamic(() => Selected is { } row ? PageEntrance(Detail(row)) : null)).Grow())
            .Grow().Shortcut(new('f', KeyModifiers.Primary), () => filter.Focus());
    }
}
