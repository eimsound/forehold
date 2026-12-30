using Forehold.Desktop.Cluster;
using Fuju.Editor;

namespace Forehold.Desktop;

// One immutable read. Neither backend supplies durable line IDs across reads.
// Reserve a disjoint key range even for identical lines from a replacement attempt.
internal sealed class LogSnapshot(int count, Func<int, string> read, bool truncated) : ILogSource
{
    static long next;
    readonly long first = Interlocked.Add(ref next, count) - count;

    public int Count => count;
    public long KeyAt(int index) => first + index;
    public string GetText(long key) => read(checked((int)(key - first)));
    internal bool Truncated => truncated;
    internal DateTimeOffset Created { get; } = DateTimeOffset.UtcNow;

    internal static LogSnapshot From(PodLog log)
    {
        var tail = new DockTail(1);
        tail.Add(new(log.Count, i => log[i].ToString(), log.Entry.Gap != null));
        return tail.Finish();
    }
}

internal sealed partial class Shell
{
    sealed class NumberedLines(ILogSource source) : ILogSource
    {
        public int Count => source.Count;
        public long KeyAt(int index) => source.KeyAt(index);
        public string GetText(long key) => $"{(source is LiveLogRing ? key : key - source.KeyAt(0) + 1)}  {source.GetText(key)}";
    }

    sealed partial class TailViewer(Shell shell, ILogSource source, string id, int maxLength,
        LogTab? tab = null, LiveLogFeed? feed = null, bool wrapTools = false) : Component
    {
        [State] private partial bool OnlyMatches { get; set; } = tab?.OnlyMatches ?? true;
        [State] private partial bool SelectedText { get; set; }
        [State] private partial string CopyStatus { get; set; } = "";
        LogView log = null!;
        int selectionVersion;

        void Search(string query)
        {
            if (tab == null) shell.logSearch = query;
            else tab.Query = query;
            log.Search(query, OnlyMatches);
        }

        async Task Copy()
        {
            int version = selectionVersion;
            var result = await log.Selection.CopyAsync();
            if (IsMounted && version == selectionVersion)
                CopyStatus = result == SelectionCopyResult.Copied ? Words.Copied : Words.CopyFailed;
        }

        protected override void OnMount()
        {
            base.OnMount();
            if (feed != null) feed.Refreshed += log.Refresh;
        }

        protected override void OnUnmount()
        {
            if (feed != null) feed.Refreshed -= log.Refresh;
            if (tab != null) tab.Follow = log.IsFollowing;
            base.OnUnmount();
        }

        protected override Node Build()
        {
            log = new LogView(Reactive.Untracked(() => shell.Options.LineNumbers) ? new NumberedLines(source) : source)
                .AccessibleName(Words.Logs).TestId(id);
            Search(tab?.Query ?? shell.logSearch);
            if (tab?.Follow == false) log.Pause();
            string Id(string suffix) => (tab == null ? "log-" : "dock-") + suffix;
            log.Selection.SelectionChanged += () =>
            {
                selectionVersion++;
                SelectedText = log.Selection.HasSelection;
                CopyStatus = "";
            };

            int Count()
            {
                _ = feed?.Revision.Value;
                return source.Count;
            }

            var search = TextField(() => log.Query, Search).MaxLength(maxLength).Placeholder(Words.FilterRetainedLogs)
                .AccessibleName(Words.FilterRetainedLogs).TestId(Id("filter")).Height(30).Grow()
                .Shortcut(new(Key.Enter), log.FindNext)
                .Shortcut(new(Key.Enter, KeyModifiers.Shift), log.FindPrevious)
                .Shortcut(new(Key.Escape), () => { if (log.Query != "") Search(""); else log.Focus(); });
            var finder = Row(search,
                Show(() => log.IsSearching, () => ProgressRing().Width(16).Height(16).AccessibleName(Words.Filtering),
                    () => Text(() => log.Query == "" ? "" : log.CurrentMatch is int index
                        ? $"{index + 1}/{log.MatchCount}" : log.MatchCount.ToString()).FontSize(12).Color(Muted).LiveRegion()),
                Show(() => log.Query.Length > 0, () => ActionIcon(I.Dismiss20Regular, Words.ClearFilters,
                    () => { Search(""); search.Focus(); }).TestId(Id("clear"))),
                ActionIcon(I.ChevronUp20Regular, EditorStrings.Current.PreviousMatch, log.FindPrevious)
                    .Enabled(() => log.MatchCount > 0),
                ActionIcon(I.ChevronDown20Regular, EditorStrings.Current.NextMatch, log.FindNext)
                    .Enabled(() => log.MatchCount > 0).TestId(Id("next")))
                .AlignItems(Align.Center).Gap(2);
            var tools = Row(CheckBox(Words.OnlyMatches, () => OnlyMatches, value =>
                {
                    OnlyMatches = value;
                    if (tab != null) tab.OnlyMatches = value;
                    Search(log.Query);
                }).MinWidth(0).TestId(Id("only")),
                Show(() => tab != null, () => CheckBox(DockText("Follow", "跟随"), () => log.IsFollowing,
                    follow => { if (follow) log.GoToLatest(); else log.Pause(); }).MinWidth(0).TestId("dock-follow")),
                Show(() => feed != null && log.UnreadCount > 0,
                    () => Text(() => $"↓ {log.UnreadCount}").FontSize(12)),
                ActionIcon(I.ArrowDown20Regular, Words.LatestLine, log.GoToLatest),
                ActionIcon(I.SelectAllOn20Regular, Words.SelectAll, () => log.Selection.SelectAll())
                    .Enabled(() => !log.IsSearching).TestId(Id("select")),
                ActionIcon(I.Copy20Regular, Words.CopySelection, () => _ = Copy())
                    .Enabled(() => SelectedText && !log.IsSearching).TestId(Id("copy")))
                .AlignItems(Align.Center).Gap(4);
            // A Pod detail can replace the table or share it. Wrap to the
            // actual pane width without rebuilding the search field on resize.
            Node controls = tab == null && !wrapTools ? Column(finder, tools) :
                Wrap(finder.Width(() => tab == null ? 340 : Math.Clamp(shell.window.Size.Width - 570, 224, 500)), tools)
                    .AlignItems(Align.Center).Gap(8).LineGap(2);
            return Column(controls,
                Text(() => log.SelectionTrimmed ? DockText("Selection trimmed", "选区已裁剪") : CopyStatus)
                    .FontSize(12).MaxLines(1).LiveRegion().Visible(() => log.SelectionTrimmed || CopyStatus != ""),
                Caption(Words.LogsTruncated).Visible(source is LogSnapshot { Truncated: true }),
                HRule(),
                Caption(Words.NoLogs).Visible(() => Count() == 0),
                Caption(EditorStrings.Current.NoResults).Visible(() => Count() > 0 && !log.IsSearching && OnlyMatches &&
                    log.Query.Length > 0 && log.MatchCount == 0),
                log.Grow().Background(EditorTokens.Background)
                    .Theme(t => shell.Options.LogTheme(t))).Gap(3).Shortcut(new('f', KeyModifiers.Primary), () => search.Focus());
        }
    }
}
