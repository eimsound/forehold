using Forehold.Connections;
using Forehold.Nodes;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    static string ScopeWarning => LocalText(
        "Ports and reachability are unknown. VM loopback belongs to the guest. No forwarding. Access may wake a VM.",
        "端口和可达性未知。虚拟机回环地址属于来宾系统。不会转发端口。访问可能唤醒虚拟机。");

    static string ReadText(ReadState state) => state switch
    {
        ReadState.Available => Words.Ready,
        ReadState.Denied => Words.AccessDenied,
        ReadState.Unavailable => Words.StateUnavailable,
        ReadState.Unsupported => Words.Unsupported,
        ReadState.Missing => Words.StateMissing,
        ReadState.TimedOut => Words.CanceledOrTimedOut,
        ReadState.InvalidResponse => Words.ResponseUnverified,
        _ => Words.Failed
    };

    internal Node NativeWorkspace(Profile p) => Column(
        Row(Glyph(I.Server20Regular), Title(p.Label ?? ApiName(p)).Grow(),
            Show(() => p.Production, () => Pill(Words.Production)), Pill(Words.ReadOnly),
            Show(() => p.Target is SocketTarget { Kind: SocketKind.Containerd }, () =>
                Button("nerdctl compose", OpenNodeCompose).Enabled(() => NativeLease != null && !NativeBusy)
                    .ToolTip(Words.ConnectHint).TestId("node-compose")),
            ActionIcon(I.Edit20Regular, Words.EditConnection, () => ManageProfile(p))
                .Enabled(() => !NativeBusy).TestId("native-edit"))
            .Height(44).Padding(16, 0).Gap(10).AlignItems(Align.Center), HRule(),
        Dynamic(() =>
        {
            if (Native is not { } session)
#if FOREHOLD_WEB
                return new NativeConsent(this, p).Grow();
#else
                return new NativeConsent(this, p, SuggestedScope == "" ? p.PreferredNamespace ?? "" : SuggestedScope).Grow();
#endif
            var binding = session.Binding;
            if (!SameConnection(binding.Profile, p)) return Center(Text(Words.ReconnectRequired));
#if FOREHOLD_WEB
            var address = $"{binding.Key} · {Description(p)}";
#else
            var address = $"{DriverName(binding.Mode)}   ·   {ScopeText(binding)}   ·   {p.LocalPath}" +
                (binding.Tool == "" ? "" : $"   ·   {binding.Tool}");
#endif
            return Column(Row(Title(address).ToolTip(address).Grow(),
                    Show(() => NativeData != null, () => Caption(Words.SnapshotAt(NativeData!.At.ToString("HH:mm:ss")))),
                    Show(() => !NativeBusy, () => ActionIcon(I.ArrowSync20Regular, Words.RefreshList,
                        () => _ = LoadNative(session, false)).TestId("native-refresh")),
                    Show(() => NativeBusy, () => Button(Words.CancelRead, DisconnectActive).TestId("native-cancel-read")))
                    .AlignItems(Align.Center).Padding(14, 6).Gap(8).Background(Side),
                HRule(), Dynamic(() => NativeData is { } snapshot ? new NativeBrowser(this, session, snapshot).Grow()
                    : Center(Text(Words.Loading))),
                HRule(), Text(ScopeWarning).Wrap().Color(Muted).FontSize(12).Padding(14, 5),
                Show(() => Dock, ActivityDock)).Grow();
        })).Grow();
}
