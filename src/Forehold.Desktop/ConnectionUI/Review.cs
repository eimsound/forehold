using Forehold.Application;
using Forehold.Connections;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    // Resolving saved metadata is passive. Only a connected reader can offer operations.
    static ProfileTarget? EngineTarget(Profile profile) =>
        profile.Target is DiscoveredTarget d ? d.Resolve().Target : profile.Target;

    static bool SupportsTransport(ProfileTarget? target) => target switch
    {
        PipeTarget => OperatingSystem.IsWindows(),
        PodmanSshTarget or SocketTarget => OperatingSystem.IsLinux() || OperatingSystem.IsMacOS(),
        DockerSshTarget or TlsTarget { Kind: not null } => true,
        _ => false
    };

    static string TransportName(ProfileTarget? target) => target switch
    {
        PipeTarget => EntryName(new(EntryMode.Pipe)),
        DockerSshTarget or PodmanSshTarget => "SSH",
        TlsTarget => "mTLS",
        SocketTarget => "Unix",
        _ => Words.Unsupported
    };

    bool VerifiedReader(EngineSession reader) => fixture == null && reader.CanOperate &&
        Engine == reader && slot?.Current == reader.Lease && SameConnection(Target, reader.Lease.Profile);

    static string EngineHost(SessionLease lease) =>
        $"{ConnectionText("Engine host", "引擎主机")} · {TransportName(EngineTarget(lease.Profile))} · {lease.Endpoint}";

    static string PeerLabel(ProfileTarget? target) => target switch
    {
        DockerSshTarget or PodmanSshTarget => ConnectionText("SSH host key", "SSH 主机密钥"),
        TlsTarget => ConnectionText("Server certificate SHA-256", "服务端证书 SHA-256"),
        PipeTarget => ConnectionText("Pipe server PID / creation time", "管道服务进程 ID / 创建时间"),
        _ => Words.FileFingerprint
    };

    static string OperationEvidence(SessionLease lease, string identity, string fingerprint)
    {
        var target = EngineTarget(lease.Profile);
        var label = PeerLabel(target);
        if (target is not SocketTarget) label += " · " + ConnectionText("Operation fingerprint", "操作指纹");
        return $"{EngineHost(lease)}\n{Words.EngineIdentity} · {identity}\n{label}\n{fingerprint}";
    }

    static string VerificationFailure => ConnectionText(
        "Could not verify the engine or peer. Disconnect and check the target.",
        "无法核实引擎或对端，请断开连接并核对目标。");

    static string Authority(ProfileTarget target) => target switch
    {
        PodmanSshTarget ssh => "OpenSSH · known_hosts · " + (ssh.IdentityFile ??
            ConnectionText("Default key or agent", "默认密钥或代理")) + "\n" +
            ConnectionText("Verify the remote UID and forwarded Unix socket.", "请核对远程 UID 和转发的 Unix 套接字。"),
        DockerSshTarget => "OpenSSH · known_hosts · docker system dial-stdio\n" +
            ConnectionText("Default key or agent. Check the remote account’s Docker environment.",
                "使用默认密钥或代理。请核对远程账号的 Docker 环境。"),
        TlsTarget tls => $"CA · {tls.CaFile}\n{WordsForCertificate} · {tls.CertificateFile}\n{WordsForKey} · {tls.KeyFile}\n" +
            ConnectionText("Verify the server requires client certificates. No revocation checks.",
                "请确认服务端要求客户端证书。不会检查证书吊销状态。"),
        PipeTarget => ConnectionText("Verify the pipe owner and the engine behind it. Forehold pins the server process.",
            "请核对管道所有者和背后的引擎。Forehold 将核对管道服务进程。"),
        _ => ConnectionText("Verify the socket owner and the host behind any bridge.",
            "请确认套接字的所有者以及桥接背后的主机。")
    };

    internal EngineReview? PendingEngineReview { get; private set; }

    Node EngineApproval(Profile p)
    {
        PendingEngineReview = null;
        if (Connecting) return Center(Text(Words.Connecting), Text(Destination(p)).Wrap(),
            Button(Words.CancelConnection, DisconnectActive).TestId("cancel-open"));
        EngineReview? review = null;
        if (SafeReference(p))
        {
            try { review = new EngineReview(p); }
            catch (ArgumentException) { } // A passive TCP reference still needs explicit TLS files.
        }
        var supported = SupportsTransport(review?.Target);
        if (supported) PendingEngineReview = review;
        return ScrollView(Column(
            Row(Glyph(I.LockClosed20Regular), Title(Words.VerifyTarget).Grow(),
                Show(() => p.Production, () => Pill(Words.Production))).Gap(8).AlignItems(Align.Center),
            Text(Name(p)).FontSize(21).FontWeight(600).Wrap(),
            Caption($"{Words.Connection} · {p.Id}"),
            Show(() => p.Target is DiscoveredTarget, () => Evidence((DiscoveredTarget)p.Target!)),
            Text($"{ApiName(p)} · {TransportName(review?.Target)} · {review?.Endpoint ?? Destination(p)}").Wrap().FontWeight(600).SelectionArea(),
            review == null ? Text(ConnectionText("Check the API and TLS references. Insecure TLS is unsupported.",
                "请检查 API 和 TLS 文件引用。不支持跳过 TLS 验证。")).Wrap() :
                Text(Authority(review.Target)).Wrap().SelectionArea(),
            Text(ConnectionText("Verify the engine host. Connecting may wake a VM and enables writes, live logs and terminals.",
                "请核对引擎主机。连接可能唤醒虚拟机，并允许写入、采集实时日志和打开终端。")).Wrap().Color(Muted),
            Show(() => review != null && !supported, () => Text(Words.Unsupported).Color(ThemeColors.Critical)),
            Show(() => Error != "", () => Text(() => Error).Wrap().Color(ThemeColors.Critical)),
            HRule(),
            Row(Button(Words.EditConnection, () => Edit(p)), Spacer(),
                AccentButton(Words.Connect, () =>
                {
                    if (!IsActiveWorkspace || Target != p || Saving || Screen != Surface.Workspace ||
                        review == null || PendingEngineReview != review) return;
                    PendingEngineReview = null;
                    _ = OpenSession(p, (owner, token) => owner.OpenEngineAsync(p, review, token, fixture));
                }).Enabled(supported).TestId("remote-authorize")).Gap(8))
            .Gap(() => window.Size.Height < 640 ? 8 : 14).Width(() => Math.Min(620, window.Size.Width - 250))
            .Padding(20, 12).AlignSelf(Align.Center)).Grow();
    }
}
