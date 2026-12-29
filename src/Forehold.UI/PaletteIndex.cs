using Forehold.Runtime;

namespace Forehold.Desktop;

// One immutable search document per mapping. A target or declaration is never
// placed in the published index. The destination is opaque to the worker.
internal sealed record PaletteEntry(Shell.SearchSource Destination, int Position, string Title, string Hint,
    string Keys, Binding? Published = null, long Target = 0, long Count = 1, long Other = 0)
{
    internal required object Item { get; init; }
}

internal sealed class PaletteIndex
{
    internal const int Limit = 40;
    const int Leaf = 65536;
    readonly List<PaletteEntry> rows = [];
    readonly Dictionary<int, List<int>> terms = [], published = [], targets = [];
    int remaining = 8_000_000;
    bool partial;

    // Hash collisions only add candidates. Always verify against the original field.
    static int Gram(string text, int start, int length)
    {
        int hash = length;
        for (int i = start; i < start + length; i++)
            hash = unchecked(hash * 16777619 ^ char.ToUpperInvariant(text[i]));
        return hash & 0x1ffff;
    }

    void Add(Dictionary<int, List<int>> table, int key)
    {
        if (!table.TryGetValue(key, out var ids)) table.Add(key, ids = []);
        if (ids.Count != 0 && ids[^1] == rows.Count) return;
        ids.Add(rows.Count);
        remaining--;
    }

    // Cover an inclusive range with disjoint power-of-two intervals. Even a
    // 1–65535 mapping needs at most 32 postings and a point query 17 lookups.
    void Range(Dictionary<int, List<int>> table, long start, long count)
    {
        if (start is < 1 or >= Leaf || count < 1 || count > Leaf - start) return;
        int lo = Leaf + (int)start, hi = lo + (int)count;
        while (lo < hi)
        {
            if ((lo & 1) != 0) Add(table, lo++);
            if ((hi & 1) != 0) Add(table, --hi);
            lo >>= 1;
            hi >>= 1;
        }
    }

    internal static async Task<PaletteIndex> Build(IEnumerable<PaletteEntry> entries, CancellationToken token)
    {
        var index = new PaletteIndex();
        var slice = Environment.TickCount64;
        int characters = 24_000_000;
        foreach (var row in entries)
        {
            token.ThrowIfCancellationRequested();
            characters -= row.Keys.Length + row.Hint.Length + row.Title.Length;
            if (index.rows.Count == 160_000 || index.remaining <= 0 || characters < 0)
            {
                index.partial = true;
                break;
            }
            for (int i = 0; i < row.Keys.Length; i++)
            {
                for (int n = 1; n <= 3 && n <= row.Keys.Length - i; n++)
                    index.Add(index.terms, Gram(row.Keys, i, n));
                if ((i & 255) != 0) continue;
                if (index.remaining <= 0)
                {
                    // Finish the current document so every posting has a row.
                    index.partial = true;
                    break;
                }
                token.ThrowIfCancellationRequested();
                if (OperatingSystem.IsBrowser() && Environment.TickCount64 - slice >= 6)
                {
                    await Task.Delay(1, token);
                    slice = Environment.TickCount64;
                }
            }
            if (row.Published is { } p)
            {
                index.Range(index.published, p.Host, p.Count);
                index.Range(index.targets, p.Target, p.Count);
            }
            index.Range(index.targets, row.Target, row.Count);
            index.Range(index.targets, row.Other, 1);
            index.rows.Add(row);
        }
        return index;
    }

    IEnumerable<(int Id, bool Text)> Candidates(string query, PortQuery port)
    {
        if (port.Number is > 0 and < Leaf)
        {
            foreach (var table in new[] { published, targets })
            {
                for (int key = Leaf + port.Number; key != 0; key >>= 1)
                    if (table.TryGetValue(key, out var matches))
                        foreach (var id in matches) yield return (id, false);
                if (port.HostProtocol != null) yield break;
            }
        }
        if (port.HostProtocol != null || query.Length == 0) yield break;
        int n = Math.Min(query.Length, 3);
        List<int>? rarest = null;
        for (int i = 0; i <= query.Length - n; i++)
        {
            if (!terms.TryGetValue(Gram(query, i, n), out var ids)) yield break;
            if (rarest == null || ids.Count < rarest.Count) rarest = ids;
        }
        foreach (var id in rarest!)
            yield return (id, true);
    }

    internal async Task<(PaletteEntry[] Matches, bool Truncated)> Find(string query, CancellationToken token)
    {
        var port = PortQuery.Parse(query);
        List<PaletteEntry> result = [];
        HashSet<int> seen = [];
        var slice = Environment.TickCount64;
        token.ThrowIfCancellationRequested();
        int budget = 32_768;
        foreach (var (id, text) in Candidates(query, port))
        {
            token.ThrowIfCancellationRequested();
            if (OperatingSystem.IsBrowser() && Environment.TickCount64 - slice >= 6)
            {
                await Task.Delay(1, token);
                slice = Environment.TickCount64;
            }
            if (--budget < 0) return ([.. result], true);
            var row = rows[id];
            if (text && !row.Keys.Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
            if (port.HostProtocol != null && (row.Published == null || !port.Published(row.Published))) continue;
            if (!seen.Add(id)) continue;
            if (result.Count == Limit) return ([.. result], true);
            result.Add(row);
        }
        return ([.. result], partial);
    }
}
