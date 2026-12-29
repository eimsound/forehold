using Forehold.Connections;
using Fuju.Imaging;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    enum EntryMode { Pipe, Ssh, Tls, Bridge, Import, Snapshot }
    sealed record EntryPage(EntryMode Mode, EngineProvider Provider = EngineProvider.Unknown,
        SocketKind Kind = SocketKind.Docker, DiscoveredTarget? Reference = null);
    EntryPage? SourcePage;

    static EntryPage SourceFor(Profile p) => p.Target switch
    {
        PipeTarget pipe => new(EntryMode.Pipe, Kind: pipe.Kind),
        PodmanSshTarget => new(EntryMode.Ssh, Kind: SocketKind.Podman),
        DockerSshTarget => new(EntryMode.Ssh),
        TlsTarget tls => new(EntryMode.Tls, Kind: tls.Kind ?? default),
        DiscoveredTarget d when d.Provider != EngineProvider.Unknown &&
            (d.Source is EngineSource.LocalDocker or EngineSource.LocalPodman ||
             d.Provider == EngineProvider.PodmanMachine && d.Resolve().Target is PodmanSshTarget) =>
            new(EntryMode.Bridge, d.Provider, SourceKind(d.Source), d),
        DiscoveredTarget d => new(EntryMode.Snapshot, d.Provider, SourceKind(d.Source), d),
        _ => throw new ArgumentException(nameof(p))
    };

    static string EntryName(EntryPage page) => page.Mode switch
    {
        EntryMode.Pipe => ConnectionText("Named pipe", "命名管道"),
        EntryMode.Ssh => "SSH",
        EntryMode.Tls => ConnectionText("Mutual TLS", "双向 TLS"),
        EntryMode.Bridge => ProviderName(page.Provider),
        EntryMode.Import => ConnectionText("Discover / Import JSON", "发现 / 导入 JSON"),
        _ => ConnectionText("Review endpoint", "核对端点")
    };

    void SelectSource(EntryPage page)
    {
        if (!IsActiveWorkspace || Saving) return;
        Removing = false;
        SourcePage = page;
        var title = page.Mode == EntryMode.Ssh ? "SSH · OpenSSH" : EntryName(page);
        if (editing != null) title = $"{Words.ManageConnection} · {title}";
        if (page.Mode == EntryMode.Import)
        {
            ShowConnection(new(ConnectionStep.Endpoint, title, () => new MetadataPicker(this, page.Kind), 680, 636));
            return;
        }
        var selection = new Signal<SocketKind>(page.Kind);
        var product = page.Mode == EntryMode.Bridge ? ProductFor(page.Provider) : null;
        ShowConnection(new(ConnectionStep.Endpoint, title, () => new EndpointEditor(this, page, editing, selection),
            editing != null && product != null ? 650 : 568, 636, product?.Mark, product == null ? null : () => selection.Value.ToString()));
    }

    // The first API opens in the endpoint editor. Kubernetes and containerd
    // have their own setup pages and never change the socket kind.
    sealed record ProductPreset(EngineProvider Provider, ImageSource Mark, SocketKind Default = SocketKind.Docker,
        bool ChooseEngine = false, bool Containerd = false, bool Kubernetes = false)
    {
        public string Apis => Default + (ChooseEngine ? " / Podman" : "") +
            (Containerd ? " / containerd" : "") + (Kubernetes ? " / Kubernetes" : "");
    }

    static readonly ProductPreset[] Products = [
        new(EngineProvider.DockerDesktop, ConnectionMarks.Docker, Kubernetes: true),
        new(EngineProvider.Kiri, ConnectionMarks.Kiri, Kubernetes: true),
        new(EngineProvider.Colima, ConnectionMarks.Colima, Containerd: true, Kubernetes: true),
        new(EngineProvider.OrbStack, ConnectionMarks.OrbStack, Kubernetes: true),
        new(EngineProvider.PodmanMachine, ConnectionMarks.Podman, SocketKind.Podman),
        new(EngineProvider.RancherDesktop, ConnectionMarks.Rancher, Containerd: true, Kubernetes: true),
        new(EngineProvider.Lima, ConnectionMarks.Lima, ChooseEngine: true, Containerd: true),
        new(EngineProvider.Wsl, ConnectionMarks.Linux, ChooseEngine: true)
    ];

    static ProductPreset ProductFor(EngineProvider provider) => Products.Single(p => p.Provider == provider);

    ConnectionType[] Providers()
    {
        ConnectionType Local(SocketKind kind, ImageSource mark) =>
            new(kind.ToString(), $"source-{kind}", () =>
            {
                DraftKind = kind;
                ShowConnection(new(ConnectionStep.Socket, kind.ToString(), SocketEditor, 528, 470, mark));
            }, mark);
        return [
            new("Kubernetes", "import", OpenImport, ConnectionMarks.Kubernetes),
            Local(SocketKind.Docker, ConnectionMarks.Docker),
            Local(SocketKind.Podman, ConnectionMarks.Podman),
            new("containerd", "source-containerd", () => OpenNativeEditor(null, false, Access.Containerd), ConnectionMarks.Containerd),
            new("CRI / CRI-O", "native-add", () => OpenNativeEditor(null, false), ConnectionMarks.Cri, ReadOnly: true),
#if !FOREHOLD_WEB
            new("Apple container", "source-apple", () => OpenNativeEditor(null, false, Access.Apple), ConnectionMarks.Apple)
#endif
        ];
    }

    ConnectionType[] Transports()
    {
        ConnectionType Remote(EntryMode mode, VectorPath icon) =>
            new(EntryName(new(mode)), $"source-{mode}", () => SelectSource(new(mode)), Icon: icon);

        return [
            Remote(EntryMode.Ssh, I.WindowConsole20Regular),
            Remote(EntryMode.Tls, I.LockClosed20Regular),
            Remote(EntryMode.Pipe, I.PlugConnected20Regular),
            Remote(EntryMode.Import, I.Folder20Regular)
        ];
    }
}
