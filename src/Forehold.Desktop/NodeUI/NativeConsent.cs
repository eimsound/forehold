using Forehold.Connections;
using Forehold.Nodes;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    static string ScopeText(NativeBinding binding) => binding.Mode switch
    {
        Access.Apple => LocalText("macOS · current user", "macOS · 当前用户"),
        Access.Cri => LocalText("Whole node", "整个节点"),
        _ => binding.Scope == "" ? Words.ListNamespaces : $"{Words.Namespace} · {binding.Scope}"
    };

    sealed partial class NativeConsent(Shell shell, Profile profile, string suggested) : Component
    {
        [State] private partial bool Nerd { get; set; }
        [State] private partial string Scope { get; set; } = suggested;
        [State] private partial string Tool { get; set; } = "";
        [State] private partial string Problem { get; set; } = "";
        [State] private partial NativeBinding? Review { get; set; }

        void Prepare()
        {
            var driver = Nerd ? Access.Nerdctl : Driver(profile);
            var binding = new NativeBinding(profile, driver, driver is Access.Containerd or Access.Nerdctl ? Scope : "",
                Nerd ? Tool : "");
            if (!binding.Valid())
            {
                Problem = Nerd ? LocalText("Check the absolute nerdctl path, Unix socket and namespace.",
                    "请检查 nerdctl 绝对路径、Unix 套接字和命名空间。") : Words.InvalidScope;
                return;
            }
            Problem = "";
            Review = binding;
        }

        Node Input(Access driver)
        {
            bool supported = !OperatingSystem.IsWindows() &&
                (driver != Access.Apple || OperatingSystem.IsMacOS() || shell.NativeCliFixture != null);
            return Column(Title(DriverName(driver)), Text(profile.LocalPath).Wrap().SelectionArea(),
                Show(() => driver == Access.Containerd, () => Column(
                    RadioRow(LocalText("Client", "客户端"), group => [group.RadioButton("containerd · gRPC", () => !Nerd, () => Nerd = false),
                        group.RadioButton("nerdctl", () => Nerd, () => Nerd = true).TestId("native-nerdctl")]),
                    Show(() => Nerd, () => TextField(() => Tool, v => Tool = v).MaxLength(1024)
                        .Header($"nerdctl · {ToolPath}").AlignSelf(Align.Stretch).TestId("native-tool")),
                    TextField(() => Scope, v => Scope = v).MaxLength(255).Header(Words.Namespace)
                        .AlignSelf(Align.Stretch).TestId("native-scope"),
                    Text(() => Nerd ? LocalText("Enter an explicit namespace for ps and inspect.", "请为 ps 和 inspect 指定命名空间。")
                        : LocalText("Leave blank to list namespaces only, or enter one to read its inventory.",
                            "留空仅列出命名空间，或输入一个名称读取其清单。")).Color(Muted).Wrap()).Gap(10)),
                Text(driver == Access.Apple ? LocalText("Requires Apple container on macOS. Runs as the current user.",
                    "需要 macOS 上的 Apple container。以当前用户身份执行。") :
                    LocalText("Verify the actual host behind the socket. A bridge may point to a different machine.",
                        "请核对套接字背后的实际主机。桥接可能指向其他机器。")).Wrap(),
                Show(() => !supported, () => Text(Words.Unsupported).Color(ThemeColors.Critical)),
                Show(() => Problem != "" || shell.NativeError != "",
                    () => Text(() => Problem != "" ? Problem : shell.NativeError).Wrap().Color(ThemeColors.Critical)),
                AccentButton(Words.VerifyTarget, Prepare).Enabled(() => supported).TestId("native-review")).Gap(14);
        }

        Node Approval(NativeBinding b)
        {
            string reads = b.Mode switch
            {
                Access.Cri => LocalText("Version, readiness, sandboxes, containers, images, stats and requested container status",
                    "版本、就绪状态、沙箱、容器、镜像、统计及按需查询的容器状态"),
                Access.Containerd => b.Scope == "" ? Words.ListNamespaces : $"{Words.Containers} · {Words.Tasks} · {Words.Images}",
                Access.Apple => "container list --all --format json",
                _ => "nerdctl ps --all --quiet --no-trunc · nerdctl container inspect"
            };
            return Column(Row(Glyph(I.LockClosed20Regular), Text(Words.VerifyTarget).FontSize(20).FontWeight(600)).Gap(8).AlignItems(Align.Center),
                Column(Text($"{DriverName(b.Mode)}   ·   {ScopeText(b)}").Wrap().FontWeight(600),
                    Text($"{Words.Connection}   ·   {profile.Id}").Color(Muted),
                    Text(profile.LocalPath).Wrap().SelectionArea(),
                    Show(() => b.Tool != "", () => Text(b.Tool).Wrap().SelectionArea()))
                    .Gap(6).Padding(14).Background(Side).Border(1, Line).CornerRadius(6),
                Text(reads).Wrap().FontWeight(600),
                Text(b.Mode is Access.Cri or Access.Containerd
                    ? LocalText("Authorize diagnostics separately. Kubernetes access grants no node access. A socket can grant privileged control. Verify ownership and host independently.",
                        "诊断需单独授权。Kubernetes 权限不包含节点权限。套接字可能授予高权限控制，请独立核对所有者与主机。")
                    : LocalText("Only approve a verified, trusted installation and target. This CLI runs without a sandbox and may access files, credentials and the network. Approval includes manual refreshes in this session.",
                        "仅授权已核实的可信安装和目标。命令行工具没有沙箱，可访问文件、凭据和网络。授权包含本次会话中的手动刷新。")).Wrap(),
                Show(() => b.Mode is Access.Containerd or Access.Nerdctl, () => Text(LocalText(
                    "Namespaces do not isolate permissions. Verify the socket and its host.", "命名空间不隔离权限。请核对套接字及其主机。")).Wrap()),
                Text(ScopeWarning).Wrap().Color(Muted),
                Row(Button(Words.Back, () => Review = null).TestId("native-back"), Spacer(),
                    AccentButton(Words.TrustAndAuthorizeSession, () =>
                    {
                        if (IsMounted && ReferenceEquals(Review, b)) _ = shell.AuthorizeNative(b);
                    }).TestId("native-authorize")).Gap(10)).Gap(14);
        }

        protected override Node Build() => ScrollView(Column(Dynamic(() => Review is { } b ? Approval(b) : Input(Driver(profile))))
            .Width(600).Padding(28).AlignSelf(Align.Center)).Grow();
    }
}
