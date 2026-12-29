using System.Diagnostics;
using Fuju.Animation;
using Fuju.Terminal;

namespace Forehold.Desktop;

internal sealed partial class LogView
{
    const StringComparison Comparison = StringComparison.OrdinalIgnoreCase;
    readonly List<(long Key, int Ordinal)> matches = [];
    int scanned;

    [State] internal partial string Filter { get; private set; } = "";
    [State] internal partial string Query { get; private set; } = "";
    [State] internal partial bool IsSearching { get; private set; }
    [State] internal partial int MatchCount { get; private set; }
    [State] internal partial int? CurrentMatch { get; private set; }
    internal (long Key, int Ordinal)? ActiveMatch => CurrentMatch is int i ? matches[i] : null;

    internal void Search(string query, bool onlyMatches)
    {
        string filter = onlyMatches ? query : "";
        if (query == Query && filter == Filter) return;
        if (filter != Filter)
        {
            Selection.Clear();
            Filter = filter;
            filtered.Clear();
            top = true;
            InvalidateLayout();
        }
        Query = query;
        reveal = false;
        CurrentMatch = null;
        matches.Clear();
        scanned = 0;
        Scan();
    }

    internal void FindNext() => SelectMatch((CurrentMatch ?? -1) + 1);
    internal void FindPrevious() => SelectMatch((CurrentMatch ?? 0) - 1);

    void SelectMatch(int index)
    {
        if (MatchCount == 0) return;
        Pause();
        CurrentMatch = (index + MatchCount) % MatchCount;
        reveal = true;
        InvalidateLayout();
    }

    internal void Refresh()
    {
        int count = source.Count;
        long first = count == 0 ? long.MaxValue : source.KeyAt(0);
        int removed = 0;
        while (removed < lines.Count && lines[removed].Key < first) removed++;
        if (removed > 0)
        {
            lines.RemoveRange(0, removed);
            scanned = Math.Max(0, scanned - removed);
            int expired = 0;
            while (expired < filtered.Count && filtered[expired].Key < first) expired++;
            filtered.RemoveRange(0, expired);
            int lost = 0;
            while (lost < matches.Count && matches[lost].Key < first) lost++;
            matches.RemoveRange(0, lost);
            CurrentMatch = CurrentMatch >= lost ? CurrentMatch - lost : null;
            MatchCount = matches.Count;
        }

        int retained = lines.Count;
        if (!IsFollowing) UnreadCount = Math.Min(retained, UnreadCount) + (count - retained);
        if (count > retained)
        {
            lines.AddRange(Enumerable.Range(retained, count - retained).Select(i =>
            {
                long key = source.KeyAt(i);
                return new Line(key, source.GetText(key));
            }));
            if (Filter.Length == 0) FollowTail();
        }
        // A running scan takes in the new tail on its next frame.
        if (!IsSearching) Scan();
    }

    bool IAnimator.Tick(TimeSpan now, bool reduceMotion)
    {
        Scan();
        return IsSearching;
    }

    void Scan()
    {
        // Bound each slice even on single-threaded Web. Unfiltered output stays visible during search.
        long start = Stopwatch.GetTimestamp();
        string query = Query;
        bool filter = Filter.Length != 0;
        int before = filtered.Count;
        if (query.Length == 0) scanned = lines.Count;
        while (scanned < lines.Count)
        {
            var line = lines[scanned++];
            string text = line.Plain;
            int ordinal = 0;
            for (int at = text.IndexOf(query, Comparison); at >= 0; at = text.IndexOf(query, at + query.Length, Comparison))
                matches.Add((line.Key, ordinal++));
            if (filter && ordinal > 0) filtered.Add(line);
            if (Stopwatch.GetElapsedTime(start).TotalMilliseconds >= 2) break;
        }
        if (before != filtered.Count) FollowTail();
        MatchCount = matches.Count;
        IsSearching = scanned < lines.Count;
        if (IsSearching) WindowHost?.Clock.Add(this);
    }

    TerminalRow[] Mark(TerminalRow[] rows, string query, int? active)
    {
        if (query.Length == 0) return rows;
        // Tabs and cursor movement depend on the actual columns. Only the occurrence
        // number carries across from the index, never the offset in Line.Plain.
        string text = TerminalRow.Join(rows);
        int ordinal = 0, selected = -1;
        int at = text.IndexOf(query, Comparison);
        while (at >= 0)
        {
            // Adjacent occurrences need only one change of style.
            int start = at, end;
            do
            {
                if (ordinal++ == active) selected = at;
                end = at + query.Length;
                at = text.IndexOf(query, end, Comparison);
            } while (at == end);
            rows = TerminalRow.WithAttributes(rows, start, end - start,
                static a => a with { Style = a.Style ^ TerminalTextStyle.Inverse });
        }
        if (active == null) return rows;
        matchPosition = 0.5f;
        if (selected < 0) return rows;
        var marked = TerminalRow.WithAttributes(rows, selected, query.Length,
            static a => a with { Underline = TerminalUnderline.Double });
        // WithAttributes shares unchanged rows. The first changed row starts the match.
        for (int i = 0; i < rows.Length; i++)
            if (marked[i] != rows[i])
            {
                matchPosition = (i + 0.5f) / rows.Length;
                break;
            }
        return marked;
    }
}
