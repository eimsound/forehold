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

    static string NativeAddress(Profile p, NativeBinding binding) =>
#if FOREHOLD_WEB
        $"{binding.Key} · {Description(p)}";
#else
        $"{ScopeText(binding)} · {p.LocalPath}" + (binding.Tool == "" ? "" : $" · {binding.Tool}");
#endif

    internal Node NativeWorkspace(Profile p) => Column(
        Row(Glyph(I.Server20Regular),
            Column(Title(p.Label ?? ApiName(p)), Dynamic(() => Native is { } session
                ? Caption(NativeAddress(p, session.Binding)).ToolTip(NativeAddress(p, session.Binding))
                : null)).Grow().Gap(2),
            Pill(Words.ReadOnly),
            Show(() => p.Target is SocketTarget { Kind: SocketKind.Containerd }, () =>
                Button("nerdctl compose", OpenNodeCompose).Enabled(() => NativeLease != null && !NativeBusy)
                    .ToolTip("nerdctl compose").TestId("node-compose")),
            Show(() => NativeData != null && window.Size.Width >= 980,
                () => Caption(Words.SnapshotAt(NativeData!.At.ToString("HH:mm:ss")))),
            Show(() => Native != null, () => Dynamic(() => NativeBusy
                ? Button(Words.CancelRead, DisconnectActive).TestId("native-cancel-read")
                : ActionIcon(I.ArrowSync20Regular, Words.RefreshList, () =>
                {
                    if (Native is { } current) _ = LoadNative(current, false);
                }).TestId("native-refresh"))),
            ActionIcon(I.Edit20Regular, Words.EditConnection, () => ManageProfile(p))
                .Enabled(() => !NativeBusy).TestId("native-edit"))
            .Height(52).Padding(16, 0).Gap(10).AlignItems(Align.Center), HRule(),
        Dynamic(() =>
        {
            if (Native is not { } session)
#if FOREHOLD_WEB
                return new NativeConsent(this, p).Grow();
#else
                return new NativeConsent(this, p, SuggestedScope == "" ? p.PreferredNamespace ?? "" : SuggestedScope).Grow();
#endif
            if (!SameConnection(session.Binding.Profile, p)) return Center(Text(Words.ReconnectRequired));
            return Column(Dynamic(() => NativeData is { } snapshot ? new NativeBrowser(this, session, snapshot).Grow()
                    : Center(ProgressRing().AccessibleName(Words.Loading), Text(Words.Loading))),
                HRule(), Row(Glyph(I.Info20Regular, 16), Text(ScopeWarning).Wrap().Grow().FontSize(12))
                    .AlignItems(Align.Center).Gap(8).Foreground(Muted).Padding(16, 6),
                Show(() => Dock, ActivityDock)).Grow();
        })).Grow();
}
