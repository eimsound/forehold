using Forehold.Application;
using Forehold.Runtime;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    static string Insight(string english, string chinese) => Chinese ? chinese : english;
    static string Known(string? value) => string.IsNullOrWhiteSpace(value) ? Words.Unknown : value;

    static string Publication(string? address, long host, long target, string protocol, long count = 1)
    {
        string Range(long start) => start <= 0 ? Words.Unknown : count <= 1 ? $"{start}" : $"{start}–{start + count - 1}";
        var ip = string.IsNullOrWhiteSpace(address) ? "" : address.Contains(':') ? $"[{address}]:" : $"{address}:";
        return $"{ip}{Range(host)} → {Range(target)}/{Known(protocol)}";
    }

    static string Publication(Binding port) =>
        Publication(port.Address, port.Host, port.Target, port.Protocol, port.Count);

    static FactLine PortScope() => new(Insight("Scope", "范围"), Insight(
        "Engine address only. Host, VM or remote placement and local forwarding are unknown.",
        "仅显示引擎报告的地址。宿主机、虚拟机或远端位置及本机转发情况未知。"));

    Node ContainerSummary(ResourceRow row, EngineRow item)
    {
        var reference = string.IsNullOrWhiteSpace(item.Image) ? item.ImageId : item.Image;
        List<FactLine> facts = [
            new(Words.Name, row.Cells[0]),
            new(Words.Status, EngineState(Known(item.State))),
            new(Words.RuntimeStatus, Known(item.Status)),
            new(Words.Image, Known(reference))
        ];
        if (item.Ports.IsEmpty) facts.Add(new(Words.PublishedPorts, Insight("None listed", "未列出")));
        else
        {
            facts.Add(PortScope());
            foreach (var port in item.Ports) facts.Add(new(Words.PublishedAt, Publication(port)));
        }
        foreach (var port in item.ExposedPorts) facts.Add(new(ExposedLabel, Inventory.Exposure(port)));
        facts.Add(new(Insight("Ownership", "归属"), item.Project == null && item.Service == null
            ? Management(item) : Words.ComposeLabelsHint));
        if (item.Project != null || item.Service != null)
        {
            facts.Add(new("Compose", Known(item.Project)));
            facts.Add(new(Words.Service, Known(item.Service)));
            facts.Add(new(Insight("Replica number", "副本序号"), item.Ordinal?.ToString() ?? Words.Unknown));
            facts.Add(new(OneOffLabel, item.OneOff is bool once ? once ? Words.Yes : Words.No : Words.Unknown));
        }
        if (item.PodId != null || item.PodName != null || item.Infrastructure != null)
        {
            facts.Add(new("Pod", Known(item.PodName)));
            facts.Add(new("Pod ID", Known(item.PodId)));
            facts.Add(new(Insight("Infrastructure", "基础容器"),
                item.Infrastructure is bool infra ? infra ? Words.Yes : Words.No : Words.Unknown));
        }
        facts.Add(new(Insight("Engine endpoint", "引擎地址"), Known(Engine?.Lease.Endpoint)));
        facts.Add(new("ID", row.Id));
        Node Field(FactLine fact)
        {
            if (fact.Label == Words.Name && item.Names.Length > 0) return ResourceFact(fact, "copy-resource-name");
            if (fact.Label == Words.Image && !string.IsNullOrWhiteSpace(reference))
            {
                var query = Inventory.ImageKey(item.ImageId);
                return ResourceFact(fact, "copy-image-tag", ("owner-image",
                    () => FilterResources(row, Section.Images, string.IsNullOrEmpty(query) ? reference : query)));
            }
            if (fact.Label == Words.PublishedAt) return ResourceFact(fact, "copy-published-port");
            if (fact.Label == "Compose" && item.Project != null)
                return ResourceFact(fact, "copy-project", ("owner-project",
                    () => FilterResources(row, Section.Projects, item.Project)));
            if (fact.Label == Words.Service && item.Service != null)
                return ResourceFact(fact, "copy-service", ("owner-service",
                    () => FilterResources(row, Section.Containers, item.Service)));
            if (fact.Label == "Pod ID" && item.PodId != null && Engine?.Kind == EngineKind.Podman)
                return ResourceFact(fact, "copy-pod-id", ("owner-pod",
                    () => FilterResources(row, Section.Pods, item.PodId)));
            return Fact(fact);
        }
        return List(() => facts.Select((fact, i) => (fact, i)), item => item.i, item => Field(item.fact))
            .SelectionArea().Grow();
    }

    Node Dashboard() => Column(
        Row(Text(Words.Overview).FontSize(20).FontWeight(600), Spacer(),
            Show(() => Data != null, () =>
                Caption(Words.SnapshotAt(Data!.At.ToString("HH:mm:ss")))
                    .ToolTip($"{Words.SnapshotTime} · {Data.At:yyyy-MM-dd HH:mm:ss}")),
            ActionIcon(I.ArrowSync20Regular, Words.RefreshOverview, () => _ = Refresh())
                .Enabled(() => !Loading).TestId("refresh-overview"))
            .Height(52).AlignItems(Align.Center).Gap(8).Padding(16, 0), HRule(),
        Dynamic(() =>
        {
            if (Error != "") return Center(Glyph(I.Warning20Regular, 32).Foreground(ThemeColors.Caution),
                Title(Words.FailedToLoadList), Text(Error).Wrap().LiveRegion(), Button(Words.Retry, () => Refresh()));
            if (Data?.Totals is not { } totals || Engine is not { } engine)
                return Center(ProgressRing(), Caption(Words.LoadingContainers).LiveRegion());
            return new EngineOverview(this, engine, Data, totals).Grow();
        })).Grow();

    enum Breakdown { All, Running, Attention, Exited, Published }

    sealed partial class EngineOverview(Shell owner, EngineSession engine, Inventory data, Totals totals) : Component
    {
        [State] internal partial Breakdown Filter { get; set; } = totals.Issues > 0 ? Breakdown.Attention : Breakdown.All;
        [State] internal partial int Start { get; set; }
        [State] private partial string Search { get; set; } = "";
        [State] private partial ResourceRow[] MatchesQuery { get; set; } = data.Rows;
        [State] private partial bool Busy { get; set; }
        CancellationTokenSource? search;

        async Task Find(string query)
        {
            Search = query;
            Cancel(ref search);
            Start = 0;
            if (string.IsNullOrWhiteSpace(query))
            {
                Busy = false;
                MatchesQuery = data.Rows;
                return;
            }
            using var request = search = CancellationTokenSource.CreateLinkedTokenSource(Unmounted);
            var token = request.Token;
            Busy = true;
            try
            {
                await Task.Delay(140, token);
                var result = await Task.Run(() => data.Filter(query, TableViewSort.None,
                    Section.Containers, InventoryFilter.All, token), token);
                if (search == request) MatchesQuery = result.Rows;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            finally
            {
                if (search == request) { Busy = false; search = null; }
            }
        }

        static bool Matches(EngineRow item, Breakdown filter) => filter switch
        {
            Breakdown.Running => item.State == "running",
            Breakdown.Attention => item.State is "dead" or "restarting" || Inventory.Unhealthy(item),
            Breakdown.Exited => item.State == "exited",
            Breakdown.Published => !item.Ports.IsEmpty,
            _ => true
        };

        async Task Open(ResourceRow row, DetailTab tab = DetailTab.Summary)
        {
            if (!IsMounted || Busy || owner.Engine != engine || owner.Data != data || engine.Lease.Lifetime.IsCancellationRequested) return;
            owner.Navigate(Section.Containers);
            if (owner.Area != Section.Containers) return;
            owner.Query = row.Id;
            await owner.Project(member: row);
            if (tab != DetailTab.Summary && owner.Engine == engine && owner.Selected == row && owner.Tab == DetailTab.Summary)
                await owner.Inspect(tab);
        }

        SegmentedItem Stat(Breakdown filter, string label, int count, ColorToken color) =>
            SegmentedItem(Slot(() => Column(
                    Text(count.ToString("N0")).Color(color).FontSize(21).FontWeight(600).MaxLines(1),
                    Text(label).FontSize(12).Color(() => Filter == filter ? Blue : Muted).MaxLines(1))
                .AlignItems(Align.Center).AlignSelf(Align.Center).Gap(2), $"{label} · {count}"))
                .ItemContainer(item => item.ToolTip(label).TestId($"overview-{filter}"));

        Node Entry(ResourceRow row)
        {
            var item = row.Container!;
            var state = Inventory.Unhealthy(item) ? Words.Unhealthy : EngineState(Known(item.State));
            var color = Matches(item, Breakdown.Attention) ? ThemeColors.Critical :
                item.State == "running" ? ThemeColors.Success : Muted;
            var group = item.Project == null ? Management(item) :
                item.Service == null ? item.Project : $"{item.Project} / {item.Service}";
            var port = item.Ports.IsEmpty
                ? item.ExposedPorts.IsEmpty ? "—" : $"{ExposedLabel} · {Inventory.Exposure(item.ExposedPorts[0])}"
                : Publication(item.Ports[0]) + (item.Ports.Length == 1 ? "" : $"  +{item.Ports.Length - 1}");
            var status = string.IsNullOrWhiteSpace(item.Status) ? "" : item.Status;
            return Row(Row(
                    Column(Title(row.Cells[0]).ToolTip(row.Cells[0]), Caption(group).ToolTip(group)).Gap(2).Grow(),
                    Column(Row(Icon(I.Circle20Filled).Width(8).Height(8).Color(color), Text(state).MaxLines(1))
                            .AlignItems(Align.Center).Gap(6),
                        Show(() => status.Length > 0, () => Caption(status).ToolTip(status)))
                        .Gap(2).Width(() => Compact ? 92 : 156),
                    Column(Text(port).MaxLines(1).ToolTip(port), Caption(Known(item.Image)).ToolTip(Known(item.Image)))
                        .Gap(2).Grow())
                    .AlignItems(Align.Center).Gap(10).Grow(),
                ActionIcon(I.DocumentText20Regular, Words.Logs, () => _ = Open(row, DetailTab.Logs)).TestId("overview-logs"),
                ActionIcon(I.Pulse20Regular, Words.Metrics, () => _ = Open(row, DetailTab.Metrics)).TestId("overview-metrics"))
                .AlignItems(Align.Center);
        }

        bool Compact => owner.window.Size.Width < 1000;

        Node BreakdownList()
        {
            var filter = Filter;
            var rows = filter == Breakdown.All ? MatchesQuery : MatchesQuery.Where(r => Matches(r.Container!, filter)).ToArray();
            if (rows.Length == 0)
                return Center(Glyph(data.Rows.Length == 0 ? I.Box20Regular : I.Search20Regular, 30).Foreground(Muted),
                    Title(data.Rows.Length == 0 ? Words.EmptySection(Words.Containers) :
                        filter == Breakdown.Attention && totals.Issues == 0
                            ? Insight("No issues reported in this snapshot", "此快照未报告异常") : Words.NoMatchingResources),
                    Show(() => data.Rows.Length > 0, () => Button(Words.ClearFilters, () =>
                    {
                        Filter = Breakdown.All;
                        _ = Find("");
                    }).TestId("overview-clear")));
            return Column(
                Row(Caption(Words.Containers).Grow(), Caption(Words.Status).Width(() => Compact ? 92 : 156),
                    Caption(Words.PublishedPorts).Grow())
                    .Gap(10).Padding(16, 7, 74, 7).Background(Side), HRule(),
                ListView(() => rows.Skip(Start).Take(Inventory.PageSize), row => row.Id, Entry)
                    .ItemHeight(58).Selects(SelectionMode.None).TypeAheadText(row => row.Cells[0])
                    .ItemContainer((row, node) => node.TestId("overview-row"))
                    .OnItemInvoked(row => _ = Open(row)).AccessibleName(Words.Containers).Grow(),
                InventoryPager(Words.Containers, () => rows.Length, () => Start, start => Start = start, "overview-next")).Grow();
        }

        protected override Node Build()
        {
            var published = data.Rows.Count(r => !r.Container!.Ports.IsEmpty);
            var lease = engine.Lease;
            var access = Words.ReadOnly;
            var endpoint = lease.Endpoint;
#if FOREHOLD_WEB
            if (engine.CanWrite) access = MainApp.Web.ServerAccess;
#else
            endpoint = $"{TransportName(EngineTarget(lease.Profile))} · {lease.Endpoint}";
            if (owner.VerifiedReader(engine)) access = Insight("Direct access", "直接操作");
#endif
            var filter = TextField(() => Search, value => _ = Find(value)).ClearButton(true).MaxLength(128)
                .Placeholder(Words.ContainerFilter).AccessibleName(Words.FilterContainers).TestId("overview-filter")
                .Width(() => Compact ? 168 : 252);
            owner.listFilter = new(filter);
            return Column(
                Row(Image(engine.Kind == EngineKind.Podman ? ConnectionMarks.Podman : ConnectionMarks.Docker)
                        .Width(34).Height(34),
                    Column(Text(() => owner.ConnectionLabel(lease)).FontSize(16).FontWeight(600).MaxLines(1),
                        Caption($"{engine.Kind} · API {engine.ApiVersion} · {endpoint}").ToolTip(endpoint)).Gap(2).Grow(),
                    Pill(access).TestId("overview-access"),
                    ActionIcon(I.Info20Regular, Words.ConnectionDetails, owner.ShowSessionDetails))
                    .AlignItems(Align.Center).Gap(10),
                Segmented(() => (int)Filter, index => { Start = 0; Filter = (Breakdown)index; },
                    Stat(Breakdown.All, Words.Containers, data.Rows.Length, ThemeColors.Foreground),
                    Stat(Breakdown.Running, Words.Running, totals.Running, ThemeColors.Success),
                    Stat(Breakdown.Attention, Insight("Attention", "需要关注"), totals.Issues, totals.Issues > 0 ? ThemeColors.Critical : Muted),
                    Stat(Breakdown.Exited, Words.Exited, totals.Exited, Muted),
                    Stat(Breakdown.Published, Insight("Published", "有发布端口"), published, ThemeColors.Foreground))
                    .Height(68).AccessibleName(Words.FilterContainers).TestId("overview-filters"),
                HRule(),
                Row(filter, Show(() => Busy, () => ProgressRing().Width(16).Height(16)), Spacer(),
                    SubtleButton($"Compose · {totals.Projects}", () => owner.Navigate(Section.Projects)),
                    Button(Words.ViewContainers, () => owner.Navigate(Section.Containers))).AlignItems(Align.Center).Gap(8),
                Dynamic(BreakdownList).Enabled(() => !Busy).Grow())
                .AlignItems(Align.Stretch).Padding(16, 12, 16, 4).Gap(10).Grow()
                .Shortcut(new('f', KeyModifiers.Primary), () => filter.Focus());
        }
    }
}
