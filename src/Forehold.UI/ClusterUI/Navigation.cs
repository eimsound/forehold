using Forehold.Connections;
using Forehold.Desktop.Cluster;
using Group = Forehold.Desktop.Cluster.Section;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    internal sealed record NavEntry(string Key, string Label, VectorPath Icon, ResourceType? Type = null,
        string? Hint = null, NavEntry[]? Children = null, Action? Load = null, Action? Invoke = null,
        Func<string>? Status = null, ApiOption? Option = null);
    NavigationViewNode? sidebar;
    sealed record RouteTarget(string Namespace, string Name, string Uid);
    sealed record Location(ResourceType? Type, string Scope, string Filter = "", int Start = 0,
        RouteTarget? Target = null, SummaryTab Tab = SummaryTab.Facts)
    {
        internal TableViewSort Order { get; init; } = TableViewSort.None;
        internal bool IssuesOnly { get; init; }
        internal string? Schema { get; init; }
    }
    readonly List<Location> routes = [new(null, "")];
    [State] private partial string KindQuery { get; set; } = "";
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
        KindQuery = "";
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
        else if (Discovering) CloseDiscovery();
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
        if (Loading || Filtering) return routes[Position] with { Filter = Query, Order = Sort, IssuesOnly = IssuesOnly, Schema = columnSchema };
        var id = CurrentItem is { Uid.Length: > 0 } item ? new RouteTarget(item.Namespace, item.Name, item.Uid) : null;
        return new(View?.Type, ScopeName, Query, Offset, id, SummarySection)
            { Order = Sort, IssuesOnly = IssuesOnly, Schema = columnSchema };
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
        LogsMaximized = false;
        Screen = Surface.Workspace;
        Discovering = false;
        if (type?.Namespaced == true && scope == "")
        {
            OpenNamespaces(type);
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
            IssuesOnly == destination.IssuesOnly && Sort.Equals(destination.Order) && Snapshot is { IsCurrent: true })
        {
            RememberPage();
            RestorePage(destination);
            return;
        }
        ResetTable();
        View = next;
        RememberPage();
        Query = destination.Filter;
        IssuesOnly = destination.IssuesOnly;
        Sort = destination.Order;
        if (next != null) _ = ReadRows(false, destination);
        else if (Review != null) _ = LoadOverview();
    }

    static string ResourceName(ResourceType t) => t.Gvr switch
    {
        ("", "v1", "namespaces") => Words.NavNamespace,
        ("", "v1", "nodes") => Words.NavNode,
        ("metrics.k8s.io", "v1beta1", "pods") => Words.NavPodMetrics,
        ("metrics.k8s.io", "v1beta1", "nodes") => Words.NavNodeMetrics,
        ("" or "events.k8s.io", "v1", "events") => Words.Events,
        _ => t.Kind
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

    static string ResourceKey(ResourceType? type) => type?.Generation == null
        ? $"nav-{type?.Kind ?? "overview"}" : $"nav-api-{type.GroupVersion}/{type.Resource}";

    static NavEntry ResourceEntry(ResourceType type) => new(ResourceKey(type),
        type.Generation == null ? ResourceName(type) : type.Kind, ResourceIcon(type), type, $"{type.GroupVersion}/{type.Resource}");

    void BuildSidebar()
    {
        var overview = new NavEntry("nav-overview", Words.Overview, I.Home20Regular);
        var query = KindQuery.Trim();
        if (query.Length > 0)
        {
            // Searching collapsed sections and the discovery cache never opens a branch.
            bool Match(string value) => value.Contains(query, StringComparison.OrdinalIgnoreCase);
            var types = ResourceType.BuiltIns.Concat(apiTypes.Values
                .Where(observation => observation.IsCurrent && observation.Value != null)
                .SelectMany(observation => observation.Value!));
            List<NavEntry> found = [];
            if (Match(Words.Overview)) found.Add(overview);
            foreach (var t in types.DistinctBy(t => t.Gvr))
                if (Match(ResourceName(t)) || Match(t.Kind) || Match(t.Resource) || Match(t.GroupVersion))
                    found.Add(ResourceEntry(t));
            SidebarRows = [.. found];
            return;
        }
        List<NavEntry> sections = [];
        foreach (var group in ResourceType.BuiltIns.GroupBy(t => t.Section))
        {
            var (label, icon) = group.Key switch
            {
                Group.Cluster => (Words.Cluster, I.Server20Regular),
                Group.Workloads => (Words.Workloads, I.Rocket20Regular),
                Group.Network => (Words.Network, I.VirtualNetwork20Regular),
                Group.Configuration => (Words.Configuration, I.DocumentText20Regular),
                Group.Storage => (Words.Storage, I.HardDrive20Regular),
                Group.Metrics => (Words.Metrics, I.Pulse20Regular),
                _ => (Words.CustomResources, I.CubeMultiple20Regular)
            };
            List<NavEntry> children = [];
            if (group.Key == Group.Cluster) children.Add(overview);
            children.AddRange(group.Select(ResourceEntry));
            if (group.Key == Group.ApiGroups) AddApiRows(children);
            sections.Add(new($"section-{group.Key}", label, icon, Children: [.. children],
                Load: group.Key == Group.ApiGroups ? DiscoveryRequest(null, null) : null));
        }
        SidebarRows = [.. sections];
    }

    internal static NavEntry? FindEntry(IEnumerable<NavEntry> rows, string key)
    {
        foreach (var row in rows)
        {
            if (row.Key == key) return row;
            if (row.Children != null && FindEntry(row.Children, key) is { } match) return match;
        }
        return null;
    }

    void SelectKind(ResourceType? type)
    {
        if (View?.Type.Gvr != type?.Gvr) Go(type);
        else if (KindQuery.Length > 0) RevealType(type);
        // Enter in the search field bypasses the item's native overlay dismissal.
        if (sidebar is { DisplayMode: not NavigationViewDisplayMode.Expanded } tree)
            tree.IsPaneOpen = false;
    }

    void FilterKinds(string query)
    {
        KindQuery = query;
        BuildSidebar();
        if (query.Trim().Length == 0) window.Post(RevealActive);
    }

    Node KindSearch() => Column(
        Row(TextField(() => KindQuery, FilterKinds).MaxLength(128)
                .Placeholder(LocalText("Find a resource type", "搜索资源类型"))
                .AccessibleName(LocalText("Find a resource type", "搜索资源类型"))
                .OnKeyDown(e =>
                {
                    if (e.Modifiers != KeyModifiers.None) return;
                    if (e.Key == Key.ArrowDown && SidebarRows.Length > 0)
                    {
                        e.Handled = window.MoveFocus();
                        return;
                    }
                    if (KindQuery.Length == 0) return;
                    if (e.Matches(new(Key.Escape))) FilterKinds("");
                    else if (e.Matches(new(Key.Enter)) && KindQuery.Trim().Length > 0 && SidebarRows.Length > 0)
                        SelectKind(SidebarRows[0].Type);
                    else return;
                    e.Handled = true;
                }).Grow().TestId("find-kind"),
            Show(() => KindQuery.Length > 0, () => ActionIcon(I.Dismiss20Regular, Words.ClearFilters,
                () => FilterKinds("")).TabStop(false).TestId("clear-kind"))).Gap(4).AlignItems(Align.Center),
        Show(() => SidebarRows.Length == 0, () => Caption(Words.NoMatchingResources).Padding(8, 4)));

    NavigationEntry SidebarItem(NavEntry entry)
    {
        var item = NavigationViewItem(label: entry.Label, icon: entry.Icon,
            badge: entry.Type == null ? null : Slot(() => Text(() =>
                View?.Type.Gvr == entry.Type.Gvr && Snapshot?.Value is { } page ? page.Items.Length.ToString() : "")
                .FontSize(12).Color(Muted)),
            isEnabled: entry.Option == null ? null : () => !DiscoverBusy);
        if (entry.Status != null)
            item.RowContent(() => Row(Glyph(entry.Icon, 14), Text(entry.Status).Grow().FontSize(12).MaxLines(1))
                .AlignItems(Align.Center).Gap(6).Foreground(Muted));
        if (entry.Option is { } option)
            item.RowContent(() => Column(Title(option.Name), Caption(option.Type is { } t
                ? $"{t.Resource} · {(t.Namespaced ? Words.Namespace : Words.Cluster)}" : option.Version))
                .Gap(2).Padding(0, 4));
        return item.ItemContainer(row =>
        {
            row.TestId(entry.Option == null ? entry.Key : $"api-{entry.Option.Name}");
            if (entry.Hint != null) row.ToolTip(entry.Hint);
            if (entry.Children != null && sidebar is { } tree) WatchExpansion(tree, entry.Key);
        });
    }

    Node ClusterNavigation(Profile profile, Func<Node> content)
    {
        var header = Row(Text(() => Name(Target ?? profile)).FontWeight(600).MaxLines(1).Grow().ToolTip(profile.Context!),
            ActionIcon(I.MoreHorizontal20Regular, Words.ManageConnection, () => EditCluster(Target ?? profile))
                .TestId("manage")).AlignItems(Align.Center);
        var discovery = new NavEntry("api-groups", Words.APIGroupsCRDs, I.CubeMultiple20Regular);
        IEnumerable<NavEntry> Items() => Browser == null ? [] : Discovering ? DiscoveryEntries() : SidebarRows;
        string? Selected() => Browser == null ? null : Discovering ? discovery.Key : ResourceKey(View?.Type);
        void Select(string key)
        {
            if (key == discovery.Key) { _ = ShowGroups(); return; }
            if (FindEntry(Items(), key) is not { Children: null } entry) return;
            if (entry.Invoke != null) entry.Invoke();
            else SelectKind(entry.Type);
        }
        var navigation = NavigationView<NavEntry, string>(Selected, Select, Items, static e => e.Key, SidebarItem, content,
                children: static entry => entry.Children, hasChildren: static entry => entry.Children != null,
                footerItems: () => Browser == null || Discovering ? [] : [discovery],
                paneHeader: header, autoSuggestBox: Show(() => Browser != null, () =>
                    Show(() => Discovering, () => PageEntrance(DiscoveryPanel()), KindSearch)),
                compactThreshold: 560, expandedThreshold: 860)
            .OpenPaneLength(248).PaneResizable(190, 400).DimContentInOverlay()
            .PaneAccessibleName(Words.ResourceNavigation).Background(Side).Grow().TestId("k-nav");
        header.Width(() => navigation.OpenPaneLength - 62);
        sidebar = navigation;
        foreach (var section in Enum.GetValues<Group>())
            if (section != Group.ApiGroups) navigation.SetItemExpanded($"section-{section}", true);
        window.Post(RevealActive);
        return navigation;
    }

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
        return PageEntrance(View is { } view ? ObjectList(view) : ClusterOverview());
    }
}
