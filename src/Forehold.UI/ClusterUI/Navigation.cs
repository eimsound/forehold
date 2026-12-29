using Forehold.Desktop.Cluster;
using Group = Forehold.Desktop.Cluster.Section;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    internal sealed record NavEntry(string Label, VectorPath Icon, ResourceType? Type = null, Group? Header = null,
        string? Api = null, string? ApiVersion = null, int Depth = 0, string? Hint = null);
    sealed record RouteTarget(string Namespace, string Name, string Uid);
    sealed record Location(ResourceType? Type, string Scope, string Filter = "", int Start = 0,
        RouteTarget? Target = null, SummaryTab Tab = SummaryTab.Facts)
    {
        internal TableViewSort Order { get; init; } = TableViewSort.None;
    }
    readonly List<Location> routes = [new(null, "")];
    readonly HashSet<Group> collapsed = [Group.ApiGroups];
    [State] internal partial NavEntry[] SidebarRows { get; set; } = [];
    [State] internal partial ResourceView? View { get; set; }
    [State] internal partial bool Picking { get; set; }
    [State] internal partial string ScopeName { get; set; } = "";
    [State] internal partial ResourceType? PendingType { get; set; }
    [State] internal partial ResourceItem? KForward { get; set; }
    bool KBack => (Review != null && Browser == null) || Picking || CurrentItem != null || Discovering;

    void ResetNavigation()
    {
        Position = Last = 0;
        routes.Clear();
        routes.Add(new(null, ""));
        Picking = Discovering = false;
        View = null;
        PendingType = null;
        ScopeName = NamespaceDraft = "";
        SidebarRows = [];
        ResetOverview();
        nodeAccess = null;
        LastScale = null;
        ResetDiscovery();
        ResetTable();
        Forwards = [];
    }

    bool ClusterBack()
    {
        if (cluster != null && Browser == null) { Disconnect(); return true; }
        if (Picking) { Picking = false; PendingType = null; }
        else if (Discovering) Discovering = false;
        else if (CurrentItem is { } item)
        {
            ClearObject();
            if (item.Uid != "") KForward = KPage.FirstOrDefault(r => r.Namespace == item.Namespace &&
                r.Name == item.Name && r.Uid == item.Uid);
        }
        else return false;
        return true;
    }

    Location Here()
    {
        if (Loading || Filtering) return routes[Position] with { Filter = Query, Order = Sort };
        var id = CurrentItem is { Uid.Length: > 0 } item ? new RouteTarget(item.Namespace, item.Name, item.Uid) : null;
        return new(View?.Type, ScopeName, Query, Offset, id, SummarySection) { Order = Sort };
    }

    void Push(Location next)
    {
        routes[Position] = Here();
        routes.RemoveRange(Position + 1, routes.Count - Position - 1);
        routes.Add(next);
        if (routes.Count > 64) routes.RemoveAt(0);
        Position = Last = routes.Count - 1;
    }

    void ChooseRow(ResourceItem? item)
    {
        if (Loading || Filtering || CurrentItem == item) return;
        if (item is { Uid.Length: > 0 } && KPage.Contains(item))
            Push(Here() with { Target = new(item.Namespace, item.Name, item.Uid), Tab = SummaryTab.Facts });
        SelectObject(item);
    }

    void ClusterTravel(int delta)
    {
        if (Picking || Discovering || Browser == null)
        {
            if (delta < 0) ClusterBack();
            return;
        }
        if (delta > 0 && KForward is { } row)
        {
            if (Snapshot is { IsStale: false }) SelectObject(row);
            else { KForward = null; Error = Words.Reselect; }
            return;
        }
        if (delta < 0 && CurrentItem != null && (Position == 0 || routes[Position].Target == null))
        {
            ClusterBack();
            return;
        }
        var index = Position + delta;
        // Closing a detail or refreshing a list can leave its preceding list route identical.
        if (delta < 0 && index > 0 && CurrentItem == null && !Loading && !Filtering &&
            routes[Position].Target != null && routes[index] == Here()) index--;
        if (index >= 0 && index < routes.Count) Visit(routes[index], index);
    }

    void Go(ResourceType? type, string? scope = null) => Visit(new(type, scope ?? ScopeName));

    void Visit(Location destination, int? historyIndex = null)
    {
        if (!IsActiveWorkspace || Browser is not { } owner || !Live(owner) || Saving) return;
        var type = destination.Type;
        var scope = destination.Scope;
        Screen = Surface.Workspace;
        Discovering = false;
#if FOREHOLD_WEB

#endif
        if (type?.Namespaced == true && scope == "")
        {
            PendingType = type;
            Picking = true;
            return;
        }
        Picking = false;
        PendingType = null;
        ResourceView? next;
        try
        {
            if (scope == ScopeName && View is { } prior && (type == null || type.Gvr != prior.Type.Gvr))
                RememberList(owner, prior);
            // Park only a settled list. ResetTable below still retires every detail and review.
            if (type == null && (scope != ScopeName || Loading || Inspecting || View != null && Snapshot?.IsCurrent != true))
                owner.ClearSelection();
            next = type == null ? null : owner.Select(type, type.Namespaced ? scope : "");
        }
        catch { if (Live(owner)) Notice = Words.InvalidScope; return; }
        RevealType(type);
        if (historyIndex is int index)
        {
            routes[Position] = Here();
            Position = index;
        }
        else
        {
            if (View == next && ScopeName == scope && destination.Target == null && destination.Filter == "") return;
            Push(destination);
        }
        if (scope != ScopeName) ResetOverview();
        else LeaveOverview();
        ScopeName = scope;
        if (View == next && next != null && !Loading && !Filtering && Query == destination.Filter &&
            Sort.Equals(destination.Order) && Snapshot is { IsCurrent: true })
        {
            RestorePage(destination);
            return;
        }
        ResetTable();
        View = next;
        Query = destination.Filter;
        Sort = destination.Order;
        if (next != null) _ = ReadRows(false, destination);
    }

    static string ResourceName(ResourceType t) => t.Generation != null ? t.Kind : t.Kind switch
    {
        "Pod" => Words.NavPod,
        "Namespace" => Words.NavNamespace,
        "Node" => Words.NavNode,
        "Deployment" => Words.NavDeployment,
        "Job" => Words.NavJob,
        "CronJob" => Words.NavCronJob,
        "Service" => Words.NavService,
        "EndpointSlice" => Words.NavEndpointSlice,
        "Secret" => Words.NavSecret,
        "ConfigMap" => Words.NavConfigMap,
        "Ingress" => Words.NavIngress,
        "ReplicaSet" => Words.NavReplicaSet,
        "DaemonSet" => Words.NavDaemonSet,
        "StatefulSet" => Words.NavStatefulSet,
        "PodMetrics" => Words.NavPodMetrics,
        "NodeMetrics" => Words.NavNodeMetrics,
        "Event" => Words.Events,
        "HorizontalPodAutoscaler" => "HPA", "PersistentVolumeClaim" => "PVC",
        "CustomResourceDefinition" => "CRD", _ => t.Kind
    };

    static VectorPath ResourceIcon(ResourceType t) => t.Kind switch
    {
        "Node" => I.Server20Regular, "Namespace" => I.Folder20Regular, "Event" => I.Alert20Regular,
        "Pod" => I.BoxMultiple20Regular, "Deployment" => I.Rocket20Regular,
        "Secret" => I.LockClosed20Regular, "Service" => I.VirtualNetwork20Regular,
        "PersistentVolumeClaim" => I.HardDrive20Regular, "Job" => I.TaskListSquareLtr20Regular,
        "StatefulSet" => I.Database20Regular, "Ingress" => I.ArrowRouting20Regular,
        "EndpointSlice" => I.PlugConnected20Regular, "ConfigMap" => I.DocumentText20Regular,
        "DaemonSet" => I.BranchFork20Regular, "ReplicaSet" => I.Copy20Regular,
        "CronJob" => I.CalendarClock20Regular, _ => I.CubeMultiple20Regular
    };

    void BuildSidebar()
    {
        List<NavEntry> rows = [];
        foreach (var group in ResourceType.BuiltIns.GroupBy(t => t.Section))
        {
            var label = group.Key switch
            {
                Group.Cluster => Words.Cluster, Group.Workloads => Words.Workloads, Group.Network => Words.Network,
                Group.Configuration => Words.Configuration, Group.Storage => Words.Storage, Group.Metrics => Words.Metrics, _ => Words.CustomResources
            };
            var closed = collapsed.Contains(group.Key);
            rows.Add(new(label, closed ? I.ChevronRight20Regular : I.ChevronDown20Regular, Header: group.Key));
            if (closed) continue;
            if (group.Key == Group.Cluster) rows.Add(new(Words.Overview, I.Home20Regular));
            rows.AddRange(group.Select(t => new NavEntry(ResourceName(t), ResourceIcon(t), t)));
            if (group.Key == Group.ApiGroups) AddApiRows(rows);
        }
        SidebarRows = [.. rows];
    }

    Node SidebarItem(NavEntry entry)
    {
        if (entry.Api != null && entry.Type == null) return ApiBranch(entry);
        if (entry.Header is { } key)
            return Hit(Row(Glyph(entry.Icon, 13), Caption(entry.Label)).Gap(6).Padding(6, 0)
                .AlignItems(Align.Center).Height(32), () =>
                {
                    if (!collapsed.Remove(key)) collapsed.Add(key);
                    else if (key == Group.ApiGroups) _ = ExpandApi();
                    BuildSidebar();
                }).TestId($"section-{key}");
        var type = entry.Type;
        bool Active() => View?.Type.Gvr == type?.Gvr;
        return Hit(Row(Row().Width(3).Height(19).CornerRadius(2).Background(() => Active() ? Blue : ClearFill),
            Glyph(entry.Icon, 16), Text(entry.Label).Grow().MaxLines(1),
            Text(() => Active() && Snapshot?.Value is { } page ? page.Items.Length.ToString() : "").Color(Muted))
            .Height(32).Gap(8).Padding(start: entry.Depth * 12, end: 10).AlignItems(Align.Center).CornerRadius(5)
            .Background(() => Active() ? ThemeColors.HoverFill : ClearFill), () => Go(type))
            .ToolTip(entry.Hint ?? type?.Kind ?? entry.Label).TestId(entry.Api == null ? "nav-" + (type?.Kind ?? "overview")
                : $"nav-api-{type!.GroupVersion}/{type.Resource}");
    }

    Node ClusterSidebar() => Show(() => Discovering, DiscoveryPanel, () => Column(
        SidebarList(),
        HRule(), Hit(Row(Glyph(I.CubeMultiple20Regular), Title(Words.APIGroupsCRDs).Grow(), Glyph(I.ChevronRight20Regular, 14))
            .Height(38).Gap(8).Padding(8, 0).AlignItems(Align.Center), () => _ = ShowGroups()).TestId("api-groups"))
            .Padding(6, 0).Grow());

    CommandItem? ClusterCommands(List<CommandItem> items)
    {
        items.Add(new(Words.Overview, "Kubernetes", I.Home20Regular, () => Go(null)));
        items.Add(new(Words.APIGroupsCRDs, Words.DiscoverResources, I.CubeMultiple20Regular,
            () => { Screen = Surface.Workspace; _ = ShowGroups(); }));
        foreach (var t in ResourceType.BuiltIns)
            items.Add(new(ResourceName(t), $"{t.Kind} · {t.GroupVersion} · {t.Resource}", ResourceIcon(t), () => Go(t)));
        return View == null ? null : new(Words.FilterCurrentList, ResourceName(View.Type), I.Search20Regular, () =>
        {
            Screen = Surface.Workspace;
            Picking = false;
            Query = CommandQuery;
            _ = FilterRows();
        });
    }

    Node ClusterBody()
    {
        if (Picking) return ScopePanel();
        if (View is { } view) return ObjectList(view);
        return ClusterOverview();
    }
}
