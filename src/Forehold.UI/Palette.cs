using Forehold.Desktop.Cluster;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    static string PaletteKeys => Insight("↑ ↓ Choose   ·   Enter Open   ·   Esc Close", "↑ ↓ 选择   ·   Enter 打开   ·   Esc 关闭");
    static string StaleResult => Insight("Match expired or unavailable. Search again.", "匹配项已过期或不可用，请重新搜索。");

    WeakReference<Node>? listFilter;

    void FilterKey(KeyEventArgs e)
    {
        if (!IsActiveWorkspace || e.Modifiers != KeyModifiers.None || !e.Matches(new('/')) || e.IsRepeat || Screen != Surface.Workspace ||
            Saving || Picking || listFilter == null || !listFilter.TryGetTarget(out var filter) || !filter.IsMounted) return;
        for (var n = e.Target; n != null; n = n.Parent)
            if (n is TextEditorNode or Fuju.Editor.CodeEditorNode or TerminalPane ||
                n.TestIdentifier is "log-dock" or "activity-dock") return;
        e.Handled = filter.Focus();
    }

    string SearchLabel(int count, string name) => count > 1 ? $"#{number} {name}" : name;

    void PaletteActions(List<CommandItem> items)
    {
        // Keep the displayed choice stable when a tab closes. Recheck membership
        // at dispatch so Enter cannot silently target a different owner.
        var peers = Reactive.Untracked(SearchPeers);
        foreach (var peer in peers.OrderByDescending(p => p == this))
        {
            var (candidate, profile) = Reactive.Untracked(() => (peer.Browser, peer.Target));
            if (candidate is not { RequiresApproval: false } browser || profile == null || !SameConnection(profile, browser.Lease.Profile)) continue;
            var label = peer.SearchLabel(peers.Count, Name(profile));
            void Alias(string name, ResourceType type)
            {
                items.Add(new(name, Parts(ResourceName(type), label), ResourceIcon(type), () =>
                {
                    if (!SearchPeers().Contains(peer) || !peer.CanOpenResult ||
                        !SameConnection(peer.Target, profile) || peer.Browser != browser || browser.RequiresApproval || !ActivateWorkspace(peer))
                    {
                        Notice = StaleResult;
                        return;
                    }
                    Screen = Surface.Workspace;
                    peer.Go(type);
                }));
            }
            Alias(":pods", ResourceType.Pods);
            Alias(":deploy", ResourceType.Deployments);
        }
        items.Add(new(Insight("Toggle light / dark theme", "切换浅色 / 深色主题"), Words.Theme, I.Color20Regular, () =>
        {
            Screen = Surface.Workspace;
            _ = Apply(Options with { Theme = EffectiveTheme.IsDark ? ThemeMode.Light : ThemeMode.Dark });
        }));
    }

    // Interleave lists so one large inventory cannot consume the entire
    // index or fill the first page of a common service name on its own.
    internal static IEnumerable<PaletteEntry> PaletteEntries(SearchSource[] inputs, CancellationToken token)
    {
        var active = inputs.Select(s => s.Entries(token).GetEnumerator()).ToList();
        try
        {
            while (active.Count > 0)
                for (int i = 0; i < active.Count;)
                {
                    var rows = active[i];
                    if (rows.MoveNext())
                    {
                        yield return rows.Current;
                        i++;
                    }
                    else
                    {
                        rows.Dispose();
                        active.RemoveAt(i);
                    }
                }
        }
        finally
        {
            foreach (var rows in active) rows.Dispose();
        }
    }

    sealed partial class Palette(Shell shell, List<CommandItem> commands, CommandItem? filter) : Component
    {
        [State] private partial CommandItem[] Choices { get; set; } = [];
        [State] private partial int Cursor { get; set; }
        [State] private partial string StatusText { get; set; } = "";
        CancellationTokenSource? pending, building;
        Task<PaletteIndex>? index;
        SearchSource[] sources = [];

        protected override void OnUnmount()
        {
            Cancel(ref pending);
            Cancel(ref building);
            base.OnUnmount();
        }

        void Run(CommandItem? command)
        {
            if (IsMounted && shell.IsActiveWorkspace && shell.Screen == Surface.Commands && !shell.Saving &&
                command != null && Choices.Contains(command)) command.Run();
        }

        CommandItem Result(PaletteEntry hit, int id) => new(hit.Title, hit.Hint,
            hit.Item is ResourceItem item ? ResourceIcon(item.Type) : I.Search20Regular, () =>
            {
                if (shell.OpenResult(hit, shell.SearchPeers(), shell.ActivateWorkspace)) return;
                Choices = Choices.Where(c => c.Result == null).ToArray();
                Cursor = 0;
                StatusText = StaleResult;
                Cancel(ref building);
                index = null;
            }) { Result = id };

        // Capture only references on the UI thread. A new query cancels its predecessor's
        // wait and matching, but shares the in-flight build until the snapshot changes.
        Task<PaletteIndex> Index()
        {
            var peers = shell.SearchPeers();
            var next = peers.SelectMany(p => p.Target is { } profile
                ? p.Sources(p.SearchLabel(peers.Count, Name(profile))) : []).ToArray();
            if (index != null && next.Length == sources.Length &&
                next.Zip(sources).All(pair => pair.First.SameCache(pair.Second))) return index;
            Cancel(ref building);
            building = new();
            var token = building.Token;
            sources = next;
            return index = Task.Run(() => PaletteIndex.Build(PaletteEntries(next, token), token), token);
        }

        void Change(string value)
        {
            Cancel(ref pending);
            string text = value.Trim();
            Cursor = 0;
            StatusText = "";
            var matches = commands.Where(c => c.Title.Contains(text, StringComparison.OrdinalIgnoreCase) ||
                c.Hint.Contains(text, StringComparison.OrdinalIgnoreCase)).ToList();
            if (filter != null) matches.Add(filter);
            Choices = [.. matches];
            if (text.Length == 0 || text is ":pods" or ":deploy")
            {
                if (matches.Count == 0) StatusText = Insight("No matches", "无匹配项");
                return;
            }
            StatusText = Words.Filtering;
            _ = Search(text, matches);
        }

        async Task Search(string text, List<CommandItem> matches)
        {
            using var request = pending = new();
            var token = request.Token;
            try
            {
                await Task.Delay(120, token);
                if (request != pending || !IsMounted) return;
                var cache = await Index().WaitAsync(token);
                var (hits, truncated) = await Task.Run(() => cache.Find(text, token), token);
                if (request != pending || !IsMounted || shell.Screen != Surface.Commands) return;
                var peers = shell.SearchPeers();
                var valid = hits.Where(h => shell.CurrentResult(h, peers)).ToArray();
                var selected = Cursor > 0 ? Choices[Cursor] : null;
                int start = matches.TakeWhile(c => c != filter &&
                    c.Title.Equals(text, StringComparison.OrdinalIgnoreCase)).Count();
                matches.InsertRange(start, valid.Select(Result));
                Choices = [.. matches];
                Cursor = selected == null ? 0 : matches.IndexOf(selected);
                StatusText = valid.Length < hits.Length ? StaleResult :
                    truncated ? Insight("Partial results. Narrow your search.", "仅显示部分结果，请缩小搜索范围。") :
                    valid.Length == 0 ? Insight("No cached matches", "缓存中无匹配项") : "";
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch
            {
                if (request == pending && IsMounted)
                {
                    index = null;
                    StatusText = Insight("Search unavailable. Try again.", "搜索暂不可用，请重试。");
                }
                return;
            }
            finally { if (request == pending) pending = null; }
        }

        protected override Node Build()
        {
            var results = ListView(() => Choices, c => c.Run, c =>
                    Row(Glyph(c.Icon), Column(Title(c.Title), Caption(c.Hint)).Gap(2).Grow())
                        .Gap(10).AlignItems(Align.Center))
                .ItemHeight(52).TypeAheadText(c => c.Title)
                .Selects(() => Choices.ElementAtOrDefault(Cursor)?.Run, key =>
                {
                    if (key != null && Array.FindIndex(Choices, item => item.Run == key) is >= 0 and var i) Cursor = i;
                })
                .ItemContainer((c, row) => row.ToolTip(c.Title + "\n" + c.Hint)
                    .TestId(c.Result is int id ? $"cached-{id}" : "command"))
                .OnItemInvoked(Run).AccessibleName(Words.SearchResourcesAndCommands).Grow();
            var list = results.Items.TestId("command-list");
            // Fuju flushes in creation order. Track both values after the list's
            // source so even a replacement with the same count is reconciled first.
            CommandItem[]? previous = null;
            void RevealCursor()
            {
                var choices = Choices;
                int index = Cursor;
                bool replaced = choices != previous;
                previous = choices;
                if (!IsMounted || !list.IsMounted || !shell.IsActiveWorkspace || shell.Screen != Surface.Commands ||
                    list.Count != choices.Length || (uint)index >= (uint)choices.Length) return;
                // Nearest consults the last layout, where a shifted command may still look visible.
                list.ScrollToIndex(index, index == 0 ? ScrollAlignment.Start :
                    replaced ? ScrollAlignment.End : ScrollAlignment.Nearest);
            }
            Effect.Start(RevealCursor);

            void Move(int delta)
            {
                if (Choices.Length == 0) return;
                int next = Math.Clamp(Cursor + delta, 0, Choices.Length - 1);
                // At a boundary the cursor won't change, but the user may have scrolled away.
                if (next == Cursor) RevealCursor();
                else Cursor = next;
            }

            var search = TextField(() => shell.CommandQuery, value => shell.CommandQuery = value)
                .Placeholder(Insight("Name, ID, service, host:8080 or :command", "输入名称、ID、服务、host:8080 或 :命令"))
                .MaxLength(120).AlignSelf(Align.Stretch).TestId("command-query")
                .OnKeyDown(e =>
                {
                    if (e.Modifiers != KeyModifiers.None) return;
                    if (e.Matches(new(Key.ArrowUp))) Move(-1);
                    else if (e.Matches(new(Key.ArrowDown))) Move(1);
                    else if (e.Matches(new(Key.Enter))) Run(Choices.ElementAtOrDefault(Cursor));
                    else return;
                    e.Handled = true;
                });
            // Reopening Ctrl+K can clear the field while this component remains mounted.
            Effect.Start(() => Change(shell.CommandQuery));
            shell.window.Post(() => { if (shell.IsActiveWorkspace && search.IsMounted) search.Focus(); });
            return Column(search, Row(Caption(Insight("Cached only · no host verification", "仅查缓存 · 未核实宿主机")).Grow(),
                    Text(() => StatusText).FontSize(12).Color(Muted).LiveRegion().TestId("command-status")).Gap(6),
                results, HRule(), Caption(PaletteKeys)).Gap(8).Padding(18)
                .Width(() => Math.Min(700, shell.window.Size.Width - 86)).AlignSelf(Align.Center).Grow();
        }
    }
}
