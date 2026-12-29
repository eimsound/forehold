using System.Collections.Immutable;
using Forehold.Application;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    static string AttentionLabel => Insight("Needs attention", "需要关注");
    static string ExposedLabel => Insight("Exposed only", "仅容器内");
    static string OneOffLabel => Insight("One-off", "一次性");
    static string Replica(EngineRow item) => item.OneOff switch
    {
        true => OneOffLabel,
        false => $"#{item.Ordinal?.ToString() ?? Inventory.Unknown}",
        _ => $"#{item.Ordinal?.ToString() ?? Inventory.Unknown} · {OneOffLabel}?"
    };

    static string Management(EngineRow item) =>
        item.ManagedBy == ContainerManager.None ? Words.Unknown :
        item.ManagedBy.ToString().Replace("Systemd", "systemd").Replace("Cluster", Insight("Cluster", "集群"));

    static string ContainerLabel(ResourceRow row)
    {
        var item = row.Container!;
        var label = item.Service == null ? row.Subtitle : $"{item.Service} · {Replica(item)}";
        if (item.ManagedBy != ContainerManager.None) label += $" · {Management(item)}";
        if (item.PodName != null) label += $" · {item.PodName}";
        return label ?? "";
    }

    void GroupProjects(ImmutableHashSet<string>? collapsed)
    {
        if (Area != Section.Containers || containers == null || Loading) return;
        Data = collapsed == null ? containers : containers with { Collapsed = collapsed };
        _ = Project();
    }

    Node GroupCell(ResourceRow project, int col)
    {
        if (col == 1) return Column(Text($"{Words.Running} · {project.Cells[1]}").MaxLines(1)
                .Color(project.Attention > 0 ? ThemeColors.Caution : Muted),
            Show(() => !Options.Compact && project.Attention > 0,
                () => Caption($"{Insight("Attention", "需关注")} · {project.Attention}")));
        if (col != 0) return Text("");
        return Row(Dynamic(() =>
            {
                var collapsed = Data?.Collapsed ?? [];
                var closed = collapsed.Contains(project.Id);
                return ActionIcon(closed ? I.ChevronRight20Regular : I.ChevronDown20Regular,
                    closed ? Insight("Expand project", "展开项目") : Words.Collapse,
                    () => GroupProjects(closed ? collapsed.Remove(project.Id) : collapsed.Add(project.Id)))
                    .TestId("toggle-project");
            }),
            Column(Title(project.Id).ToolTip(project.Id).TestId("project-heading"),
                Show(() => !Options.Compact, () => Caption($"{Words.LabeledServices} · {project.Services}"))).Grow())
            .AlignItems(Align.Center).Gap(5);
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

    Node ProjectTools() => Column(
        Row(Text(Words.ComposeLabelsHint).Wrap().FontSize(12).Color(Muted).Grow(),
            Show(() => ComposeSupport?.Import == true, () => Button(ImportTitle, ImportCompose)
                .Enabled(() => !Loading && !Saving).TestId("compose-import")),
            Button(Insight("Read networks & volumes", "读取网络和卷"), ReadProjectAssets)
                .Enabled(() => !Loading && Data?.Source != null).TestId("project-assets"))
            .AlignItems(Align.Center).Gap(8),
        Dynamic(() =>
        {
            if (Data?.Scan is not { } scan) return null;
            string State(string label, string? error) => $"{label} · {error ?? Insight("Read", "已读取")}";
            return Text($"{State(Words.Networks, scan.NetworkError)}   {State(Words.Volumes, scan.VolumeError)}")
                .Wrap().FontSize(12).Color(scan.NetworkError != null || scan.VolumeError != null ? ThemeColors.Caution : Muted)
                .TestId("project-sources");
        })).Padding(12, 5).Gap(4);

    Node ContainerTools() => Row(
        CheckBox(Insight("Group by project", "按项目分组"), () => Data?.Collapsed != null,
            value => GroupProjects(value ? [] : null)).Enabled(() => !Loading && Data != null).TestId("group-projects"),
        Text(Insight("Published only · host:8080 or host:53/udp", "仅查发布端口 · host:8080 或 host:53/udp"))
            .FontSize(12).Color(Muted).Wrap().Grow())
        .Gap(14).AlignItems(Align.Center).Padding(12, 3);

    Node ProjectSummary(ResourceRow project) => Column(
        Text(Words.ComposeLabelsHint).Wrap().Color(Muted).FontSize(12).Padding(12, 4),
        ComposeEntry(project),
        Text(project.Members == null ? Insight("No containers observed", "未观察到容器") :
            $"{Words.RunningTotal} · {project.Cells[1]}   {AttentionLabel} · {project.Attention}")
            .Wrap().FontWeight(600).Padding(12, 6),
        Caption($"{Words.LabeledServices} · {project.Services}   {Words.Networks} · {project.Cells[4]}   {Words.Volumes} · {project.Cells[5]}")
            .Padding(12, 3), HRule(),
        new ProjectMembers(project, member =>
        {
            if (Selected != project || containers == null || Engine is not { } engine ||
                engine.Lease.Lifetime.IsCancellationRequested || Saving) return;
            Navigate(Section.Containers);
            Data = containers;
            Running = false;
            Query = member.Id;
            _ = Project(member: member);
        }).Grow()).Grow();

    sealed partial class ProjectMembers(ResourceRow project, Action<ResourceRow> open) : Component
    {
        [State] internal partial int Start { get; set; }
        readonly ServiceMember[] entries = project.Entries!;
        readonly string[] networks = project.Assets?.Networks ?? [];
        readonly string[] volumes = project.Assets?.Volumes ?? [];
        int Count => entries.Length + networks.Length + volumes.Length;

        Node Entry(int index)
        {
            if (index >= entries.Length)
            {
                int i = index - entries.Length;
                var network = i < networks.Length;
                var name = network ? networks[i] : volumes[i - networks.Length];
                return Column(Caption(network ? Words.Network : Words.Volume), Title(name).ToolTip(name))
                    .Padding(12, 6).Height(54).TestId("project-resource");
            }
            var entry = entries[index];
            var row = entry.Row;
            var item = row.Container!;
            var state = Inventory.Unhealthy(item) ? Words.Unhealthy : EngineState(row.Cells[1]);
            var label = $"{item.Service ?? Insight("Unlabeled service", "无服务标签")} · {Replica(item)}";
            var description = $"{row.Cells[0]} · {Known(item.Image)}";
            var tally = $"{Words.Running} {entry.Running}/{entry.Observed}";
            return Hit(Row(
                Column(Title(label).ToolTip(label), Caption(description).ToolTip(description)).Grow(),
                Column(Text(state).MaxLines(1).Color(Inventory.NeedsAttention(row) ? ThemeColors.Caution : Muted),
                    Caption(tally)), Glyph(I.ChevronRight20Regular, 14))
                .Gap(7).Padding(12, 0).Height(54).AlignItems(Align.Center), () => open(row))
                .AccessibleName($"{label} · {description} · {state}").TestId("member");
        }

        protected override Node Build() => Column(
            List(() => Enumerable.Range(Start, Math.Min(Inventory.PageSize, Count - Start)), i => i, Entry)
                .ItemExtent(54).Grow(),
            Show(() => Count > Inventory.PageSize, () => Row(
                Text(() => $"{Start + 1} – {Math.Min(Start + Inventory.PageSize, Count)} / {Count}").Grow(),
                ActionIcon(I.ChevronLeft20Regular, Words.PreviousPage, () => Start -= Inventory.PageSize).Enabled(() => Start > 0),
                ActionIcon(I.ChevronRight20Regular, Words.NextPage, () => Start += Inventory.PageSize)
                    .Enabled(() => Start + Inventory.PageSize < Count).TestId("members-next"))
                .AlignItems(Align.Center).Padding(10, 0)));
    }
}
