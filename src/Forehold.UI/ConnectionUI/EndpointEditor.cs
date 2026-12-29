using System.Globalization;
using Forehold.Connections;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    const string PipePrefix = "npipe:////./pipe/";
    static string WordsForCertificate => ConnectionText("Client certificate", "客户端证书");
    static string WordsForKey => ConnectionText("Client key", "客户端密钥");
    static string IdentityLabel => ConnectionText("Identity file (optional)", "身份文件（可选）");

    sealed partial class EndpointEditor(Shell shell, EntryPage page, Profile? old, Signal<SocketKind> selection) : Component
    {
        SocketKind Kind { get => selection.Value; set => selection.Value = value; }
        [State] private partial string Alias { get; set; } = old?.Label ?? "";
        [State] private partial bool Prod { get; set; } = old?.Production == true;
        [State] private partial string Address { get; set; } = old?.Target switch
        {
            DiscoveredTarget d => d.Endpoint,
            PipeTarget pipe => pipe.Name,
            TlsTarget tls => tls.Origin,
            DockerSshTarget ssh => ssh.Host,
            PodmanSshTarget ssh => ssh.Host,
            _ => ""
        };
        [State] private partial string User { get; set; } = old?.Target switch
        {
            PodmanSshTarget ssh => ssh.User, DockerSshTarget ssh => ssh.User, _ => ""
        };
        [State] private partial string Port { get; set; } = (old?.Target switch
        {
            PodmanSshTarget ssh => ssh.Port, DockerSshTarget ssh => ssh.Port, _ => 22
        }).ToString(CultureInfo.InvariantCulture);
        [State] private partial string Socket { get; set; } = (old?.Target as PodmanSshTarget)?.RemoteSocket ?? "";
        [State] private partial string Identity { get; set; } = page.Reference?.IdentityFile ?? (old?.Target as PodmanSshTarget)?.IdentityFile ?? "";
        [State] private partial string Ca { get; set; } = (page.Reference?.Tls ?? old?.Target as TlsTarget)?.CaFile ?? "";
        [State] private partial string Cert { get; set; } = (page.Reference?.Tls ?? old?.Target as TlsTarget)?.CertificateFile ?? "";
        [State] private partial string KeyPath { get; set; } = (page.Reference?.Tls ?? old?.Target as TlsTarget)?.KeyFile ?? "";
        [State] private partial string Instance { get; set; } = page.Reference?.Name ?? ProviderName(page.Provider);

        TlsTarget Tls(string origin) => new(origin, Ca, Cert, KeyPath) { Kind = Kind };

        ProfileTarget BuildTarget()
        {
            if (Kind is not (SocketKind.Docker or SocketKind.Podman)) throw new ArgumentException();
            switch (page.Mode)
            {
                case EntryMode.Pipe:
                    return new PipeTarget(Address.StartsWith(PipePrefix, StringComparison.Ordinal)
                        ? Address[PipePrefix.Length..] : Address) { Kind = Kind };
                case EntryMode.Ssh:
                    if (!int.TryParse(Port, NumberStyles.None, CultureInfo.InvariantCulture, out var port))
                        throw new ArgumentException();
                    return Kind == SocketKind.Docker ? new DockerSshTarget(Address, User, port) :
                        new PodmanSshTarget(Address, User, port, Socket, Identity == "" ? null : Identity);
                case EntryMode.Tls:
                    return Tls(Address);
                case EntryMode.Bridge:
                    var endpoint = Address.StartsWith('/') ? "unix://" + Address : Address;
                    bool machine = page.Provider == EngineProvider.PodmanMachine;
                    bool forwarded = machine && endpoint.StartsWith("ssh://", StringComparison.Ordinal);
                    if (!forwarded && Identity != "") throw new ArgumentException();
                    var source = Kind == SocketKind.Docker ? EngineSource.LocalDocker :
                        forwarded ? EngineSource.PodmanConnection : EngineSource.LocalPodman;
                    if (page.Reference is { } saved && saved.Source == source && saved.Endpoint == endpoint)
                        return saved with { Name = Instance.Trim(), IdentityFile = Identity == "" ? null : Identity };
                    return new DiscoveredTarget(source, Instance.Trim(), endpoint, page.Provider, EnginePrivilege.Unknown,
                        IdentityFile: Identity == "" ? null : Identity);
                case EntryMode.Snapshot when page.Reference is { } d:
                    if (d.Resolve().Target is not (null or TlsTarget)) return d;
                    return d with { Tls = Ca == "" && Cert == "" && KeyPath == "" ? null :
                        Tls("https" + d.Endpoint[d.Endpoint.IndexOf(':')..]) };
                default: throw new ArgumentException();
            }
        }

        async Task Save()
        {
            if (!IsMounted || shell.Saving || shell.editing != old || shell.SourcePage != page) return;
            Profile? profile = null;
            if (!shell.Removing)
            {
                try
                {
                    var label = Alias.Trim();
                    profile = new(old?.Id ?? Guid.NewGuid(), "", null, BuildTarget(),
                        label == "" ? null : label, Prod, old?.PreferredNamespace);
                    if (!SafeReference(profile)) throw new ArgumentException();
                }
                catch (ArgumentException)
                {
                    shell.FormError = ConnectionText("Check the API, address, port (1–65535) and absolute file paths.",
                        "请检查 API、地址、端口（1–65535）以及文件绝对路径。");
                    return;
                }
            }
            await shell.PersistProfile(old, profile);
        }

        static Node Field(string id, string label, Func<string> read, Action<string> set, string hint = "", int max = 1024) =>
            TextField(read, set).Header(label).Placeholder(hint).MaxLength(max).AlignSelf(Align.Stretch).TestId(id);

        Node ApiChoice() => RadioRow("API", group => [group.RadioButton("Docker", () => Kind == SocketKind.Docker, () => Kind = SocketKind.Docker)
                .TestId("api-docker"),
            group.RadioButton("Podman", () => Kind == SocketKind.Podman, () => Kind = SocketKind.Podman)
                .TestId("api-podman")]);

        Node PemFiles() => Column(
            Text(ConnectionText("Trusted local PEM files. Enter paths only.", "请仅填写可信本机 PEM 文件的路径。")).Wrap(),
            Field("ca", "CA", () => Ca, v => Ca = v),
            Field("certificate", WordsForCertificate, () => Cert, v => Cert = v),
            Field("key", WordsForKey, () => KeyPath, v => KeyPath = v)).Gap(10);

        Node ImportButton() => Button(ConnectionText("Import JSON", "导入 JSON"),
            () => shell.SelectSource(new(EntryMode.Import, Kind: Kind))).TestId("import-metadata");

        Node Snapshot(DiscoveredTarget d)
        {
            bool tls = d.Resolve().Target is null or TlsTarget;
            return Column(Title(SourceKind(d.Source).ToString()), Evidence(d),
                tls && d.SkipTlsVerify == true ? Text(ConnectionText("Cannot connect with verification disabled.",
                    "禁用验证时无法连接。")).Wrap().Color(ThemeColors.Critical) : tls ? PemFiles() : Row(),
                ImportButton().AlignSelf(Align.Start)).Gap(10);
        }

        Node Bridge()
        {
            var provider = page.Provider;
            bool machine = provider == EngineProvider.PodmanMachine;
            var product = ProductFor(provider);
            string hint = provider switch
            {
                EngineProvider.RancherDesktop => ConnectionText("Check the active engine, Moby or containerd.",
                    "请核对当前使用的引擎是 Moby 还是 containerd。"),
                EngineProvider.Colima => ConnectionText("Check the Colima profile and its Docker or containerd endpoint.",
                    "请核对 Colima 配置档和对应的 Docker 或 containerd 端点。"),
                EngineProvider.DockerDesktop => ConnectionText("Check the desktop-linux or desktop-windows context.",
                    "请核对 desktop-linux 或 desktop-windows 上下文。"),
                EngineProvider.Kiri => ConnectionText("For k3s, import a kubeconfig.", "如需连接 k3s，请导入 kubeconfig。"),
                EngineProvider.OrbStack => ConnectionText("Use the OrbStack socket on macOS.", "请使用 macOS 上的 OrbStack 套接字。"),
                EngineProvider.Lima => ConnectionText("Check the forwarded socket for this instance.", "请核对此实例转发的套接字。"),
                EngineProvider.Wsl => ConnectionText("Use the exposed endpoint for the selected distribution.", "请使用所选发行版已暴露的端点。"),
                _ => ConnectionText("Check rootless vs rootful and the UID. SSH requires Linux or macOS.", "请核对用户权限和 UID。SSH 需要 Linux 或 macOS。")
            };
            return Column(
                Show(() => product.ChooseEngine, ApiChoice),
                Text(hint + ConnectionText(" Connecting may wake the VM.", "连接可能唤醒虚拟机。")).Wrap().Color(Muted),
                Row(ImportButton(), Spacer(),
                    Show(() => old == null && (product.Kubernetes || product.Containerd), () =>
                        Caption(ConnectionText("Switch API", "切换 API"))),
                    Show(() => old == null && product.Kubernetes, () =>
                        Button("Kubernetes", shell.OpenImport).ToolTip(Words.ImportKubeconfig).TestId("vm-kube")),
                    Show(() => old == null && product.Containerd, () =>
                        Button("containerd", () => shell.OpenNativeEditor(null, false, Access.Containerd)).TestId("vm-native")))
                    .Gap(8).AlignItems(Align.Center),
                Field("instance", ConnectionText("Instance / profile", "实例或配置档"), () => Instance, v => Instance = v, max: 128),
                Field("address", machine ? "SSH / Unix / npipe" : "Unix / npipe", () => Address, v => Address = v,
                    machine ? "ssh://user@host:22/run/user/1000/podman/podman.sock" : "unix:///…"),
                Show(() => machine, () => Field("identity", IdentityLabel, () => Identity, v => Identity = v))).Gap(8);
        }

        Node Fields() => page.Mode switch
        {
            EntryMode.Bridge => Bridge(),
            EntryMode.Snapshot => Snapshot(page.Reference!),
            EntryMode.Ssh => Column(ApiChoice(),
                Row(Field("address", ConnectionText("Host", "主机"), () => Address, v => Address = v, "host", 253).Grow(),
                    Field("port", ConnectionText("Port", "端口"), () => Port, v => Port = v, "22", 5).Width(104)).Gap(8),
                Field("user", ConnectionText("User", "用户名"), () => User, v => User = v, max: 253),
                Show(() => Kind == SocketKind.Podman, () => Column(
                    Field("remote-socket", ConnectionText("Remote socket (Linux / macOS client)", "远程套接字（Linux / macOS 客户端）"), () => Socket, v => Socket = v,
                        "/run/user/1000/podman/podman.sock", 103),
                    Field("identity", IdentityLabel, () => Identity, v => Identity = v)).Gap(10),
                    () => Caption("docker system dial-stdio"))).Gap(10),
            EntryMode.Tls => Column(ApiChoice(),
                Field("address", "HTTPS", () => Address, v => Address = v, "https://host:2376"), PemFiles()).Gap(10),
            _ => Column(Title("Windows · npipe"), ApiChoice(),
                Field("address", ConnectionText("Local pipe", "本机管道"), () => Address, v => Address = v,
                    "npipe:////./pipe/docker_engine")).Gap(10)
        };

        protected override Node Build() => Column(ScrollView(Column(
            Text(ConnectionText("Verify the engine host. This connection supports writes, live logs and terminals.",
                "请核对引擎主机。连接后可执行写入、采集实时日志和打开终端。"))
                .Wrap().Color(Muted).TestId("endpoint-policy"),
            Fields(),
            Field("alias", Words.DisplayName, () => Alias, v => Alias = v, max: 80),
            CheckBox(Words.MarkAsProduction, () => Prod, v => Prod = v),
            Show(() => old != null, () => Text(Words.DisconnectWarning).Wrap().Color(Muted)))
            .Gap(12).Padding(start: 24, end: 24, bottom: 16)).Grow(),
            HRule(), Column(
                Show(() => shell.FormError != "", () => Text(() => shell.FormError).Wrap().Color(ThemeColors.Critical)),
                Show(() => shell.Removing && old != null, () => Column(
                    Text($"{Name(old!)} · {Description(old!)}").Wrap(),
                    Text(Words.RemoveConnectionWarning).Wrap().Color(ThemeColors.Critical),
                    Row(Spacer(), Button(Words.Cancel, () => shell.Removing = false),
                        AccentButton(Words.ConfirmRemoval, Save).TestId("confirm-remove")).Gap(8)).Gap(6),
                    () => Row(Show(() => old != null, () => SubtleButton(Words.RemoveConnection, () => shell.Removing = true)
                            .Foreground(ThemeColors.Critical).TestId("remove")),
                        Spacer(), Button(Words.Cancel, shell.CancelConnection),
                        AccentButton(Words.Save, Save).TestId("save")).Gap(8)))
                .Gap(8).Padding(18, 12));
    }
}
