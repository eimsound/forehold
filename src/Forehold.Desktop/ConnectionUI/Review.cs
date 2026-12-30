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

    internal Action<EngineReview>? ConfigureEngineFixture { get; init; }
}
