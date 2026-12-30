using Forehold.Application;
using Forehold.Runtime;
using Fuju;

namespace Forehold.Desktop;

internal enum Section { Containers, Projects, Images, Volumes, Networks, Pods, Overview }

internal enum InventoryFilter { All, Running, Stopped, Attention, Tagged, Untagged, Compose }

internal readonly record struct PortQuery(int Number, string? HostProtocol)
{
    public static PortQuery Parse(string query)
    {
        if (!query.StartsWith("host:", StringComparison.OrdinalIgnoreCase))
            return new(int.TryParse(query, out var number) ? number : 0, null);
        var parts = query[5..].Split('/', 2);
        var valid = ushort.TryParse(parts[0], System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out var host);
        return new(valid && parts is not [_, ""] ? host : 0, parts.Length == 2 ? parts[1] : "");
    }

    public bool Published(Binding port) => Number > 0 && (string.IsNullOrEmpty(HostProtocol)
        ? port.Host > 0 && Number >= port.Host && Number - port.Host < port.Count
        : port.HasHostPort(Number, HostProtocol));
}

internal sealed class ResourceRow(string id, string[] cells, string? subtitle = null, EngineRow? container = null,
    ResourceRow[]? members = null, long? bytes = null, string[]? tags = null, int running = 0, int services = 0)
{
    public string Id => id;
    public string[] Cells => cells;
    public string? Subtitle => subtitle;
    public EngineRow? Container => container;
    public ResourceRow[]? Members => members;
    public string[]? Tags => tags;
    public long? Bytes => bytes;
    public int Running => running;
    public int Services => services;

    public ServiceMember[]? Entries { get; init; }
    public ProjectAssets? Assets { get; init; }
    public int Attention { get; init; }
    public string? ComposeProject { get; init; }
    public string[] Digests { get; init; } = [];
    public ResourceRow[] RelatedContainers { get; init; } = [];

    public string DisplayName(string query)
    {
        if (tags is { Length: 0 }) return Words.Untagged;
        if (tags is { Length: > 1 } && !string.IsNullOrWhiteSpace(query))
        {
            query = query.Trim();
            foreach (var tag in tags)
                if (tag.Contains(query, StringComparison.OrdinalIgnoreCase)) return tag;
        }
        return cells[0];
    }

    public bool Includes(InventoryFilter filter) => filter switch
    {
        InventoryFilter.All => true,
        InventoryFilter.Running => Cells[1] is "running" or "Running",
        InventoryFilter.Stopped => Cells[1] is "created" or "Created" or "configured" or "Configured" or
            "exited" or "Exited" or "stopped" or "Stopped" or "dead" or "Dead",
        InventoryFilter.Attention => Attention > 0 || Cells[1] is "paused" or "Paused" or "removing" or
            "unknown" or "Unknown" or Inventory.Unknown || Container is { } item &&
            (item.State is "dead" or "restarting" || Inventory.Unhealthy(item)),
        InventoryFilter.Tagged => tags is { Length: > 0 },
        InventoryFilter.Untagged => tags is { Length: 0 },
        InventoryFilter.Compose => ComposeProject != null,
        _ => false
    };

    public bool Matches(string query, PortQuery port, bool matchLocalizedState, CancellationToken token)
    {
        if (members != null)
            foreach (var member in members)
            {
                token.ThrowIfCancellationRequested();
                if (member.Matches(query, port, matchLocalizedState, token)) return true;
            }
        if (port.HostProtocol != null)
        {
            if (container != null)
                foreach (var binding in container.Ports)
                    if (port.Published(binding)) return true;
            return false;
        }
        if (Assets != null)
        {
            foreach (var network in Assets.Networks)
                if (network.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
            foreach (var volume in Assets.Volumes)
                if (volume.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
        }
        if (query.Length == 0 || id.Contains(query, StringComparison.OrdinalIgnoreCase)
            || subtitle?.Contains(query, StringComparison.OrdinalIgnoreCase) == true) return true;
        foreach (var cell in cells)
            if (cell.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
        if (matchLocalizedState && Entries == null && EngineState(cells[1]).Contains(query, StringComparison.Ordinal)) return true;
        if (container != null)
        {
            if (container.ImageId?.Contains(query, StringComparison.OrdinalIgnoreCase) == true ||
                container.PodId?.Contains(query, StringComparison.OrdinalIgnoreCase) == true ||
                container.PodName?.Contains(query, StringComparison.OrdinalIgnoreCase) == true ||
                container.ManagedBy != ContainerManager.None && container.ManagedBy.ToString().Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
            if (container.OneOff == true && (query.Equals("one-off", StringComparison.OrdinalIgnoreCase) ||
                query.Equals("oneoff", StringComparison.OrdinalIgnoreCase) || Chinese && query == "一次性")) return true;
            foreach (var p in container.ExposedPorts)
                if (port.Number >= p.Target && port.Number - p.Target < p.Count) return true;
            foreach (var p in container.Ports)
                if (port.Published(p)
                    || (p.Target > 0 && port.Number >= p.Target && port.Number - p.Target < p.Count)
                    || p.Address?.Contains(query, StringComparison.OrdinalIgnoreCase) == true) return true;
            foreach (var name in container.Names)
                if (name.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
        }
        foreach (var digest in Digests)
            if (digest.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
        if (tags != null)
            foreach (var tag in tags)
                if (tag.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
        foreach (var related in RelatedContainers)
        {
            token.ThrowIfCancellationRequested();
            if (related.Id.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                related.Cells[0].Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
}

internal sealed record Totals(int Running, int Exited, int Projects, int Issues = 0);

internal sealed partial record Inventory(ResourceRow[] Rows, DateTime At, Totals? Totals = null, Inventory? Source = null)
{
    public const int Limit = 100_000;
    public const int PageSize = 4096;
    public const string Unknown = "—";

    public static string Size(double? bytes) => bytes switch
    {
        null or < 0 => Unknown,
        >= 1073741824 => $"{bytes / 1073741824:0.##} GiB",
        >= 1048576 => $"{bytes / 1048576:0.##} MiB",
        >= 1024 => $"{bytes / 1024:0.##} KiB",
        _ => $"{bytes} B"
    };

    static string Short(string id) => id[..Math.Min(id.Length, 12)];
    internal static string? ImageKey(string? id) => id?.StartsWith("sha256:", StringComparison.Ordinal) == true ? id[7..] : id;

    static string Range(long start, long count) => start <= 0 ? Unknown :
        count <= 1 ? $"{start}" : $"{start}–{start + count - 1}";

    internal static string Exposure(ExposedPort port) => $"{Range(port.Target, port.Count)}/{port.Protocol}";

    static ResourceRow ContainerRow(EngineRow row)
    {
        var id = row.Source.WorkloadId;
        if (row.Ports.Length + row.ExposedPorts.Length > 1024 || row.Names.Length > 1024)
            throw new InventoryTooLargeException();
        var name = row.Names.FirstOrDefault()?.TrimStart('/');
        var published = row.Ports.IsEmpty ? Unknown : string.Join("  ", row.Ports.Select(p =>
            $"{Range(p.Host, p.Count)} → {Range(p.Target, p.Count)}/{p.Protocol}"));
        var exposed = row.ExposedPorts.IsEmpty ? Unknown : string.Join("  ", row.ExposedPorts.Select(Exposure));
        return new(id, [string.IsNullOrEmpty(name) ? Short(id) : name, row.State ?? Unknown,
            published, exposed, row.Image ?? Unknown, row.Project ?? Unknown, row.Status ?? Unknown],
            row.Service ?? Short(id), row);
    }

    public static async Task<Inventory> Read(IEngineInventoryReads engine, Section section, Inventory? containers, CancellationToken token)
    {
        if (section == Section.Projects)
        {
            containers ??= await Read(engine, Section.Containers, null, token);
            return new(containers.index.Get(containers.Rows, token), containers.At, Source: containers);
        }

        // Only correlate exact IDs already observed in this session. Tags and
        // names can be reassigned and a missing link does not establish non-use.
        var links = new Dictionary<string, ResourceRow[]>(StringComparer.Ordinal);
        if (containers != null && section is Section.Images or Section.Pods)
        {
            foreach (var group in containers.Rows.GroupBy(r => section == Section.Images
                ? ImageKey(r.Container?.ImageId) : r.Container?.PodId, StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                if (!string.IsNullOrEmpty(group.Key)) links.Add(group.Key, group.ToArray());
            }
        }

        IEnumerable<ResourceRow> rows = section switch
        {
            Section.Containers or Section.Overview => (await engine.ListAsync(token)).Select(ContainerRow),
            Section.Images => (await engine.ImagesAsync(token)).Values.Select(i =>
                new ResourceRow(i.Id, [i.Tags.FirstOrDefault() ?? Words.Untagged, Size(i.Bytes), i.Id],
                    Short(ImageKey(i.Id)!), bytes: i.Bytes, tags: i.Tags.Length <= PageSize ? [.. i.Tags] : throw new InventoryTooLargeException())
                {
                    Digests = i.RepoDigests.Length <= PageSize ? [.. i.RepoDigests] : throw new InventoryTooLargeException(),
                    RelatedContainers = links.GetValueOrDefault(ImageKey(i.Id)!, [])
                }),
            Section.Networks => (await engine.NetworksAsync(token)).Values.Select(n =>
                new ResourceRow(n.Id, [n.Name ?? Unknown, n.Driver ?? Unknown, n.Project ?? Unknown, n.Id])
                    { ComposeProject = n.Project }),
            Section.Volumes => (await engine.VolumesAsync(token)).Values.Select(v =>
                new ResourceRow(v.Name, [v.Name, v.Driver ?? Unknown, v.Project ?? Unknown, v.Mountpoint ?? Unknown])
                    { ComposeProject = v.Project }),
            Section.Pods => (await engine.PodsAsync(token)).Values.Select(p =>
                new ResourceRow(p.Id, [p.Name ?? Unknown, p.Status ?? Unknown, p.InfraId ?? Unknown], Short(p.Id))
                {
                    RelatedContainers = links.GetValueOrDefault(p.Id, []),
                    Attention = p.Status is "degraded" or "Degraded" or "dead" or "Dead" or "Error" or "error" ? 1 : 0
                }),
            _ => throw new ArgumentOutOfRangeException(nameof(section))
        };
        var result = new List<ResourceRow>();
        long characters = 0;
        int runningCount = 0, exited = 0, issues = 0;
        HashSet<string> labels = new(StringComparer.Ordinal);
        void Budget(string? value)
        {
            if (value is { Length: > 8192 }) throw new InventoryTooLargeException();
            characters += value?.Length ?? 0;
        }
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            foreach (var cell in row.Cells) Budget(cell);
            Budget(row.Subtitle);
            if (row.Container is { } item)
            {
                Budget(item.ImageId);
                Budget(item.PodId);
                Budget(item.PodName);
                foreach (var name in item.Names) Budget(name);
                foreach (var binding in item.Ports) Budget(binding.Address);
                if (item.State is "dead" or "restarting" || Unhealthy(item)) issues++;
                if (item.State == "running") runningCount++;
                if (item.State == "exited") exited++;
                if (!string.IsNullOrWhiteSpace(item.Project)) labels.Add(item.Project);
            }
            foreach (var digest in row.Digests) Budget(digest);
            if (row.Tags != null)
                foreach (var tag in row.Tags) Budget(tag);
            if (result.Count == Limit || characters > 32_000_000) throw new InventoryTooLargeException();
            result.Add(row);
        }
        return new(result.ToArray(), DateTime.Now, section is Section.Containers or Section.Overview
            ? new Totals(runningCount, exited, labels.Count, issues) : null);
    }

    public (ResourceRow[] Rows, int Matches) Filter(string query, TableViewSort sort, Section section, InventoryFilter filter, CancellationToken token)
    {
        query = query.Trim();
        var port = section is Section.Containers or Section.Projects ? PortQuery.Parse(query) : default;
        if (query.Length == 0 && sort.Count == 0 && filter == InventoryFilter.All)
            return (Collapsed == null ? Rows : GroupedRows(Rows, false, token), Rows.Length);
        var matchLocalizedState = Chinese && section is Section.Containers or Section.Pods or Section.Projects;
        var result = new List<ResourceRow>();
        foreach (var item in Rows)
        {
            token.ThrowIfCancellationRequested();
            if (item.Includes(filter) && item.Matches(query, port, matchLocalizedState, token)) result.Add(item);
        }
        if (sort.Count > 0)
        {
            result.Sort((a, b) =>
            {
                token.ThrowIfCancellationRequested();
                for (var i = 0; i < sort.Count; i++)
                {
                    var col = sort[i].Column;
                    var order = (section, col) switch
                    {
                        (Section.Images, 1) => Nullable.Compare(a.Bytes, b.Bytes),
                        (Section.Projects, 1) => a.Running.CompareTo(b.Running),
                        (Section.Projects, 2) => a.Services.CompareTo(b.Services),
                        (Section.Projects, 3) => a.Attention.CompareTo(b.Attention),
                        (Section.Projects, 4) => Nullable.Compare(a.Assets?.Networks.Length, b.Assets?.Networks.Length),
                        (Section.Projects, 5) => Nullable.Compare(a.Assets?.Volumes.Length, b.Assets?.Volumes.Length),
                        _ => StringComparer.OrdinalIgnoreCase.Compare(a.Cells[col], b.Cells[col])
                    };
                    if (order != 0) return sort[i].Descending ? -order : order;
                }
                return StringComparer.Ordinal.Compare(a.Id, b.Id);
            });
        }
        return (Collapsed == null ? result.ToArray() : GroupedRows(result, sort.Count > 0, token), result.Count);
    }
}

internal sealed class InventoryTooLargeException : Exception;
