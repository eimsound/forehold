using System.Collections.Immutable;
using Forehold.Application;
using Forehold.Runtime;

namespace Forehold.Desktop;

internal sealed record ProjectAssets(string[] Networks, string[] Volumes);
internal sealed record ProjectScan(string? NetworkError, string? VolumeError);
internal readonly record struct ServiceMember(ResourceRow Row, int Running, int Observed);

internal sealed partial record Inventory
{
    public ImmutableHashSet<string>? Collapsed { get; init; }
    public ProjectScan? Scan { get; init; }

    // Shared by the immutable filter/collapse snapshots of one container inventory.
    sealed class ProjectIndex
    {
        ResourceRow[]? projects;

        public ResourceRow[] Get(ResourceRow[] rows, CancellationToken token)
        {
            if (Volatile.Read(ref projects) is { } cached) return cached;
            var result = rows.Where(r => r.Container?.Project != null)
                .GroupBy(r => r.Container!.Project!, StringComparer.Ordinal)
                .Select(group => ProjectRow(group.Key, group, token))
                .OrderByDescending(r => r.Attention > 0).ThenBy(r => r.Id, StringComparer.Ordinal).ToArray();
            token.ThrowIfCancellationRequested();
            return Interlocked.CompareExchange(ref projects, result, null) ?? result;
        }
    }

    readonly ProjectIndex index = new();

    public static bool Unhealthy(EngineRow item) =>
        item.Status?.Contains("(unhealthy)", StringComparison.OrdinalIgnoreCase) == true;

    public static bool NeedsAttention(ResourceRow row) =>
        row.Container!.State != "running" || Unhealthy(row.Container);

    static ResourceRow ProjectRow(string name, IEnumerable<ResourceRow> rows, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var services = rows.GroupBy(r => r.Container!.Service, StringComparer.Ordinal)
            .OrderByDescending(g => g.Any(NeedsAttention))
            .ThenBy(g => g.Key, StringComparer.Ordinal);
        var entries = new List<ServiceMember>();
        int count = 0;
        foreach (var service in services)
        {
            if (service.Key != null) count++;
            // A missing one-off label must not imply a regular replica.
            foreach (var kind in service.GroupBy(r => r.Container!.OneOff)
                .OrderByDescending(g => g.Any(NeedsAttention)).ThenBy(g => g.Key))
            {
                var running = kind.Count(r => r.Container!.State == "running");
                foreach (var member in kind.OrderByDescending(NeedsAttention)
                    .ThenBy(r => r.Container!.Ordinal ?? int.MaxValue).ThenBy(r => r.Id, StringComparer.Ordinal))
                {
                    token.ThrowIfCancellationRequested();
                    entries.Add(new(member, running, kind.Count()));
                }
            }
        }
        var members = entries.Select(e => e.Row).ToArray();
        var totalRunning = members.Count(m => m.Container!.State == "running");
        var attention = members.Count(NeedsAttention);
        return new(name, [name, $"{totalRunning} / {members.Length}", $"{count}", $"{attention}",
            Unknown, Unknown], members: members, running: totalRunning, services: count)
        {
            Entries = entries.ToArray(), Attention = attention
        };
    }

    ResourceRow[] GroupedRows(IEnumerable<ResourceRow> matches, bool sorted, CancellationToken token)
    {
        var projects = index.Get(Rows, token);
        // Without a user sort the index already has service/replica order. Avoid a
        // second lookup and one hash set per project on the common unfiltered path.
        var visible = sorted ? matches.ToLookup(r => r.Container!.Project, StringComparer.Ordinal) : null;
        var subset = !sorted && matches != Rows ? matches.ToHashSet() : null;
        var output = new List<ResourceRow>();
        foreach (var project in projects)
        {
            token.ThrowIfCancellationRequested();
            var members = project.Members!;
            if (visible != null && !visible.Contains(project.Id) ||
                subset != null && !members.Any(subset.Contains)) continue;
            output.Add(project);
            if (Collapsed!.Contains(project.Id)) continue;
            if (visible != null) output.AddRange(visible[project.Id]);
            else if (subset == null) output.AddRange(members);
            else output.AddRange(members.Where(subset.Contains));
        }
        output.AddRange(matches.Where(r => r.Container!.Project == null));
        return output.ToArray();
    }

    // Only called by the explicit Projects command. Keep each source's failure independent.
    public async Task<Inventory> IncludeAssets(IEngineInventoryReads engine, Func<Exception, string> describe, CancellationToken token)
    {
        var source = Source!;
        async Task<(ILookup<string, string> Names, string? Error)> ReadLabels(
            Func<Task<IEnumerable<(string? Project, string Name)>>> read)
        {
            try
            {
                token.ThrowIfCancellationRequested();
                var rows = await read();
                long chars = 0;
                int count = 0;
                var result = rows.Where(r =>
                {
                    token.ThrowIfCancellationRequested();
                    if (++count > Limit || r.Name.Length > 8192 ||
                        (chars += r.Name.Length + (r.Project?.Length ?? 0)) > 32_000_000)
                        throw new InventoryTooLargeException();
                    return ComposeLabels.Name(r.Project) != null;
                }).ToLookup(r => r.Project!, r => r.Name, StringComparer.Ordinal);
                return (result, null);
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                return (Enumerable.Empty<string>().ToLookup(s => s), describe(e));
            }
        }
        var networks = await ReadLabels(async () => (await engine.NetworksAsync(token)).Values
            .Select(n => (n.Project, n.Name ?? n.Id)));
        var volumes = await ReadLabels(async () => (await engine.VolumesAsync(token)).Values
            .Select(v => (v.Project, v.Name)));
        var projects = source.index.Get(source.Rows, token).ToDictionary(r => r.Id, StringComparer.Ordinal);
        var names = projects.Keys.Concat(networks.Names.Select(g => g.Key)).Concat(volumes.Names.Select(g => g.Key))
            .Distinct(StringComparer.Ordinal);
        var result = new List<ResourceRow>();
        foreach (var name in names)
        {
            token.ThrowIfCancellationRequested();
            if (result.Count == Limit) throw new InventoryTooLargeException();
            var assets = new ProjectAssets(networks.Names[name].Order(StringComparer.Ordinal).ToArray(),
                volumes.Names[name].Order(StringComparer.Ordinal).ToArray());
            var existing = projects.GetValueOrDefault(name);
            var cells = existing == null ? [name, "0 / 0", "0", "0", Unknown, Unknown] : existing.Cells.ToArray();
            if (networks.Error == null) cells[4] = assets.Networks.Length.ToString();
            if (volumes.Error == null) cells[5] = assets.Volumes.Length.ToString();
            result.Add(new(name, cells, members: existing?.Members, running: existing?.Running ?? 0,
                services: existing?.Services ?? 0)
            {
                Entries = existing?.Entries ?? [], Assets = assets, Attention = existing?.Attention ?? 0
            });
        }
        return new(result.ToArray(), source.At, Source: source) { Scan = new(networks.Error, volumes.Error) };
    }
}
