using Forehold.Diagnostics;

namespace Forehold.Desktop.Cluster;

internal static class CompareLogs
{
    internal static string? CompareExcerpt(this ResourceView view, ResourceItem item, string name, Instance source) =>
        view.CompareExcerpt(item, name, source, string.Empty, static text => text);
}
