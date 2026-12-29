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
        var ip = address?.Contains(':') == true ? $"[{address}]" : Known(address);
        return $"{ip}:{Range(host)} → {Range(target)}/{Known(protocol)}";
    }

    static string Publication(Binding port) =>
        Publication(port.Address, port.Host, port.Target, port.Protocol, port.Count);

    static FactLine PortScope() => new(Insight("Scope", "范围"), Insight(
        "Engine address only. Host, VM or remote placement and local forwarding are unknown.",
        "仅显示引擎报告的地址。宿主机、虚拟机或远端位置及本机转发情况未知。"));

    Node ContainerSummary(ResourceRow row, EngineRow item)
    {
        List<FactLine> facts = [
            new(Words.Name, row.Cells[0]),
            new(Words.Status, EngineState(Known(item.State))),
            new(Words.RuntimeStatus, Known(item.Status)),
            new(Words.Image, Known(item.Image))
        ];
        if (item.Ports.IsEmpty) facts.Add(new(Words.PublishedPorts, Insight("None listed", "未列出")));
        else
        {
            facts.Add(PortScope());
            foreach (var port in item.Ports) facts.Add(new(Words.PublishedAt, Publication(port)));
        }
        foreach (var port in item.ExposedPorts) facts.Add(new(ExposedLabel, Inventory.Exposure(port)));
        facts.AddRange([
            new(Insight("Ownership", "归属"), item.Project == null && item.Service == null
                ? Words.Unknown : Words.ComposeLabelsHint),
            new(Words.Project, Known(item.Project)),
            new(Words.Service, Known(item.Service)),
            new(Insight("Engine endpoint", "引擎地址"), Known(Engine?.Lease.Endpoint))
        ]);
        if (item.Project != null || item.Service != null)
        {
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
        facts.Add(new("ID", row.Id));
        Node Field(FactLine fact)
        {
            if (fact.Label == Words.Project && item.Project != null)
                return SubtleButton($"{Words.Project} · {item.Project}", () =>
                {
                    Navigate(Section.Projects);
                    Query = item.Project;
                }).TestId("owner-project");
            if (fact.Label == Words.Service && item.Service != null)
                return SubtleButton($"{Words.Service} · {item.Service}", () =>
                {
                    Query = item.Service;
                    _ = Project();
                }).TestId("owner-service");
            return Fact(fact);
        }
        return List(() => facts.Select((fact, i) => (fact, i)), item => item.i, item => Field(item.fact))
            .SelectionArea().Grow();
    }

    Node Dashboard() => Column(
        Row(Glyph(I.Home20Regular), Title(Words.Overview), Spacer(),
            ActionIcon(I.ArrowSync20Regular, Words.RefreshOverview, () => _ = Refresh())
                .Enabled(() => !Loading).TestId("refresh-overview"))
            .Height(44).AlignItems(Align.Center).Gap(8).Padding(12, 0), HRule(),
        Dynamic(() =>
        {
            if (Error != "") return Center(Text(Error).Wrap().Color(ThemeColors.Critical));
            if (Data?.Totals is not { } totals || Engine is not { } engine)
                return Center(Caption(Words.LoadingContainers));
            return new EngineOverview(this, engine, Data, totals).Grow();
        })).Grow();

    enum Breakdown { All, Running, Attention, Exited, Published }

    sealed partial class EngineOverview(Shell owner, EngineSession engine, Inventory data, Totals totals) : Component
    {
        [State] internal partial Breakdown Filter { get; set; } = totals.Issues > 0 ? Breakdown.Attention : Breakdown.All;
        [State] internal partial int Start { get; set; }

        static bool Matches(EngineRow item, Breakdown filter) => filter switch
        {
            Breakdown.Running => item.State == "running",
            Breakdown.Attention => item.State is "dead" or "restarting" || Inventory.Unhealthy(item),
            Breakdown.Exited => item.State == "exited",
            Breakdown.Published => !item.Ports.IsEmpty,
            _ => true
        };

        void Open(ResourceRow row)
        {
            if (!IsMounted || owner.Engine != engine || owner.Data != data || engine.Lease.Lifetime.IsCancellationRequested) return;
            owner.Navigate(Section.Containers);
            if (owner.Area != Section.Containers) return;
            owner.Query = row.Id;
            _ = owner.Project(member: row);
        }

        Node Stat(Breakdown filter, string label, int count, ColorToken color) =>
            Hit(Column(Caption(label), Text(count.ToString()).Color(color).FontSize(23).FontWeight(600))
                .Gap(3).Padding(10, 7).CornerRadius(6).Background(() => Filter == filter ? Tint : Side)
                .Border(1, Line), () => { Start = 0; Filter = filter; })
                .AccessibleName($"{label} · {count}").TestId($"overview-{filter}").Grow();

        Node Entry(ResourceRow row)
        {
            var item = row.Container!;
            var state = Inventory.Unhealthy(item) ? Words.Unhealthy : EngineState(Known(item.State));
            var color = Matches(item, Breakdown.Attention) ? ThemeColors.Critical :
                item.State == "running" ? ThemeColors.Success : Muted;
            var group = item.Project == null && item.Service == null
                ? Management(item) : $"{Words.Project} · {Known(item.Project)} / {Known(item.Service)}";
            var port = item.Ports.IsEmpty
                ? item.ExposedPorts.IsEmpty ? Insight("No publication listed", "未列出发布端口") :
                    $"{ExposedLabel} · {Inventory.Exposure(item.ExposedPorts[0])}" :
                Publication(item.Ports[0]) + (item.Ports.Length == 1 ? "" : $"  +{item.Ports.Length - 1}");
            var status = Known(item.Status);
            return Hit(Row(
                Column(Title(row.Cells[0]).ToolTip(row.Cells[0]), Caption(group).ToolTip(group)).Gap(3).Grow(),
                Column(Text(state).MaxLines(1).Color(color).FontWeight(600), Caption(status).ToolTip(status))
                    .Gap(3).Grow(),
                Column(Text(port).MaxLines(1).ToolTip(port), Caption(Known(item.Image)).ToolTip(Known(item.Image)))
                    .Gap(3).Grow(),
                Glyph(I.ChevronRight20Regular, 15).Foreground(Muted))
                .AlignItems(Align.Center).Padding(10, 0).Gap(8).Height(58).CornerRadius(5),
                () => Open(row)).AccessibleName($"{row.Cells[0]} · {state} · {Words.Details}").TestId("overview-row");
        }

        Node BreakdownList()
        {
            var filter = Filter;
            var rows = filter == Breakdown.All ? data.Rows : data.Rows.Where(r => Matches(r.Container!, filter)).ToArray();
            if (rows.Length == 0)
                return Center(Caption(data.Rows.Length == 0 ? Words.EmptySection(Words.Containers) :
                    filter == Breakdown.Attention ? Insight("No issues reported in this snapshot", "此快照未报告异常") : Words.NoMatchingResources));
            return Column(
                Row(Caption(Insight("Container / owner", "容器 / 归属")).Grow(),
                    Caption(Words.RuntimeStatus).Grow(),
                    Caption(Insight("Engine ports / image", "引擎端口 / 镜像")).Grow())
                    .Gap(8).Padding(10, 6, 33, 6), HRule(),
                List(() => rows.Skip(Start).Take(Inventory.PageSize), row => row.Id, Entry).ItemExtent(58).Grow(),
                Show(() => rows.Length > Inventory.PageSize, () => Row(
                    Text(() => $"{Start + 1} – {Math.Min(Start + Inventory.PageSize, rows.Length)} / {rows.Length}").Grow(),
                    ActionIcon(I.ChevronLeft20Regular, Words.PreviousPage, () => Start -= Inventory.PageSize)
                        .Enabled(() => Start > 0),
                    ActionIcon(I.ChevronRight20Regular, Words.NextPage, () => Start += Inventory.PageSize)
                        .Enabled(() => Start + Inventory.PageSize < rows.Length).TestId("overview-next"))
                    .Padding(10, 0).AlignItems(Align.Center))).Grow();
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
            return Column(
                Row(Glyph(I.Server20Regular, 26).Foreground(Blue),
                    Column(Text(() => owner.ConnectionLabel(lease)).FontSize(18).FontWeight(600).MaxLines(1),
                        Caption($"{engine.Kind} · API {engine.ApiVersion} · {endpoint}").ToolTip(endpoint)).Grow(),
                    Pill(access).TestId("overview-access"), Caption(Words.SnapshotAt(data.At.ToString("HH:mm:ss")))
                        .ToolTip($"{Words.SnapshotTime} · {data.At:yyyy-MM-dd HH:mm:ss}\n{Words.Session} · {lease.Generation}"))
                    .AlignItems(Align.Center).Gap(10),
                Row(Stat(Breakdown.All, Words.Containers, data.Rows.Length, Blue),
                    Stat(Breakdown.Running, Words.Running, totals.Running, ThemeColors.Success),
                    Stat(Breakdown.Attention, Insight("Attention", "需要关注"), totals.Issues, totals.Issues > 0 ? ThemeColors.Critical : Muted),
                    Stat(Breakdown.Exited, Words.Exited, totals.Exited, Muted),
                    Stat(Breakdown.Published, Insight("Published", "有发布端口"), published, Blue)).Gap(7),
                Dynamic(BreakdownList).Grow(),
                HRule(),
                Row(Text(Insight("Snapshot only. Open a container for metrics.", "仅显示快照。请进入容器查看指标。"))
                        .FontSize(12).Color(Muted).Wrap().Grow(),
                    Button(Words.ViewContainers, () => owner.Navigate(Section.Containers)),
                    Button($"{Words.Projects} · {totals.Projects}", () => owner.Navigate(Section.Projects)))
                    .AlignItems(Align.Center).Gap(8))
                .AlignItems(Align.Stretch).Padding(16, 12).Gap(10).Grow();
        }
    }
}
