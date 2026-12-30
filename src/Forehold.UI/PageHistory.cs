using System.Text.Json;
using Forehold.Desktop.Cluster;
using Forehold.Runtime;

namespace Forehold.Desktop;

// Only navigation is durable. Details, filters, approvals and pending operations belong to a live lease.
internal sealed record SavedPage(string Page, string Scope);
internal sealed class PageHistory
{
    public Guid Active { get; set; }
    public Dictionary<Guid, SavedPage> Pages { get; init; } = [];

    internal static PageHistory Read(DesktopFiles files)
    {
        try
        {
            if (files.ReadPages() is { Length: > 0 and <= 1048576 } json &&
                JsonSerializer.Deserialize(json, SettingsJson.Default.PageHistory) is { Pages: not null } history)
                return history;
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException) { }
        return new();
    }
}

internal sealed partial class Shell
{
    PageHistory pages = new();
    ClusterBrowser? restoringPage;

    void SavePages()
    {
        try { files.SavePages(JsonSerializer.Serialize(pages, SettingsJson.Default.PageHistory)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Notice = LocalText("Could not save the last page.", "上次浏览的页面未能保存。");
        }
    }

    void RememberPage()
    {
        // Tab activation can run before OpenSelection or while discovery is awaiting a reply.
        if (OpenRequested || restoringPage != null && restoringPage == Browser && Last == 0) return;
        if (!IsActiveWorkspace || Target is not { } profile || Engine == null && Review == null) return;
        var page = Engine != null ? new SavedPage(Area.ToString(), "") :
            new SavedPage(View is { Type: var t } ? $"{t.Group}/{t.Version}/{t.Resource}" : "", ScopeName);
        if (pages.Active == profile.Id && pages.Pages.GetValueOrDefault(profile.Id) == page) return;
        pages.Active = profile.Id;
        pages.Pages[profile.Id] = page;
        SavePages();
    }

    Section EnginePage(EngineKind kind)
    {
        var saved = pages.Pages.GetValueOrDefault(Target!.Id);
        return Enum.TryParse<Section>(saved?.Page, out var section) && Enum.IsDefined(section) &&
            (section != Section.Pods || kind == EngineKind.Podman) ? section : Section.Overview;
    }

    async Task RestoreClusterPage()
    {
        // A resource chosen while the restore was deferred takes precedence.
        if (Last > 0) { RememberPage(); return; }
        var owner = Browser;
        var saved = pages.Pages.GetValueOrDefault(Target!.Id);
        if (saved?.Scope is { } scope && (scope == ResourceView.All || ValidScope(scope)))
            ScopeName = scope;
        routes[0] = new(null, ScopeName);
        if (saved?.Page?.Split('/') is [var group, var version, var resource])
        {
            var type = ResourceType.BuiltIns.FirstOrDefault(t => t.Gvr == (group, version, resource));
            if (type == null)
            {
                // Resolve discovered types against the new cluster generation before using them.
                var initial = routes[0];
                bool StillOpening()
                {
                    if (Browser != owner || routes[0] != initial || Last != 0) return false;
                    if (CanOpenSelection) return true;
                    OpenRequested = true;
                    return false;
                }
                restoringPage = owner;
                try
                {
                    await ExpandApi();
                    if (!StillOpening()) return;
                    if (apiGroups?.Value?.Any(g => g.Group == group && g.Versions.Contains(version)) == true)
                    {
                        await ExpandApi(group, version);
                        if (!StillOpening()) return;
                        type = apiTypes.GetValueOrDefault((group, version))?.Value?.FirstOrDefault(t => t.Resource == resource);
                    }
                }
                finally { if (restoringPage == owner) restoringPage = null; }
            }
            if (type != null && (!type.Namespaced || ScopeName != ""))
            {
                Go(type);
                return;
            }
        }
        RememberPage();
        await LoadOverview();
    }
}
