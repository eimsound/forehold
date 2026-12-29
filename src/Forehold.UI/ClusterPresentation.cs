namespace Forehold.Desktop.Cluster;

internal static class ClusterPresentation
{
    const string NotReady = "Not ready";

    internal static bool MatchesLabel(ResourceItem item, string text) =>
        (item.Status == "NotReady" && NotReady.Contains(text, StringComparison.OrdinalIgnoreCase)) ||
        (Chinese && (PodPhase(item.Phase).Contains(text, StringComparison.OrdinalIgnoreCase) ||
            item.DisplayStatus.Contains(text, StringComparison.OrdinalIgnoreCase)));

    extension(ResourceItem item)
    {
        internal string DisplayStatus => Label(item.Status);
    }

    static string L(string en, string zh) => Chinese ? zh : en;
    static string Label(string status) => status switch
    {
        "Ready" => Words.Ready, "NotReady" => L(NotReady, "未就绪"),
        "Complete" => L("Complete", "已完成"), "Suspended" => L("Suspended", "已暂停"),
        "Active" => L("Active", "活跃"), "Terminating" => L("Terminating", "终止中"),
        "Warning" => L("Warning", "警告"), "Normal" => L("Normal", "正常"),
        "Bound" => L("Bound", "已绑定"), "Released" => L("Released", "已释放"),
        "Available" => Words.Available, "Lost" => L("Lost", "已丢失"),
        _ => PodPhase(status)
    };
}
