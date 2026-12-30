using System.Collections.Immutable;
using Forehold.Desktop.Cluster;
using Fuju.Platform;
using KState = Forehold.Clusters.State;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    internal sealed record ApiOption(string Name, string Group, string Version, ResourceType? Type = null);
    [State] internal partial bool Discovering { get; set; }
    [State] internal partial bool DiscoverBusy { get; set; }
    [State] internal partial string ApiQuery { get; set; } = "";
    [State] internal partial Func<string>? DiscoveryTime { get; set; }
    [State] internal partial string ApiStatus { get; set; } = "";
    [State] internal partial ApiOption? Version { get; set; }
    [State] internal partial ApiOption[] OptionsApi { get; set; } = [];
    [State] internal partial string NamespaceDraft { get; set; } = "";
    [State] internal partial bool NamespaceBusy { get; set; }
    [State] internal partial string NamespaceError { get; set; } = "";
    [State] internal partial Observation<ResourcePage>? NamespaceResult { get; set; }
    [State] internal partial ImmutableArray<ResourceItem> NamespaceMatches { get; set; } = [];
    [State] internal partial int AgeVersion { get; set; }
    CancellationTokenSource? matching;
    int discoveryId;

    void ResetDiscovery()
    {
        discoveryId++;
        ResetTree();
        Cancel(ref matching);
        StopNamespaces();
        namespaceRead = null;
        lastNamespaceResync = null;
        NamespaceResult = null;
        NamespaceMatches = [];
        OptionsApi = [];
        DiscoveryTime = null;
        Version = null;
        NamespaceBusy = DiscoverBusy = false;
        ApiStatus = NamespaceError = ApiQuery = "";
    }

    Task Expire<T>(Observation<T> result) where T : class
    {
        if (result.IsStale || Browser == null) return Task.CompletedTask;
        var delay = result.AttemptedAt + result.MaxAge - DateTimeOffset.UtcNow;
        // Expiry is a UI invalidation only. Do not retain retired 32 MiB pages through delayed tasks.
        return InvalidateAt(delay, Browser.Lease.Lifetime);
    }

    async Task InvalidateAt(TimeSpan delay, CancellationToken lifetime)
    {
        try
        {
            await Task.Delay(delay > TimeSpan.Zero ? delay + TimeSpan.FromMilliseconds(20) : TimeSpan.Zero,
                lifetime);
            if (IsMounted && !lifetime.IsCancellationRequested) AgeVersion++;
        }
        catch (OperationCanceledException) { }
    }

    string Freshness<T>(Observation<T> value) where T : class
    {
        _ = AgeVersion;
        if (value.ObservedAt == null) return Words.NoSnapshot(value.AttemptedAt.LocalDateTime.ToString("HH:mm:ss"));
        var at = value.ObservedAt?.LocalDateTime.ToString("HH:mm:ss") ?? "—";
        return $"{(value.IsStale ? Words.Stale : Words.SnapshotLabel)} {at} · {Words.Tried} {value.AttemptedAt.LocalDateTime:HH:mm:ss}";
    }

    async Task ShowGroups(ApiOption? option = null, bool refresh = false)
    {
        if (Browser is not { } owner || !Live(owner) || DiscoverBusy) return;
        var id = ++discoveryId;
        Discovering = DiscoverBusy = true;
        // Group navigation stays in the pane until the user picks a resource.
        window.Post(() =>
        {
            if (Discovering && sidebar is { IsMounted: true } tree) tree.IsPaneOpen = true;
        });
        ApiQuery = ApiStatus = "";
        if (Version != option) { OptionsApi = []; DiscoveryTime = null; }
        Version = option;
        try
        {
            if (option == null)
            {
                var groups = await owner.GroupsAsync(refresh);
                if (Live(owner) && id == discoveryId && groups.IsCurrent)
                {
                    RememberGroups(groups);
                    Display(groups, g => g.SelectMany(a => a.Versions.Select(v =>
                        new ApiOption($"{(a.Group == "" ? "core" : a.Group)}/{v}", a.Group, v))));
                }
            }
            else
            {
                var types = await owner.DiscoverAsync(option.Group, option.Version, refresh);
                if (Live(owner) && id == discoveryId && types.IsCurrent)
                {
                    RememberTypes(option.Group, option.Version, types);
                    Display(types, ts => ts.Select(t => new ApiOption(t.Kind, t.Group, t.Version, t)));
                }
            }
        }
        catch { if (Live(owner) && id == discoveryId) ApiStatus = Words.DiscoveryFailedStaleData; }
        finally { if (id == discoveryId) { DiscoverBusy = false; UpdateTasks(); } }

        void Display<T>(Observation<T> result, Func<T, IEnumerable<ApiOption>> convert) where T : class
        {
            OptionsApi = result.Value == null ? [] : convert(result.Value).ToArray();
            ApiStatus = result.State != KState.Ok ? Problem(result.State) : Words.ItemCount(OptionsApi.Length);
            DiscoveryTime = () => Freshness(result);
            _ = Expire(result);
        }
    }

    void CloseDiscovery()
    {
        Discovering = false;
        window.Post(RevealActive);
    }

    Node DiscoveryPanel() => Column(Row(
        ActionIcon(I.ArrowLeft20Regular, Words.Return, () =>
        {
            if (Version != null && !DiscoverBusy) _ = ShowGroups();
            else CloseDiscovery();
        }).TestId("api-back"), Text(() => Version?.Name ?? Words.APIGroups).MaxLines(1).Grow(),
        ActionIcon(I.ArrowSync20Regular, Words.RefreshDiscovery, () => _ = ShowGroups(Version, true))
            .Enabled(() => !DiscoverBusy)).AlignItems(Align.Center),
        TextField(() => ApiQuery, v => ApiQuery = v).MaxLength(128).Placeholder(Words.FilterGroupsOrResources).AlignSelf(Align.Stretch).TestId("api-query"),
        Text(() => DiscoverBusy ? Words.Discovering : ApiStatus).FontSize(12).Color(Muted).Wrap(),
        Show(() => !DiscoverBusy && DiscoveryTime != null, () =>
            Text(() => DiscoveryTime?.Invoke() ?? "").FontSize(11).Color(Muted).Wrap()))
        .Gap(7);

    IEnumerable<NavEntry> DiscoveryEntries()
    {
        foreach (var option in OptionsApi)
        {
            if (!option.Name.Contains(ApiQuery, StringComparison.OrdinalIgnoreCase) &&
                option.Type?.Resource.Contains(ApiQuery, StringComparison.OrdinalIgnoreCase) != true) continue;
            var key = $"discover-{option.Group}/{option.Version}/{option.Type?.Resource}";
            yield return new(key, option.Name, I.CubeMultiple20Regular, Option: option, Invoke: () =>
            {
                if (DiscoverBusy) return;
                if (option.Type == null) _ = ShowGroups(option);
                else Go(option.Type);
            });
        }
    }

    static bool ValidScope(string ns) => ns.Length is > 0 and <= 63 && ns[0] != '-' && ns[^1] != '-'
        && ns.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-');

    static string ScopeLabel(string scope) => scope switch
    {
        ResourceView.All => Words.AllNamespaces, "" => Words.SelectNamespace, _ => scope
    };

    void OpenNamespaces(ResourceType? type)
    {
        PendingType = type;
        NamespaceDraft = "";
        Picking = true;
        _ = MatchNamespaces();
        if (NamespaceResult == null) _ = ReadNamespaces();
        else if (!NamespaceResult.IsCurrent) _ = RefreshNamespaces();
    }

    Node NamespaceButton()
    {
        var anchor = Button(Slot(() => Row(Glyph(I.Folder20Regular, 16),
                Text(() => ScopeLabel(ScopeName)).Grow().MaxLines(1), ExpanderChevron(() => Picking))
                .Gap(6).AlignItems(Align.Center).AlignSelf(Align.Stretch, Align.Center),
                () => ScopeLabel(ScopeName)), () => OpenNamespaces(View?.Type))
            .Width(() => window.Size.Width < 980 ? 146 : 192).Padding(9, 0)
            .Semantics(s => s.Expanded(Picking))
            .ToolTip(() => Text(() => ScopeLabel(ScopeName))).TestId("namespace");
        return Row(anchor, ShowPopup(() => Picking && IsActiveWorkspace && Screen == Surface.Workspace,
            () => AppTheme.Design.Popups.AnimateFlyout(NamespaceOptions(), PopupNode.Current!), new PopupOptions
            {
                Anchor = anchor, Direction = PopupDirection.Below, Align = PopupAlign.End,
                Adjustments = PopupAdjustments.Slide | PopupAdjustments.Shrink,
                Gap = 4, Margin = AppTheme.Design.Popups.ShadowMargin,
                Opened = host => host.MoveFocus(),
                Dismissed = () => { Picking = false; PendingType = null; }
            }));
    }

    Task? namespaceRead;
    Task ReadNamespaces(bool refresh = false)
    {
        if (namespaceRead is { IsCompleted: false }) return namespaceRead;
        if (Browser is not { } owner || !Live(owner) || !refresh && NamespaceResult?.IsCurrent == true)
            return Task.CompletedTask;
        return namespaceRead = LoadNamespaces(owner, refresh);
    }

    async Task LoadNamespaces(ClusterBrowser owner, bool refresh)
    {
        StopNamespaces();
        NamespaceBusy = true;
        NamespaceError = "";
        try
        {
            var result = await owner.NamespacesAsync(refresh || NamespaceResult?.IsCurrent == false);
            if (!Live(owner) || !result.IsCurrent) return;
            SetNamespaces(result);
            _ = Expire(result);
            if (result is { State: KState.Ok, Value: { WatchId.Length: > 0 } page } && owner.Watcher != null)
            {
                namespaceWatch = new(owner, new ResourceView(owner), page.Series);
                _ = ReceiveChanges(namespaceWatch);
            }
        }
        catch
        {
            if (Live(owner))
            {
                NamespaceError = Words.NamespaceReadFailed;
                NamespaceMatches = [];
            }
        }
        finally { if (Browser == owner) { NamespaceBusy = false; UpdateTasks(); } }
    }

    void SetNamespaces(Observation<ResourcePage> result)
    {
        NamespaceResult = result;
        NamespaceError = Problem(result.State);
        if (Picking) _ = MatchNamespaces();
        else NamespaceMatches = [];
        OverviewVersion++;
    }

    async Task MatchNamespaces()
    {
        Cancel(ref matching);
        if (NamespaceResult is not { Value: { } page, IsCurrent: true } result || Browser is not { } owner)
        {
            NamespaceMatches = [];
            return;
        }
        using var request = matching = new();
        var query = NamespaceDraft;
        try
        {
            var items = await Task.Run(() => page.Filter(query, ClusterPresentation.MatchesLabel, request.Token));
            if (Live(owner) && request == matching && result.IsCurrent) NamespaceMatches = items;
        }
        catch (OperationCanceledException) { }
        finally { if (matching == request) matching = null; }
    }

    Node NamespaceOptions()
    {
        bool CurrentNamespaces()
        {
            _ = AgeVersion;
            return NamespaceResult is { State: KState.Ok, IsCurrent: true };
        }
        var highlighted = new Signal<string>("");
        string Candidate() => highlighted.Value != "" ? highlighted.Value :
            NamespaceDraft == "" ? ScopeName : NamespaceDraft;
        void Use(string value)
        {
            if (value != ResourceView.All && !ValidScope(value)) return;
            Go(PendingType, value);
        }
        Node Option(string scope) => Row(CheckGlyph(() => ScopeName == scope, 16).Foreground(Blue),
                Text(ScopeLabel(scope)).MaxLines(1).Grow())
            .AlignItems(Align.Center).AlignSelf(Align.Stretch, Align.Center).Gap(8);
        var all = SubtleButton(Slot(() => Option(ResourceView.All)
                .Background(() => highlighted.Value == ResourceView.All ? Tint : ClearFill),
                Words.AllNamespaces), () => Use(ResourceView.All))
            .Height(34).Padding(12, 0).TestId("all-ns");
        var list = ListView(() => NamespaceMatches, item => item.Name, item => Option(item.Name))
            .ItemHeight(34).Height(() => Math.Min(8, NamespaceMatches.Length) * 34)
            .Selects(() => highlighted.Value is "" or ResourceView.All ? null : highlighted.Value,
                value => highlighted.Value = value ?? "")
            .TypeAheadText(item => item.Name).OnItemInvoked(item => Use(item.Name))
            .ItemContainer((item, row) => row.ToolTip(item.Name).TestId($"ns-{item.Name}"))
            .AccessibleName(Words.Namespace).TestId("namespace-list");
        void Move(int delta)
        {
            int current = list.Items.IndexOf(highlighted.Value);
            int next = Math.Clamp(current + delta, -1, list.Items.Count - 1);
            highlighted.Value = next < 0 ? ResourceView.All : list.Items[next].Name;
            if (next >= 0) list.Items.ScrollToIndex(next, ScrollAlignment.Nearest);
        }
        var entry = TextField(() => NamespaceDraft, v =>
            {
                highlighted.Value = "";
                NamespaceDraft = v;
                _ = MatchNamespaces();
            })
            .MaxLength(63).Placeholder(Words.SearchNamespace).TestId("namespace-input").Grow()
            .OnKeyDown(e =>
            {
                if (e.Modifiers != KeyModifiers.None) return;
                if (e.Key == Key.ArrowDown) Move(1);
                else if (e.Key == Key.ArrowUp) Move(-1);
                else if (e.Matches(new(Key.Enter))) Use(Candidate());
                else return;
                e.Handled = true;
            });
        return Stack(Column(Row(entry,
                ActionIcon(I.Checkmark20Regular, Words.Use, () => Use(Candidate())).TestId("use-ns")
                    .Enabled(() => ValidScope(Candidate()) || Candidate() == ResourceView.All))
                .AlignItems(Align.Center).Gap(4),
            all, HRule(),
            Show(() => NamespaceBusy, () => Row(ProgressRing().Width(18).Height(18), Caption(Words.Loading))
                .Padding(8, 5).Gap(8).AlignItems(Align.Center).TestId("ns-loading")),
            Show(() => NamespaceError != "", () => Row(
                Text(() => CurrentNamespaces() ? Local("Live updates unavailable", "实时更新不可用") :
                    NamespaceError + " · " + Words.ManualNamespaceHint).Color(Muted).FontSize(12).Wrap().Grow(),
                ActionIcon(I.ArrowSync20Regular, Words.RefreshNamespaces, () => _ = RefreshNamespaces()).TestId("read-ns"))
                .Gap(4).AlignItems(Align.Center)),
            Show(() => !NamespaceBusy && CurrentNamespaces() && NamespaceMatches.Length == 0,
                () => Text(Words.NoNamespaceMatches).Color(Muted).FontSize(12).Wrap().Padding(6)),
            list).Padding(8).Gap(4).Background(Paper).CornerRadius(7)).Width(312).Style(FlyoutStyles.Presenter);
    }
}
