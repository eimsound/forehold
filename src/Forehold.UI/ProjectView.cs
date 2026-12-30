using System.Collections.Immutable;
using Forehold.Application;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    static string AttentionLabel => Insight("Needs attention", "需要关注");
    static string ExposedLabel => Insight("Exposed only", "仅容器内");
    static string OneOffLabel => Insight("One-off", "一次性");
    static string Replica(EngineRow item) => item.OneOff == true ? $" · {OneOffLabel}"
        : item.Ordinal is { } number ? $" · #{number}" : "";

    static string Management(EngineRow item) =>
        item.ManagedBy == ContainerManager.None ? Words.Unknown :
        item.ManagedBy.ToString().Replace("Systemd", "systemd").Replace("Cluster", Insight("Cluster", "集群"));

    static string ContainerLabel(ResourceRow row)
    {
        var item = row.Container!;
        var label = item.Service == null ? row.Subtitle : $"{item.Service}{Replica(item)}";
        if (item.ManagedBy != ContainerManager.None) label += $" · {Management(item)}";
        if (item.PodName != null) label += $" · {item.PodName}";
        return label ?? "";
    }

    ImmutableHashSet<string>? collapsedProjects = [];

    Inventory ContainerList(Inventory source) =>
        collapsedProjects == null ? source : source with { Collapsed = collapsedProjects };

    void GroupProjects(ImmutableHashSet<string>? collapsed)
    {
        if (Area != Section.Containers || containers == null || Loading) return;
        collapsedProjects = collapsed;
        Data = ContainerList(containers);
        _ = Project();
    }

    Node GroupCell(ResourceRow project, int col)
    {
        if (col == 1) return Column(Text($"{Words.Running} · {project.Cells[1]}").MaxLines(1)
                .Color(project.Attention > 0 ? ThemeColors.Caution : Muted),
            Show(() => !Options.Compact && project.Attention > 0,
                () => Caption($"{Insight("Attention", "需关注")} · {project.Attention}")));
        if (col != 0) return Text("");
        bool Closed() => Data?.Collapsed?.Contains(project.Id) == true;
        string ToggleLabel() => Closed() ? Insight("Expand Compose", "展开 Compose") : Words.Collapse;
        var toggle = SubtleIconButton(Slot(() => ExpanderChevron(() => !Closed())), Slot(ToggleLabel), () =>
            {
                if (Data?.Collapsed is not { } collapsed) return;
                GroupProjects(Closed() ? collapsed.Remove(project.Id) : collapsed.Add(project.Id));
            }).Width(24).Height(26).Padding(0)
            .Semantics(s => s.Expanded(!Closed())).TestId("toggle-project");
        return Row(toggle,
            Column(Title(project.Id).ToolTip(project.Id).TestId("project-heading"),
                Show(() => !Options.Compact, () => Caption($"{Words.LabeledServices} · {project.Services}"))).Grow())
            .AlignItems(Align.Center).Gap(8);
    }

    async Task ReadProjectAssets()
    {
        if (Area != Section.Projects || Engine is not { } engine || Data is not { Source: not null } data ||
            Loading || Saving) return;
        CloseDetail();
        using var request = reading = CancellationTokenSource.CreateLinkedTokenSource(engine.Lease.Lifetime);
        Loading = true;
        try
        {
            var result = await Task.Run(() => data.IncludeAssets(engine, Describe, request.Token));
            if (reading != request || Data != data || Engine != engine) return;
            engine.Lease.ThrowIfExpired();
            Data = result;
            _ = Project();
        }
        catch (Exception e)
        {
            if (reading == request) Notice = Describe(e);
        }
        finally
        {
            if (reading == request) { reading = null; Loading = false; UpdateTasks(); }
        }
    }

    Node ProjectTools() =>
        Button(Insight("Read networks & volumes", "读取网络和卷"), ReadProjectAssets)
            .Enabled(() => !Loading && Data?.Source != null).TestId("project-assets");

    Node ProjectSources() => Dynamic(() =>
    {
        if (Data?.Scan is not { } scan) return null;
        string State(string label, string? error) => $"{label} · {error ?? Insight("Read", "已读取")}";
        return Text($"{State(Words.Networks, scan.NetworkError)}   {State(Words.Volumes, scan.VolumeError)}")
            .Wrap().FontSize(12).Color(scan.NetworkError != null || scan.VolumeError != null ? ThemeColors.Caution : Muted)
            .Padding(16, 5).TestId("project-sources");
    });

    Node ContainerTools() => CheckBox(Insight("Group by Compose", "按 Compose 分组"),
        () => Data == null ? collapsedProjects != null : Data.Collapsed != null,
        value => GroupProjects(value ? [] : null)).Enabled(() => !Loading && Data != null).TestId("group-projects");

    Node ComposeBranch(ResourceRow row) => Canvas(ctx =>
    {
        var index = Array.IndexOf(Page, row);
        var more = index >= 0 && index + 1 < Page.Length && Page[index + 1].Container?.Project == row.Container!.Project;
        var mid = ctx.Size.Height / 2;
        var color = ctx.Resolve(Line);
        ctx.DrawLine(new(12, 0), new(12, more ? ctx.Size.Height : mid), color, 1);
        ctx.DrawLine(new(12, mid), new(22, mid), color, 1);
    }).Width(20).Height(() => Options.Compact ? 30 : 50);

    Node ProjectSummary(ResourceRow project) => Column(
        Text(Words.ComposeLabelsHint).Wrap().Color(Muted).FontSize(12).Padding(12, 4),
        ComposeEntry(project),
        Text(project.Members == null ? Insight("No containers observed", "未观察到容器") :
            $"{Words.RunningTotal} · {project.Cells[1]}   {AttentionLabel} · {project.Attention}")
            .Wrap().FontWeight(600).Padding(12, 6),
        Caption($"{Words.LabeledServices} · {project.Services}   {Words.Networks} · {project.Cells[4]}   {Words.Volumes} · {project.Cells[5]}")
            .Padding(12, 3), HRule(),
        new ProjectMembers(project, member => ShowMember(project, member),
            (section, name) => FilterResources(project, section, name)).Grow()).Grow();

    sealed partial class ProjectMembers(ResourceRow project, Action<ResourceRow> open,
        Action<Section, string> filterAsset) : Component
    {
        [State] internal partial int Start { get; set; }
        readonly ServiceMember[] entries = project.Entries!;
        readonly string[] networks = project.Assets?.Networks ?? [];
        readonly string[] volumes = project.Assets?.Volumes ?? [];
        int Count => entries.Length + networks.Length + volumes.Length;

        (Section Area, string Name) Asset(int index)
        {
            int i = index - entries.Length;
            return i < networks.Length ? (Section.Networks, networks[i]) : (Section.Volumes, volumes[i - networks.Length]);
        }

        void Open(int index)
        {
            if (index < entries.Length) open(entries[index].Row);
            else
            {
                var (area, name) = Asset(index);
                filterAsset(area, name);
            }
        }

        Node Entry(int index)
        {
            if (index >= entries.Length)
            {
                var (area, name) = Asset(index);
                var assetLabel = area == Section.Networks ? Words.Network : Words.Volume;
                return Row(Column(Caption(assetLabel), Title(name).ToolTip(name)).Grow(),
                    Glyph(I.ChevronRight20Regular, 14)).AlignItems(Align.Center).Gap(7);
            }
            var entry = entries[index];
            var row = entry.Row;
            var item = row.Container!;
            var state = Inventory.Unhealthy(item) ? Words.Unhealthy : EngineState(row.Cells[1]);
            var label = $"{item.Service ?? Insight("Unlabeled service", "无服务标签")}{Replica(item)}";
            var description = $"{row.Cells[0]} · {Known(item.Image)}";
            var tally = $"{Words.Running} {entry.Running}/{entry.Observed}";
            return Row(
                Column(Title(label).ToolTip(label), Caption(description).ToolTip(description)).Grow(),
                Column(Text(state).MaxLines(1).Color(Inventory.NeedsAttention(row) ? ThemeColors.Caution : Muted),
                    Caption(tally)), Glyph(I.ChevronRight20Regular, 14))
                .Gap(7).AlignItems(Align.Center);
        }

        protected override Node Build() => Column(
            ListView(() => Enumerable.Range(Start, Math.Min(Inventory.PageSize, Count - Start)), i => i, Entry)
                .ItemHeight(56).Selects(SelectionMode.None).OnItemInvoked(Open)
                .TypeAheadText(i => i < entries.Length ? entries[i].Row.Cells[0] : Asset(i).Name)
                .ItemContainer((i, node) => node.TestId(i < entries.Length ? "member" : "project-resource"))
                .AccessibleName(project.Id).Grow(),
            InventoryPager(project.Id, () => Count, () => Start, start => Start = start, "members-next"));
    }
}
