namespace Forehold.Desktop;

internal sealed partial class Shell
{
    [State] internal partial ResourceRow? ForwardRow { get; set; }
    [State] internal partial ResourceRow? Selected { get; set; }
    [State] internal partial IReadOnlySet<ResourceRow> Selection { get; set; } = new HashSet<ResourceRow>();

    static string[] Headers(Section section) => section switch
    {
        Section.Containers => [Words.Name, Words.Status, Words.PublishedPorts, ExposedLabel, Words.Image, Words.Project, Words.RuntimeStatus],
        Section.Images => [Words.Image, Words.Size, Words.ImageID],
        Section.Networks => [Words.Network, Words.Driver, Words.NetworkID],
        Section.Volumes => [Words.Volume, Words.Driver],
        Section.Projects => [Words.Project, Words.RunningTotal, Words.LabeledServices, AttentionLabel, Words.Networks, Words.Volumes],
        _ => ["Pod", Words.Status, Words.InfraContainerID]
    };

    Node ResourceTable(Section area)
    {
        var compact = Options.Compact;
        var subtitle = !compact && area is Section.Containers or Section.Pods or Section.Images;
        Node Cell(ResourceRow row, int col)
        {
            if (area == Section.Containers && row.Entries != null) return GroupCell(row, col);
            var value = col == 0 && row.Tags is { Length: 0 } ? Words.Untagged : row.Cells[col];
            if (col == 0)
                return Row(Glyph(Label(area).Icon, 17).Foreground(Muted),
                    Column(Text(value).FontWeight(600).MaxLines(1).TestId("resource-name"),
                        Show(() => subtitle, () => Caption(row.Container != null ? ContainerLabel(row) : row.Subtitle ?? ""))).Grow().Gap(1))
                    .Gap(9).AlignItems(Align.Center).ToolTip(value);
            if (area == Section.Containers && col == 2 && row.Container is { Ports.IsEmpty: false } item)
            {
                if (item.Ports.Length == 1)
                {
                    var port = Publication(item.Ports[0]);
                    return Text(port).MaxLines(1).FontSize(13).ToolTip(port);
                }
                return Dynamic(() =>
                {
                    var query = PortQuery.Parse(Query.Trim());
                    var port = Publication(item.Ports.FirstOrDefault(query.Published) ?? item.Ports[0]);
                    return Text($"{port}  +{item.Ports.Length - 1}").MaxLines(1).FontSize(13).ToolTip(port);
                });
            }
            if (area == Section.Projects && col == 3 && row.Attention > 0)
                return Text(value).Color(ThemeColors.Caution);
            if (col == 1 && area is Section.Containers or Section.Pods)
            {
                var unhealthy = row.Container != null && Inventory.Unhealthy(row.Container);
                var label = unhealthy ? Words.Unhealthy : EngineState(value);
                var tone = unhealthy ? ThemeColors.Critical : value switch
                {
                    "running" => ThemeColors.Success,
                    "paused" => ThemeColors.Caution,
                    "restarting" => ThemeColors.Caution,
                    "exited" => Muted,
                    "created" => Muted,
                    "dead" => ThemeColors.Critical,
                    _ => Muted
                };
                return Row(Icon(I.Circle20Filled).Color(tone).Width(8).Height(8),
                    Text(label).MaxLines(1).Color(tone)).AlignItems(Align.Center).Gap(6);
            }
            return Text(value).MaxLines(1).FontSize(13).ToolTip(value);
        }

        GridTrack Width(int index) => (area, index) switch
        {
            (_, 0) => Star.AtLeast(185),
            (Section.Containers, 1) => 128,
            (Section.Containers, 2) => 218,
            (Section.Containers, 3) => 130,
            (Section.Containers, 4) => Star.AtLeast(165),
            (Section.Containers, 5) => 134,
            (Section.Containers, 6) => 164,
            (Section.Projects, 4 or 5) => 104,
            (Section.Images, 1) => 128,
            _ => Star.AtLeast(150)
        };
        return TableView(() => Page, r => r, Headers(area).Select((title, index) =>
                TableViewColumn(title, (ResourceRow r) => Cell(r, index), Width(index)).Sortable()).ToArray())
            .FrozenColumns(1).RowHeight(compact ? 30 : subtitle ? 50 : 38)
            .Sort(() => Sort, sort => { Sort = sort; _ = Project(); })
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

    Node Resources()
    {
        var area = Area;
        if (area == Section.Overview) return Dashboard();
        var filter = TextField(() => Query, value => { Query = value; _ = Project(true); })
            .MaxLength(128).Placeholder(() => area == Section.Containers && window.Size.Width >= 980 ? Words.ContainerFilter : Words.FilterResources)
            .Width(() => window.Size.Width < 980 ? 156 : 252).Height(30).TestId("filter");
        listFilter = new(filter);
        return Column(Row(Glyph(Label(area).Icon), Title(Label(area).Title),
                Text(() => Data == null ? "" : Data.Collapsed != null ? Insight($"{Count} rows", $"{Count} 行") : Count == Data.Rows.Length ? $"{Count}" : $"{Count} / {Data.Rows.Length}")
                    .Color(Muted).FontSize(12), Spacer(),
                Show(() => Filtering, () => Caption(Words.Filtering)),
                Show(() => area == Section.Images,
                    () => WriteButton(Forehold.Runtime.RuntimeAction.Pull)),
                filter,
                Show(() => area == Section.Containers, () =>
                    CheckBox(Words.Running, () => Running, v => { Running = v; _ = Project(); }).TestId("running")),
                Show(() => Loading, () => ActionIcon(I.Dismiss20Regular, Words.CancelRead, () =>
                    { Clear(false); Error = Words.ReadCanceled; }).TestId("cancel-read"),
                    () => ActionIcon(I.ArrowSync20Regular, Words.RefreshList, () => _ = Refresh()).TestId("refresh")))
            .Height(44).AlignItems(Align.Center).Padding(12, 0).Gap(8),
            Show(() => area == Section.Containers, ContainerTools),
            Show(() => area == Section.Projects, ProjectTools),
            HRule(),
            Row(Show(() => Selected == null || window.Size.Width >= 1080, () => Column(
                    Show(() => Error.Length > 0,
                        () => Center(Glyph(I.Warning20Regular, 32).Foreground(ThemeColors.Caution), Title(Words.FailedToLoadList),
                            Text(() => Error).Wrap(), Button(Words.Retry, () => Refresh())),
                        () => Show(() => Loading || (Filtering && Page.Length == 0),
                            () => Center(Caption(Words.LoadingList)),
                            () => Show(() => Page.Length != 0, () => ResourceTable(area),
                                () => Show(() => Query.Length > 0 || Running,
                                    () => Center(Title(Words.NoMatchingResources), Button(Words.ClearFilters, () =>
                                    { Query = ""; Running = false; _ = Project(); })),
                                    () => Center(Glyph(Label(area).Icon, 36).Foreground(Muted),
                                        Title(Words.EmptySection(Label(area).Title))))))),
                    Show(() => Count > Inventory.PageSize, () => Row(
                        Caption(Words.Page),
                        Text(() => $"{Offset + 1} – {Offset + Page.Length} / {Count}").Grow(),
                        ActionIcon(I.ChevronLeft20Regular, Words.PreviousPage, () => SetPage(Offset - Inventory.PageSize))
                            .Enabled(() => Offset > 0),
                        ActionIcon(I.ChevronRight20Regular, Words.NextPage, () => SetPage(Offset + Inventory.PageSize))
                            .Enabled(() => Offset + Page.Length < Count).TestId("next"))
                        .Height(34).AlignItems(Align.Center).Padding(12, 0).Gap(8))).Grow()),
                Dynamic(() => Selected is { } row ? Detail(row) : null)).Grow())
            .Grow().Shortcut(new('f', KeyModifiers.Primary), () => filter.Focus());
    }
}
