using System.Collections.Immutable;
using Forehold.Desktop.Cluster;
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

    Node DiscoveryPanel() => Column(Row(
        ActionIcon(I.ArrowLeft20Regular, Words.Return, () =>
        {
            if (Version != null && !DiscoverBusy) _ = ShowGroups();
            else Discovering = false;
        }).TestId("api-back"), Text(() => Version?.Name ?? Words.APIGroups).MaxLines(1).Grow(),
        ActionIcon(I.ArrowSync20Regular, Words.RefreshDiscovery, () => _ = ShowGroups(Version, true))
            .Enabled(() => !DiscoverBusy)).AlignItems(Align.Center),
        TextField(() => ApiQuery, v => ApiQuery = v).MaxLength(128).Placeholder(Words.FilterGroupsOrResources).AlignSelf(Align.Stretch).TestId("api-query"),
        Text(() => DiscoverBusy ? Words.Discovering : ApiStatus).FontSize(12).Color(Muted).Wrap(),
        Show(() => !DiscoverBusy && DiscoveryTime != null, () =>
            Text(() => DiscoveryTime?.Invoke() ?? "").FontSize(11).Color(Muted).Wrap()),
        List(() => OptionsApi.Where(o => o.Name.Contains(ApiQuery, StringComparison.OrdinalIgnoreCase) ||
                o.Type?.Resource.Contains(ApiQuery, StringComparison.OrdinalIgnoreCase) == true),
            o => o, o => Hit(Column(Title(o.Name), Caption(o.Type is { } t
                ? $"{t.Resource} · {(t.Namespaced ? Words.Namespace : Words.Cluster)}" : o.Version))
                .Height(46).Padding(6, 3).CornerRadius(4).ToolTip(o.Name), () =>
                {
                    if (o.Type == null) _ = ShowGroups(o);
                    else Go(o.Type);
                }).TestId($"api-{o.Name}")).ItemExtent(46).Enabled(() => !DiscoverBusy).Grow())
        .Gap(7).Padding(8).Grow();

    static bool ValidScope(string ns) => ns.Length is > 0 and <= 63 && ns[0] != '-' && ns[^1] != '-'
        && ns.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-');

    static string ScopeLabel(string scope) => scope switch
    {
        ResourceView.All => Words.AllNamespaces, "" => Words.SelectNamespace, _ => scope
    };

    Node NamespaceButton() => Button(() => ScopeLabel(ScopeName), () =>
    {
        PendingType = View?.Type;
        Picking = true;
#if FOREHOLD_WEB
    }).TestId("namespace");
#else
    }).TestId("namespace");
#endif

    async Task ReadNamespaces()
    {
        if (Browser is not { } owner || !Live(owner) || NamespaceBusy) return;
        NamespaceBusy = true;
        NamespaceError = "";
        try
        {
            var result = await owner.NamespacesAsync(NamespaceResult != null);
            if (!Live(owner) || !result.IsCurrent) return;
            NamespaceResult = result;
            NamespaceError = Problem(result.State);
            _ = Expire(result);
            _ = MatchNamespaces();
            if (View?.UsesNamespacePage == true && !Loading) _ = ReadRows(false);
        }
        catch { if (Live(owner)) NamespaceError = Words.NamespaceReadFailed; }
        finally { if (Browser == owner) { NamespaceBusy = false; UpdateTasks(); } }
    }

    async Task MatchNamespaces()
    {
        Cancel(ref matching);
        NamespaceMatches = [];
        if (NamespaceResult is not { Value: { } page, IsCurrent: true } result || Browser is not { } owner) return;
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

    Node ScopePanel()
    {
        void Use(string value)
        {
            if (value != ResourceView.All && !ValidScope(value)) return;
            if (value != NamespaceDraft)
            {
                NamespaceDraft = value == ResourceView.All ? "" : value;
                _ = MatchNamespaces();
            }
            Go(PendingType, value);
        }
        var entry = TextField(() => NamespaceDraft, v => { NamespaceDraft = v; _ = MatchNamespaces(); })
            .MaxLength(63).Placeholder(Words.SearchNamespace).TestId("namespace-input").Grow()
            .Shortcut(new(Key.Enter), () => { if (ValidScope(NamespaceDraft)) Use(NamespaceDraft); });
        return Column(Column(Row(Glyph(I.Folder20Regular).Foreground(Blue), Title($"{Words.SelectNamespace}  ·  {(PendingType is { } type ? ResourceName(type) : "Kubernetes")}").Grow(),
            ActionIcon(I.Dismiss20Regular, Words.Close, () => ClusterBack())).Gap(8).AlignItems(Align.Center),
            Row(entry, AccentButton(Words.Use, () => Use(NamespaceDraft)).TestId("use-ns")
                .Enabled(() => ValidScope(NamespaceDraft)), Button(Words.AllNamespaces, () => Use(ResourceView.All))
                .TestId("all-ns")).Gap(8),
            Row(Button(() => NamespaceResult == null ? Words.ListNamespaces : Words.RefreshNamespaces, ReadNamespaces).Enabled(() => !NamespaceBusy).TestId("read-ns"),
                Text(() => NamespaceBusy ? Words.Reading : NamespaceResult is { } n ? Freshness(n) :
                    Words.ManualNamespaceHint).Color(Muted).Grow()).Gap(12).AlignItems(Align.Center),
            Show(() => NamespaceError != "", () => Text(() => NamespaceError).Color(ThemeColors.Critical).Wrap()),
            Show(() => NamespaceResult?.State == KState.Ok && NamespaceMatches.Length == 0,
                () => Caption(Words.NoNamespaceMatches)), HRule(),
            List(() => NamespaceMatches, item => item, item => Hit(Row(Glyph(I.Folder20Regular), Text(item.Name))
                .AlignItems(Align.Center).Gap(8).Height(34), () => Use(item.Name))).ItemExtent(34).Grow())
            .Padding(18).Gap(14).Border(1, Line).CornerRadius(8).Background(Paper)
            .Width(() => Math.Min(620, window.Size.Width - 310))
            .Height(() => Math.Min(NamespaceMatches.Length == 0 ? 248 : 520, window.Size.Height - 175)))
            .AlignItems(Align.Center).AlignSelf(Align.Stretch).Grow().Padding(22).Background(Side);
    }
}
