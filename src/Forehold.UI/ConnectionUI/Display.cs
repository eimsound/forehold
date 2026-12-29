using Forehold.Application;
using Forehold.Connections;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    static string ConnectionText(string english, string chinese) => Chinese ? chinese : english;
    static bool ReviewedEngine(Profile p) => p.Target is PipeTarget or DockerSshTarget or PodmanSshTarget
        or TlsTarget or DiscoveredTarget;

    static int ProfileGroup(Profile p) => p.Target is KubeconfigTarget ? 0 : IsNative(p) ? 2 : 1;
    static string GroupTitle(int group) => group switch
    {
        0 => Words.K8s,
        1 => ConnectionText("Engines", "引擎"),
        _ => ConnectionText("Nodes", "诊断")
    };

    static string ApiName(Profile p) => p.Target switch
    {
        KubeconfigTarget => "Kubernetes",
        _ when IsNative(p) => DriverName(Driver(p)),
        SocketTarget socket => socket.Kind.ToString(),
        PipeTarget pipe => pipe.Kind.ToString(),
        TlsTarget tls => tls.Kind?.ToString() ?? "TLS",
        DockerSshTarget => "Docker",
        PodmanSshTarget => "Podman",
        DiscoveredTarget d => SourceKind(d.Source).ToString(),
        _ => Words.Unsupported
    };

    static SocketKind SourceKind(EngineSource source) => source switch
    {
        EngineSource.LocalDocker or EngineSource.DockerContext => SocketKind.Docker,
        EngineSource.LocalPodman or EngineSource.PodmanConnection => SocketKind.Podman,
        _ => throw new ArgumentException()
    };

    static string Destination(Profile p) => p.Target switch
    {
        DiscoveredTarget d => d.Endpoint,
        TlsTarget tls => tls.Origin,
        PipeTarget or DockerSshTarget or PodmanSshTarget => new Application.EngineReview(p).Endpoint,
        _ => p.LocalPath
    };

    static string Name(Profile p) => p.Label ?? (p.Target switch
    {
        DiscoveredTarget d => d.Name,
        KubeconfigTarget => p.Context!,
        _ when ReviewedEngine(p) => Destination(p),
        _ => ApiName(p)
    });

    static string Description(Profile p) => p.Target switch
    {
        KubeconfigTarget => $"{p.Context} · {p.LocalPath}",
        DiscoveredTarget d => $"{ApiName(p)} · {ProviderName(d.Provider)} · {d.Name} · {d.Endpoint}",
        _ => $"{ApiName(p)} · {Destination(p)}"
    };

    static string ProviderName(EngineProvider source) => source switch
    {
        EngineProvider.DockerDesktop => "Docker Desktop",
        EngineProvider.RancherDesktop => "Rancher Desktop",
        EngineProvider.PodmanMachine => "Podman Machine",
        EngineProvider.Wsl => "WSL",
        EngineProvider.Unknown => ConnectionText("Other", "其他"),
        _ => source.ToString()
    };

    static Node Evidence(DiscoveredTarget d)
    {
        var source = d.Source switch
        {
            EngineSource.DockerContext => ConnectionText("Docker context", "Docker 上下文"),
            EngineSource.PodmanConnection => ConnectionText("Podman connection", "Podman 连接"),
            _ => ConnectionText("Product preset", "产品预设")
        };
        var level = d.Privilege switch
        {
            EnginePrivilege.Rootful => ConnectionText("Rootful", "root 用户"),
            EnginePrivilege.Rootless => ConnectionText("Rootless", "普通用户"),
            _ => ConnectionText("Privileges unknown", "权限未知")
        };
        return Column(
            Text($"{source} · {d.Name}").FontWeight(600).Wrap(),
            Text(d.Endpoint).Wrap().SelectionArea(),
            Text($"{ProviderName(d.Provider)} · {level}" + (d.Uid is uint uid ? $" · UID {uid}" : "")).Color(Muted).Wrap(),
            Show(() => d.TlsDirectory != null, () => Text($"TLSPath · {d.TlsDirectory}").Wrap()),
            Show(() => d.SkipTlsVerify != null, () => Text($"SkipTLSVerify · {d.SkipTlsVerify}").Wrap()),
            Show(() => d.IdentityFile != null, () => Text($"Identity · {d.IdentityFile}").Wrap()))
            .Gap(5).Padding(12).Background(Side).Border(1, Line).CornerRadius(6);
    }

}
