using Forehold.Connections;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    static string DriverName(Profile p) => p.Target is SocketTarget { Kind: SocketKind.Node }
        ? "CRI v1 · CRI-O / containerd" : "containerd · gRPC";
    static string NodeScope(Profile p) => p.Target is SocketTarget { Kind: SocketKind.Node }
        ? LocalText("Whole node", "整个节点")
        : p.PreferredNamespace is { } ns ? $"{Words.Namespace} · {ns}" : LocalText("Namespace names only", "仅列出命名空间名称");

    [State] private partial NativeSession? Native { get; set; }
    [State] private partial NativeSnapshot? NativeData { get; set; }
    [State] private partial bool NativeBusy { get; set; }
    [State] private partial string NativeError { get; set; } = "";
    CancellationTokenSource? nativeRequest;
    SessionLease? NativeLease => Native?.Lease;
    bool NativeConnected => NativeData?.Available == true && NativeLease is { Lifetime.IsCancellationRequested: false };

    void ReleaseNative()
    {
        var old = Native;
        Native = null;
        NativeData = null;
        NativeBusy = false;
        NativeError = "";
        Cancel(ref nativeRequest);
        if (old == null) return;
        var cleanup = old.CloseAsync();
        retiring.Add(cleanup);
        _ = Observe(cleanup);
    }

    void NativeFailed(NativeSession session, Exception error)
    {
        if (!IsMounted || Native != session) return;
        Disconnect();
        NativeError = error is InvalidDataException ? Words.ResponseUnverified : Describe(error);
    }

    async Task LoadNative(NativeSession session, bool open)
    {
        if (!IsActiveWorkspace || Saving || NativeBusy || Native != session || !SameConnection(Target, session.Binding.Profile)) return;
        using var request = nativeRequest = new();
        NativeBusy = true;
        NativeData = null;
        try
        {
            if (open) await session.OpenAsync(request.Token);
            var data = await session.SnapshotAsync(request.Token);
            if (Native != session || nativeRequest != request || !SameConnection(Target, session.Binding.Profile) || !IsMounted) return;
            session.Check();
            NativeData = data.Cri is { } c
                ? NativeSnapshot.Cri(c.Version, c.Conditions, c.Sandboxes, c.Containers, c.Images, c.Stats)
                : data.Namespaces is { } names ? NativeSnapshot.Names(names)
                : NativeSnapshot.Containerd(data.Inventory!, session.Binding.Scope);
        }
        catch (Exception e) { NativeFailed(session, e); }
        finally
        {
            if (nativeRequest == request)
            {
                nativeRequest = null;
                NativeBusy = false;
                UpdateTasks();
            }
        }
    }

    void AuthorizeNative(NativeBinding binding)
    {
        if (!IsActiveWorkspace || Saving || Screen != Surface.Workspace || Native != null || !SameConnection(Target, binding.Profile) ||
            !Environments.Contains(binding.Profile) || binding != files.ReviewNode(binding.Profile)) return;
        Disconnect();
        Native = new(binding, tasks);
        _ = LoadNative(Native, true);
    }

    sealed partial class NativeConsent(Shell shell, Profile profile) : Component
    {
        [State] private partial NativeBinding? Review { get; set; }

        Node Approval(NativeBinding binding)
        {
            var reads = binding.Mode == Access.Cri
                ? LocalText("Version, readiness, sandboxes, containers, images, stats and requested container status",
                    "版本、就绪状态、沙箱、容器、镜像、统计及按需查询的容器状态")
                : binding.Scope == "" ? Words.ListNamespaces : $"{Words.Containers} · {Words.Tasks} · {Words.Images}";
            return Column(Title(Words.VerifyTarget),
                Column(ReviewField(LocalText("Server profile", "服务器档案"), binding.Key),
                    ReviewField("API", DriverName(profile)), ReviewField(Words.UnixSocketPath, profile.LocalPath),
                    ReviewField(LocalText("Scope", "范围"), NodeScope(profile)),
                    ReviewField(Words.ReadOnly, reads)).Gap(8).Padding(14).Background(Side).CornerRadius(6),
                Text(LocalText("Verify the server host and socket owner independently. A socket can grant privileged control. Kubernetes and engine access do not grant node access.",
                    "请独立核实服务器主机和套接字所有者。套接字可能授予高权限控制。集群和引擎权限不包含节点权限。")).Wrap(),
                Show(() => binding.Mode == Access.Containerd, () => Text(LocalText(
                    "The server sets the namespace. Namespaces do not isolate permissions.",
                    "命名空间由服务器指定，不隔离权限。")).Wrap()),
                Text(LocalText("Approval includes manual refreshes in this tab until disconnect or expiry.",
                    "授权包含此标签页内的手动刷新，直至断开或会话过期。")).Wrap().Color(Muted),
                Row(Button(Words.Back, () => Review = null).TestId("native-back"), Spacer(),
                    AccentButton(LocalText("Authorize and load snapshot", "授权并读取快照"), () =>
                    {
                        if (IsMounted && ReferenceEquals(Review, binding)) shell.AuthorizeNative(binding);
                    }).TestId("native-authorize")).Gap(10)).Gap(14);
        }

        protected override Node Build() => ScrollView(Column(Dynamic(() => Review is { } binding ? Approval(binding) :
            Column(Title(DriverName(profile)), Text(NodeScope(profile)).Wrap(),
                Text(profile.LocalPath).Wrap().SelectionArea(),
                Text(LocalText("Node diagnostics require separate approval for this tab.",
                    "节点诊断需在此标签页中单独授权。")).Wrap().Color(Muted),
                Show(() => shell.NativeError != "", () => Text(() => shell.NativeError).Wrap().Color(ThemeColors.Critical)),
                AccentButton(Words.VerifyTarget, () => Review = shell.ReviewNode(profile)).TestId("native-review")).Gap(14)))
            .Width(() => Math.Min(600, shell.window.Size.Width - 60)).Padding(24).AlignSelf(Align.Center)).Grow();
    }

    NativeBinding ReviewNode(Profile profile) => files.ReviewNode(profile);
}
