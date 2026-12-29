using Forehold.Desktop.Cluster;
using KState = Forehold.Clusters.State;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    static string YamlText(string en, string zh) => Chinese ? zh : en;
    static string ReadYamlLabel => YamlText("Read YAML", "读取 YAML");
    static string UpdateYamlLabel => YamlText("Update YAML", "更新 YAML");
    static string Confidential => YamlText(
        "YAML and previews can expose credentials, environment values and internal addresses. Keep edits and exports private.",
        "清单及预览可能含凭据、环境变量值和内部地址。请妥善保管当前修改和导出文件。");
    static string UpdateRisk => YamlText(
        "Updates can change workloads, security settings and replicas, even to zero, bypassing Scale checks.",
        "更新可更改工作负载、安全设置和副本数，甚至缩至零，且不会经过扩缩容检查。");

    Node ManifestEntry(ResourceItem item)
    {
        var owner = Browser!;
        bool Available() => OffersVerb(item.Type, "get") && !Loading && !Filtering && !Dispatching && !Saving && Browser == owner &&
            Fresh(item) && SafeText(item.Name) && SafeText(item.Uid) && SafeText(item.Revision) &&
            !string.IsNullOrWhiteSpace(item.Revision) && owner.CanOpenManifest(item);

        return Show(() => owner.SupportsManifest(item),
            () => SubtleButton("YAML", () =>
            {
                if (!Available()) return;
                ReviewManifest(owner, item);
            }).Enabled(Available).ToolTip(OffersVerb(item.Type, "get") ? Words.RequireUidAndVersion : "Kubernetes · get · " + Words.Unsupported).TestId("k-yaml"));
    }

    void ReviewManifest(ClusterBrowser owner, ResourceItem item)
    {
        if (Saving || !Live(owner) || !Fresh(item) || !owner.CanOpenManifest(item) || WindowHost is not { } host) return;
        Saving = true;
        // Keep the draft and its dismissal handlers alive when the originating row leaves the tree.
        try { host.RootScope.Run(() => host.ShowOverlay(new ManifestDialog(this, owner, item), modal: true)); }
        catch { Saving = false; throw; }
    }

    static string ManifestProblem(KState state) => state switch
    {
        KState.Uncertain => Words.SubmissionUnknown,
        KState.Expired => Words.ListExpired,
        KState.Denied => YamlText("Permission denied. Check Kubernetes get and update access.",
            "权限不足，请核对 Kubernetes 的 get 和 update 权限。"),
        KState.Invalid => YamlText("Invalid YAML or update. Check identity, revision, metadata and spec.",
            "清单或更新无效，请核对身份、版本、元数据和 spec。"),
        KState.Limit => YamlText("Manifest exceeds size or complexity limits (256 KiB YAML).",
            "清单超出大小或复杂度限制（YAML 上限 256 KiB）。"),
        _ => Problem(state)
    };
}
