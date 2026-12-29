using System.Collections.Immutable;
using Forehold.Desktop.Cluster;
using KState = Forehold.Clusters.State;
using Group = Forehold.Desktop.Cluster.Section;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    Observation<ImmutableList<ApiGroup>>? apiGroups;
    readonly Dictionary<(string, string), Observation<ImmutableList<ResourceType>>> apiTypes = [];
    readonly HashSet<(string, string?)> expanded = [];
    readonly HashSet<(string?, string?)> expanding = [];
    readonly HashSet<(string?, string?)> failed = [];
    ListNode<NavEntry, NavEntry>? sidebar;

    void ResetTree()
    {
        apiGroups = null;
        apiTypes.Clear();
        expanded.Clear();
        expanding.Clear();
        failed.Clear();
        collapsed.Add(Group.ApiGroups);
        sidebar = null;
    }

    Node SidebarList()
    {
        sidebar = List(() => SidebarRows, entry => entry, SidebarItem).ItemExtent(32).Grow().TestId("k-nav");
        window.Post(RevealActive);
        return sidebar;
    }

    void RevealType(ResourceType? type)
    {
        collapsed.Remove(type?.Section ?? Group.Cluster);
        if (type?.Section == Group.ApiGroups && type.Generation != null)
        {
            expanded.Add((type.Group, null));
            expanded.Add((type.Group, type.Version));
        }
        BuildSidebar();
        window.Post(RevealActive);
    }

    void RevealActive()
    {
        if (sidebar is not { IsMounted: true } list || View == null) return;
        // The manual picker may still be swapping out the old list when this runs.
        var entry = SidebarRows.FirstOrDefault(e => e.Type?.Gvr == View.Type.Gvr);
        if (entry != null && list.IndexOf(entry) >= 0) list.ScrollToItem(entry, ScrollAlignment.Nearest);
    }

    void RememberGroups(Observation<ImmutableList<ApiGroup>> result)
    {
        apiGroups = result;
        failed.Remove((null, null));
        BuildSidebar();
    }

    void RememberTypes(string group, string version, Observation<ImmutableList<ResourceType>> result)
    {
        foreach (var key in apiTypes.Where(p => !p.Value.IsCurrent).Select(p => p.Key).ToArray())
            apiTypes.Remove(key);
        apiTypes[(group, version)] = result;
        failed.Remove((group, version));
        BuildSidebar();
    }

    async Task ExpandApi(string? group = null, string? version = null, bool refresh = false)
    {
        if (Browser is not { } owner || !Live(owner) || !expanding.Add((group, version))) return;
        BuildSidebar();
        try
        {
            if (group == null)
            {
                var groups = await owner.GroupsAsync(refresh);
                if (!Live(owner) || !groups.IsCurrent) return;
                RememberGroups(groups);
                _ = Expire(groups);
            }
            else
            {
                var types = await owner.DiscoverAsync(group, version!, refresh);
                if (!Live(owner) || !types.IsCurrent) return;
                RememberTypes(group, version!, types);
                _ = Expire(types);
            }
        }
        catch { if (Live(owner)) failed.Add((group, version)); }
        finally
        {
            if (Browser == owner)
            {
                expanding.Remove((group, version));
                BuildSidebar();
                UpdateTasks();
            }
        }
    }

    void AddApiRows(List<NavEntry> rows)
    {
        Status(null, null, apiGroups);
        if (apiGroups?.Value == null) return;
        foreach (var g in apiGroups.Value)
        {
            var name = g.Group == "" ? "core" : g.Group;
            var single = g.Versions.Length == 1;
            var open = expanded.Contains((g.Group, null));
            rows.Add(new(name, Chevron(open), Api: g.Group, Depth: 1, Hint: single ? g.Versions[0] : null));
            if (!open) continue;
            foreach (var v in g.Versions)
            {
                if (!single)
                {
                    var show = expanded.Contains((g.Group, v));
                    rows.Add(new(v, Chevron(show), Api: g.Group, ApiVersion: v, Depth: 2));
                    if (!show) continue;
                }
                apiTypes.TryGetValue((g.Group, v), out var result);
                Status(g.Group, v, result);
                if (result?.Value == null || !result.IsCurrent) continue;
                foreach (var t in result.Value)
                    rows.Add(new(t.Kind, ResourceIcon(t), t, Api: g.Group, ApiVersion: v,
                        Depth: single ? 2 : 3, Hint: $"{t.GroupVersion}/{t.Resource}"));
            }
        }

        static VectorPath Chevron(bool open) => open ? I.ChevronDown20Regular : I.ChevronRight20Regular;

        void Status<T>(string? group, string? version, Observation<T>? observation) where T : class
        {
            var label = expanding.Contains((group, version)) ? Words.Discovering :
                failed.Contains((group, version)) ? Words.DiscoveryFailedStaleData :
                observation == null || !observation.IsCurrent ? Words.RefreshDiscovery :
                observation.State != KState.Ok ? Problem(observation.State) : Words.RefreshDiscovery;
            rows.Add(new(label, I.ArrowSync20Regular, Api: group ?? "", ApiVersion: version, Depth: -1));
        }
    }

    Node ApiBranch(NavEntry entry)
    {
        var group = entry.Api!;
        var version = entry.ApiVersion;
        if (entry.Depth == -1)
        {
            var root = version == null;
            string Status()
            {
                _ = AgeVersion;
                var data = root ? apiGroups?.IsStale : apiTypes.GetValueOrDefault((group, version!))?.IsStale;
                return data == true ? $"{Words.Stale} · {entry.Label}" : entry.Label;
            }
            return Hit(Row(Glyph(entry.Icon, 13), Text(Status).FontSize(11).MaxLines(1).Grow())
                .Height(32).AlignItems(Align.Center).Gap(5).Padding(root ? 8 : 24, 0).Foreground(Muted),
                () => _ = ExpandApi(root ? null : group, version, true)).ToolTip(entry.Label)
                .TestId(root ? "refresh-groups" : $"refresh-api-{group}/{version}");
        }
        return Hit(Row(Glyph(entry.Icon, 13), Text(entry.Label).MaxLines(1).Grow(), Caption(entry.Hint ?? ""))
            .Height(32).Gap(5).Padding(entry.Depth * 10, 0).AlignItems(Align.Center), () =>
            {
                if (!expanded.Remove((group, version)))
                {
                    expanded.Add((group, version));
                    if ((version ?? entry.Hint) is { } v) _ = ExpandApi(group, v);
                }
                BuildSidebar();
            }).ToolTip(entry.Label).TestId(version == null ? $"group-{group}" : $"version-{group}/{version}");
    }
}
