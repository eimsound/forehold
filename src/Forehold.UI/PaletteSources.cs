using Forehold.Connections;
using Forehold.Desktop.Cluster;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    internal IReadOnlyList<Shell> SearchPeers() => IsActiveWorkspace ? LiveWorkspaces : [];

    internal static string EndpointScope(ProfileTarget? target)
    {
#if FOREHOLD_WEB
        return Insight("Server engine · placement unknown", "服务器引擎 · 位置未知");
#else
        if (target is DiscoveredTarget d)
        {
            if (d.Provider != EngineProvider.Unknown)
                return Insight("VM / bridge hint", "虚拟机或桥接提示") + $" · {ProviderName(d.Provider)}";
            target = d.Resolve().Target;
        }
        return target switch
        {
            SocketTarget or PipeTarget => Insight("Local endpoint · host unknown", "本地端点 · 宿主未知"),
            TlsTarget or DockerSshTarget or PodmanSshTarget => Insight("Remote endpoint", "远程端点"),
            _ => Insight("Unknown scope", "范围未知")
        };
#endif
    }

    internal sealed record SearchSource(Shell Owner, SessionLease Lease, string Label,
        Section Area, Inventory? Data, ResourceView? View, Observation<ResourcePage>? Snapshot,
        string Scope, ForwardHandle[] Forwards)
    {
        internal NativeSnapshot? Native { get; init; }
        internal Observation<ResourceItem>? Detail { get; init; }
        internal bool SameCache(SearchSource other) => Owner == other.Owner && Lease == other.Lease &&
            Label == other.Label && Area == other.Area && ReferenceEquals(Data, other.Data) &&
            View == other.View && Snapshot == other.Snapshot && Detail == other.Detail &&
            Scope == other.Scope && Forwards == other.Forwards && Native == other.Native;

        // Filled before publishing the index. Keep the ordered handles for O(1)
        // page navigation even when the previous filter hid a match.
        internal ResourceItem[] Objects = [];

        // Only matching identities from the very same list may resolve a forward.
        readonly Dictionary<string, int> forwardRows = [];
        internal int? ForwardPosition(ForwardHandle f)
        {
            foreach (var identity in new[] { f.Target.Source, f.Target.Pod })
            {
                if (!forwardRows.TryGetValue(identity.Uid, out int index)) continue;
                var r = Objects[index];
                if (r.Name == identity.Name && r.Namespace == identity.Namespace && r.Type.Kind == identity.Kind)
                    return index;
            }
            return null;
        }

        internal IEnumerable<PaletteEntry> Entries(CancellationToken token)
        {
            for (int i = 0; i < Forwards.Length; i++)
            {
                var f = Forwards[i];
                if (f.Generation != Lease.Generation) continue;
                var t = f.Target;
#if FOREHOLD_WEB
                string where = Insight("Server loopback", "服务器回环");
#else
                string where = Insight("Local loopback", "本机回环");
#endif
                string title = Parts(t.Source.Kind + " " + t.Source.Namespace + "/" + t.Source.Name,
                    t.Pod != t.Source ? "Pod " + t.Pod.Name : null);
                yield return new(this, i, title,
                    Parts(Label, where, Insight("Forward record", "转发记录"), Publication(f.Address, f.LocalPort, t.Remote, "tcp")),
                    $"{title} {t.Source.Uid} {t.Pod.Uid} {f.Address}", Target: f.LocalPort, Other: t.Remote)
                    { Item = f };
            }
            if (Data is { } data)
            {
                var scope = EndpointScope(Lease.Profile.Target);
                string kind = Shell.Label(Area).Title;
                for (int i = 0; i < data.Rows.Length; i++)
                {
                    var r = data.Rows[i];
                    var c = r.Container;
                    string title = Parts(r.Cells[0], c?.Project, c?.Service);
                    string keys = $"{title} {r.Id} {c?.Image} {c?.PodName} {c?.PodId}";
                    if (c != null) keys += " " + string.Join(' ', c.Names);
                    if (r.Tags != null) keys += " " + string.Join(' ', r.Tags);
                    if (c == null || c.Ports.IsEmpty && c.ExposedPorts.IsEmpty)
                    {
                        yield return new(this, i, title, Parts(Label, kind, r.Id), keys) { Item = r };
                        continue;
                    }
                    foreach (var p in c.Ports)
                        yield return new(this, i, title, Parts(Label, Words.PublishedAt, Publication(p), scope),
                            $"{keys} {p.Address}", p) { Item = r };
                    foreach (var p in c.ExposedPorts)
                        yield return new(this, i, title, Parts(Label, ExposedLabel, Inventory.Exposure(p), scope),
                            keys, Target: p.Target, Count: p.Count) { Item = r };
                }
            }
            if (Snapshot?.Value is { } page) Objects = page.Items.ToArray();
            var detail = Detail?.Value;
            var uids = Forwards.SelectMany(f => new[] { f.Target.Source.Uid, f.Target.Pod.Uid }).ToHashSet();
            for (int i = detail == null ? 0 : -1; i < Objects.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var r = i < 0 ? detail! : Objects[i];
                if (!InScope(r) || i >= 0 && detail?.Uid == r.Uid) continue;
                if (i >= 0 && uids.Contains(r.Uid)) forwardRows[r.Uid] = i;
                foreach (var entry in ClusterEntries(r, i)) yield return entry;
            }
            if (Native != null)
                foreach (var t in Native.Tables)
                {
                    if (t.Kind == Sheet.Exited) continue;
                    for (int i = 0; i < t.Rows.Length; i++)
                    {
                        var r = t.Rows[i];
                        yield return new(this, i, Display(r.Name), Parts(Label, NativeLabel(t.Kind), Display(r.Subtitle), Display(r.Id)),
                            $"{r.Name} {r.Id} {r.Subtitle}") { Item = t };
                    }
                }
        }

        bool InScope(ResourceItem row) => row.Uid != "" && row.Name != "" && row.Type == View?.Type &&
            (row.Type.Namespaced ? View.Namespace == Scope && ValidScope(row.Namespace) &&
                (Scope == ResourceView.All || Scope == row.Namespace) : View.Namespace == "" && row.Namespace == "");

        IEnumerable<PaletteEntry> ClusterEntries(ResourceItem r, int i)
        {
            string title = $"{r.Type.Kind}  " + (r.Namespace == "" ? r.Name : $"{r.Namespace}/{r.Name}");
            string keys = $"{title} {r.Uid} {r.Service}";
            bool any = false;
            if (r.Type.Projection == Projection.Pod)
            {
                keys += " " + string.Join(' ', r.Data.Containers.Select(c => $"{c.Name} {c.RuntimeId}"));
                foreach (var c in r.Data.Containers)
                {
                    foreach (var p in c.HostPorts)
                    {
                        any = true;
                        yield return new(this, i, title, Parts(Label, Insight("Pod hostPort declaration", "Pod 主机端口声明"),
                            Publication(p.Address, p.Published, p.Target, p.Protocol), Known(r.Node), c.Name),
                            $"{keys} {p.Address}", Target: p.Published, Other: p.Target) { Item = r };
                    }
                }
            }
            if (r.Type.Projection is Projection.Service or Projection.EndpointSlice && r.Data.Network is { } net)
                foreach (var p in net.Ports)
                {
                    any = true;
                    string service = Parts(net.ClusterIp, p.Name, $"{(p.HasPort ? p.Port.ToString() : "?")}/{Known(p.Protocol)}",
                        p.Target, p.HasNodePort ? $"NodePort {p.NodePort}" : null);
                    yield return new(this, i, title, Parts(Label, service),
                        $"{keys} {service}", Target: p.Port, Other: p.NodePort) { Item = r };
                }
            if (!any && r.PortCount != 0)
                foreach (var p in r.Data.Ports)
                    yield return new(this, i, title, Parts(Label, $"{p}/{Words.Unknown}"), keys, Target: p) { Item = r };
            else if (!any)
                yield return new(this, i, title, Parts(Label, r.Type.GroupVersion, r.Uid), keys) { Item = r };
        }
    }

    internal IEnumerable<SearchSource> Sources(string label)
    {
        if (!IsMounted || ActivityLease is not { Lifetime.IsCancellationRequested: false } lease ||
            !SameConnection(Target, lease.Profile) || Browser?.RequiresApproval == true) yield break;
        SearchSource Source(Section area, Inventory? inventory) =>
            new(this, lease, label, area, inventory, null, null, "", []);
        if (Engine != null)
        {
            if (containers != null) yield return Source(Section.Containers, containers);
            if (Data != null && Area is not (Section.Overview or Section.Containers)) yield return Source(Area, Data);
        }
        if (Browser != null)
        {
            var snapshot = Snapshot is { IsStale: false } && View is { IsCurrent: true } ? Snapshot : null;
            var detail = DetailResult is { IsStale: false } && DetailResult.Value == CurrentItem ? DetailResult : null;
            yield return new(this, lease, label, default, null, View, snapshot, ScopeName, Forwards) { Detail = detail };
        }
        if (NativeConnected) yield return Source(default, null) with { Native = NativeData };
    }

    bool CanOpenResult => IsMounted && !Saving && !Loading && !Dispatching && !EngineSubmitting &&
        ActiveWrite is not { IsDismissed: false } && Screen is Surface.Workspace or Surface.Commands;

    internal bool CurrentResult(PaletteEntry hit, IReadOnlyList<Shell> peers)
    {
        var source = hit.Destination;
        var owner = source.Owner;
        if (!peers.Contains(owner) || !owner.IsMounted || source.Lease != owner.ActivityLease ||
            source.Lease.Lifetime.IsCancellationRequested || !SameConnection(source.Lease.Profile, owner.Target) ||
            owner.Browser?.RequiresApproval == true) return false;
        int i = hit.Position;
        return hit.Item switch
        {
            ResourceRow r => owner.slot?.Current == source.Lease &&
                (r.Container == null || r.Container.Source.Generation == source.Lease.Generation) &&
                ReferenceEquals(source.Data, source.Area == Section.Containers ? owner.containers : owner.Data) &&
                source.Data?.Rows[i] == r && (source.Area == Section.Containers || owner.Area == source.Area),
            ResourceItem r when i < 0 => owner.CurrentItem == r && source.View == owner.View &&
                source.Scope == owner.ScopeName && source.Detail == owner.DetailResult &&
                source.Detail is { IsStale: false } && source.Detail.Value == r,
            ResourceItem r => source.Snapshot == owner.Snapshot && source.Snapshot is { IsStale: false } &&
                source.View == owner.View && source.Scope == owner.ScopeName && source.Objects[i] == r &&
                r.Uid.Length != 0 && source.Snapshot.Value?.Items[i] == r,
            ForwardHandle f => owner.Forwards.Contains(f) && f.Generation == source.Lease.Generation &&
                (source.ForwardPosition(f) == null || source.View == owner.View && source.Scope == owner.ScopeName &&
                    source.Snapshot == owner.Snapshot && source.Snapshot is { IsStale: false }),
            NativeTable => owner.NativeConnected && owner.NativeData == source.Native,
            _ => false
        };
    }

    internal bool OpenResult(PaletteEntry hit, IReadOnlyList<Shell> peers, Func<Shell, bool> activate)
    {
        var source = hit.Destination;
        var owner = source.Owner;
        if (!CanOpenResult || !owner.CanOpenResult || !CurrentResult(hit, peers) ||
            !activate(owner) || !CurrentResult(hit, peers)) return false;
        Screen = owner.Screen = Surface.Workspace;
        owner.LogsMaximized = false;
        owner.OpenCached(source, hit);
        return true;
    }

    static int PageStart(int index) => index / Inventory.PageSize * Inventory.PageSize;

    void OpenCached(SearchSource source, PaletteEntry hit)
    {
        if (hit.Item is ResourceRow row)
        {
            if (Area != source.Area)
            {
                Navigate(source.Area, member: row); // only the retained container inventory
                return;
            }
            if (Filtering || !Page.Contains(row))
            {
                FilterBy = InventoryFilter.All;
                Query = "";
                Sort = TableViewSort.None;
                // Project expands the member's Compose group and locates its new page.
                _ = Project(member: row);
                return;
            }
            CloseDetail();
            Select(row);
        }
        if (hit.Item is ForwardHandle forward && source.ForwardPosition(forward) is int index)
            hit = hit with { Position = index, Item = source.Objects[index] };
        if (hit.Item is ResourceItem item)
        {
            Picking = Discovering = false;
            PendingType = null;
            if (hit.Position < 0)
            {
                SwitchPanel(ObjectTab.Summary);
                return;
            }
            var visible = !Filtering && KPage.Contains(item);
            var destination = new Location(View!.Type, ScopeName, visible ? Query : "",
                visible ? Offset : PageStart(hit.Position), new(item.Namespace, item.Name, item.Uid))
                { Order = visible ? Sort : TableViewSort.None, IssuesOnly = visible && IssuesOnly, Schema = columnSchema };
            if (Here() != destination) Push(destination);
            if (!visible)
            {
                Cancel(ref filtering);
                Filtering = false;
                Query = "";
                IssuesOnly = false;
                Sort = TableViewSort.None;
                matches = source.Objects;
                Count = matches.Length;
                KSetPage(destination.Start);
            }
            ClearObject();
            CurrentItem = item;
            KSelection = new HashSet<ResourceItem> { item };
        }
        if (hit.Item is NativeTable table)
        {
            if (nativeList is { IsMounted: true } list) list.ShowResult(table, hit.Position);
            else pendingNative = (table, hit.Position);
        }
    }

    NativeBrowser? nativeList;
    (NativeTable Table, int Position)? pendingNative;

    sealed partial class NativeBrowser
    {
        internal void ShowResult(NativeTable table, int position)
        {
            SelectSheet(table);
            SetRows(PageStart(position));
            Selection = table.Rows[position];
        }
    }
}
