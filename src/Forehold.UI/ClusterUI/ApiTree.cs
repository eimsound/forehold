using System.Collections.Immutable;
using Forehold.Desktop.Cluster;
using KState = Forehold.Clusters.State;
using Group = Forehold.Desktop.Cluster.Section;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    Observation<ImmutableList<ApiGroup>>? apiGroups;
    readonly Dictionary<(string, string), Observation<ImmutableList<ResourceType>>> apiTypes = [];
    readonly HashSet<(string?, string?)> expanding = [];
    readonly HashSet<(string?, string?)> failed = [];
    readonly HashSet<string> expandedApiKeys = [];

    void ResetTree()
    {
        apiGroups = null;
        apiTypes.Clear();
        expanding.Clear();
        failed.Clear();
        if (sidebar is { IsMounted: true } tree)
        {
            tree.SetItemExpanded("section-ApiGroups", false);
            foreach (var key in expandedApiKeys) tree.SetItemExpanded(key, false);
        }
        else sidebar = null;
        expandedApiKeys.Clear();
    }

    void WatchExpansion(NavigationViewNode tree, string key)
    {
        // Only an explicit reveal or a closed-to-open transition should request
        // an evicted version. Rebinding or scrolling must never cause another read.
        var wasOpen = tree.IsItemExpanded(key);
        Effect.Start(() =>
        {
            var open = tree.IsItemExpanded(key);
            if (open && !wasOpen)
            {
                if (key.StartsWith("group-") || key.StartsWith("version-")) expandedApiKeys.Add(key);
                // AppWindow.Post runs outside the component's scope. In an
                // embedded window an await started there can resume off the UI
                // thread and mutate the navigation tree during layout/disposal.
                var owner = Browser;
                uiContext.Post(_ =>
                {
                    if (IsMounted && Browser == owner && tree.IsMounted && tree.IsItemExpanded(key)
                        && IsActiveWorkspace && !Discovering)
                        FindEntry(SidebarRows, key)?.Load?.Invoke();
                }, null);
            }
            wasOpen = open;
        });
    }

    void RevealType(ResourceType? type)
    {
        if (KindQuery != "")
        {
            KindQuery = "";
            BuildSidebar();
        }
        window.Post(RevealActive);
    }

    bool Revealing(NavigationViewNode tree, ResourceType type) =>
        IsMounted && sidebar == tree && tree.IsMounted && View?.Type == type && !Discovering &&
        KindQuery.Trim().Length == 0 && tree.IsItemExpanded("section-ApiGroups") &&
        tree.IsItemExpanded($"group-{type.Group}") && tree.IsItemExpanded($"version-{type.Group}/{type.Version}");

    void RevealActive()
    {
        if (sidebar is not { IsMounted: true } tree || Discovering || Browser == null) return;
        var type = View?.Type;
        if (KindQuery.Trim().Length == 0)
        {
            if (type?.Generation != null)
            {
                var group = $"group-{type.Group}";
                var version = $"version-{type.Group}/{type.Version}";
                expandedApiKeys.Add(group);
                expandedApiKeys.Add(version);
                tree.SetItemExpanded("section-ApiGroups", true);
                tree.SetItemExpanded(group, true);
                tree.SetItemExpanded(version, true);
                // A collapsed ancestor may leave no mounted listener for either key.
                // Load only this route, even if its old sidebar entry is still cached.
                if (apiTypes.GetValueOrDefault((type.Group, type.Version))?.IsCurrent != true)
                {
                    uiContext.Post(_ =>
                    {
                        if (Revealing(tree, type))
                            DiscoveryRequest(type.Group, type.Version)?.Invoke();
                    }, null);
                    return;
                }
            }
            else tree.SetItemExpanded($"section-{type?.Section ?? Group.Cluster}", true);
        }
        tree.BringItemIntoView(ResourceKey(type));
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
        if (sidebar is { } tree && View?.Type is { Generation: not null } type &&
            (type.Group, type.Version) == (group, version))
            window.OnFrameTick(_ =>
            {
                // The virtualized pane needs a layout with the new children
                // before it can scroll to a previously unmounted resource.
                window.Post(() =>
                {
                    if (Revealing(tree, type)) tree.BringItemIntoView(ResourceKey(type));
                });
                return false;
            });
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

    Action? DiscoveryRequest(string? group, string? version)
    {
        if (group == null ? apiGroups?.IsCurrent == true :
            apiTypes.GetValueOrDefault((group, version!))?.IsCurrent == true) return null;
        return () => _ = ExpandApi(group, version);
    }

    void AddApiRows(List<NavEntry> rows)
    {
        rows.Add(Refresh(null, null, apiGroups));
        if (apiGroups?.Value == null) return;
        foreach (var g in apiGroups.Value)
        {
            var name = g.Group == "" ? "core" : g.Group;
            if (g.Versions.Length == 1)
            {
                var version = g.Versions[0];
                rows.Add(new($"group-{g.Group}", name, I.Folder20Regular, Hint: $"{name}/{version}",
                    Children: Resources(g.Group, version), Load: DiscoveryRequest(g.Group, version)));
            }
            else
            {
                rows.Add(new($"group-{g.Group}", name, I.Folder20Regular, Children: g.Versions.Select(v =>
                    new NavEntry($"version-{g.Group}/{v}", v, I.Folder20Regular,
                        Children: Resources(g.Group, v), Load: DiscoveryRequest(g.Group, v))).ToArray()));
            }
        }

        NavEntry[] Resources(string group, string version)
        {
            apiTypes.TryGetValue((group, version), out var result);
            var refresh = Refresh(group, version, result);
            return result is { Value: { } types, IsCurrent: true } ? [refresh, .. types.Select(ResourceEntry)] : [refresh];
        }

        NavEntry Refresh<T>(string? group, string? version, Observation<T>? observation) where T : class
        {
            var label = expanding.Contains((group, version)) ? Words.Discovering :
                failed.Contains((group, version)) ? Words.DiscoveryFailedStaleData :
                observation == null || !observation.IsCurrent ? Words.RefreshDiscovery :
                observation.State != KState.Ok ? Problem(observation.State) : Words.RefreshDiscovery;
            string Status()
            {
                _ = AgeVersion;
                return observation?.IsStale == true ? $"{Words.Stale} · {label}" : label;
            }
            return new(group == null ? "refresh-groups" : $"refresh-api-{group}/{version}", label, I.ArrowSync20Regular,
                Invoke: () => _ = ExpandApi(group, version, true), Status: Status);
        }
    }
}
