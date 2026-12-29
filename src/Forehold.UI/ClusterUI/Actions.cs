using System.Collections.Immutable;
using Forehold.Desktop.Cluster;
using Forehold.Hosting;
using KState = Forehold.Clusters.State;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    [State] internal partial string Parameter { get; set; } = "";
    [State] internal partial bool ConfirmZero { get; set; }
    [State] internal partial ScaleReview? Plan { get; set; }
    [State] internal partial ImmutableList<ForwardTarget> Targets { get; set; } = [];
    [State] internal partial ForwardHandle[] Forwards { get; set; } = [];
    [State] internal partial bool Dispatching { get; set; }

#if FOREHOLD_WEB
    static uint? LocalPort => 0;
#else
    [State] internal partial string LocalPortText { get; set; } = "";
    uint? LocalPort => ParseLocalPort(LocalPortText);

    internal static uint? ParseLocalPort(string text)
    {
        if (text.Length == 0) return 0;
        return text.Length <= 5 && text.All(char.IsAsciiDigit) && ushort.TryParse(text, out var port) && port > 0
            ? port : null;
    }

    Node LocalBinding(ResourceItem item) => Column(
        Row(Text(Chinese ? "本机端口" : "Local port").Width(82),
            TextField(() => LocalPortText, value =>
            {
                if (LocalPortText == value) return;
                LocalPortText = value;
                Targets = [];
            }).Placeholder(Chinese ? "留空自动分配" : "Automatic if empty").MaxLength(10).Grow().TestId("local-port"))
            .AlignItems(Align.Center).Gap(8).Enabled(() => CanPreview(item)),
        Text(() => LocalPort switch
        {
            null => Chinese ? "请输入 1–65535 的端口号，或留空。" : "Enter a port from 1 to 65535 or leave empty.",
            0 => Words.LoopbackWarning,
            var port => Chinese ? $"将监听 127.0.0.1:{port}。其他本地进程也能访问。"
                : $"Listens on 127.0.0.1:{port}. Other local processes can connect."
        }).Wrap().FontSize(12).Color(() => LocalPort == null ? ThemeColors.Critical : Muted)).Gap(6);
#endif

    void ResetForward()
    {
        Targets = [];
#if !FOREHOLD_WEB
        LocalPortText = "";
#endif
    }

    bool CanPreview(ResourceItem item)
    {
        _ = AgeVersion;
        return !Inspecting && !Dispatching && DetailResult == null && Snapshot is { IsStale: false, Value: { } page }
            && page.Contains(item) && item.Revision != "" && item.Uid != "";
    }

    Node Parameters(ResourceItem item, bool scale)
    {
        bool ValidParameter() => int.TryParse(Parameter, out var n) &&
            (scale ? n >= 0 : n is > 0 and <= 65535 && LocalPort != null);
        async Task PreviewAction()
        {
            if (!CanPreview(item) || !ValidParameter() || Browser is not { } owner) return;
            var value = int.Parse(Parameter);
            ConfirmZero = false;
            Plan = null;
            Targets = [];
            if (scale)
            {
                await InspectObject(_ => owner.PreviewScaleAsync(item, value), r =>
                {
                    if (r.State == KState.Ok && Parameter == value.ToString()) Plan = r.Value;
                });
                if (!Options.ConfirmChanges && Plan is { } plan && CanPreview(item))
                {
                    ConfirmZero = value == 0;
                    await Submit(plan);
                }
            }
            else
            {
                var requested = (Parameter, LocalPort);
                await InspectObject(_ => owner.ResolveAsync(item, (uint)value), r =>
                {
                    if (r.State != KState.Ok || requested != (Parameter, LocalPort)) return;
                    Targets = r.Value!;
                    if (Targets.Count == 0) DetailError = Words.NoEligibleTargetPods;
                });
            }
        }
        var fields = Row().AlignItems(Align.Center).Gap(8).Enabled(() => CanPreview(item));
        if (!scale)
            fields.Add(Text(item.Type.Projection == Projection.Service ? Words.ServicePort : Words.RemotePort).Width(82));
        fields.Add(TextField(() => Parameter, v =>
        {
            if (Parameter == v) return;
            Parameter = v;
            Plan = null;
            Targets = [];
            ConfirmZero = false;
        }).Placeholder(scale ? Words.Replicas : "").MaxLength(10).Grow().TestId("parameter"));
        fields.Add(Button(() => scale ? Options.ConfirmChanges ? Words.DryRun : Words.Scale : Words.ResolveTarget, PreviewAction)
            .Enabled(ValidParameter).ToolTip(scale ? LocalText("Enter zero or more replicas", "请输入非负副本数") :
                LocalText("Enter a port between 1 and 65535", "请输入 1 到 65535 之间的端口")).TestId("preview-action"));
        return Column(fields,
            Show(() => !Inspecting && !CanPreview(item), () => Text(Words.RequireUidAndVersion).Wrap().Color(Muted).FontSize(12)))
            .Gap(6);
    }

    static string Identity(ObjectIdentity obj) => $"{obj.Kind} {obj.Namespace}/{obj.Name} · UID {obj.Uid}";

    Node ScalePanel(ResourceItem item) => ScrollView(Column(Dynamic(() => ScaleStatus(item)), Parameters(item, true),
        Dynamic(() => Plan is { } plan ? Column(HRule(), Title(Words.ConfirmScaling),
            Text($"{Words.Session} · {Browser?.Lease.Generation}").Wrap(), Text(Identity(plan.Target)).Wrap(), Text(Words.PlanRevision(plan.Revision)).Wrap(),
            Text(Words.ScalePreview(plan.Before, plan.Requested, plan.Server)).Wrap(),
            Caption(Words.ExpiresAt(plan.ExpiresAt.LocalDateTime.ToString("HH:mm:ss"))),
            Show(() => plan.Requested == 0, () => CheckBox(Words.ConfirmZero, () => ConfirmZero,
                value => ConfirmZero = value).TestId("zero")),
            AccentButton(Words.ConfirmSubmission, () => Submit(plan)).TestId("submit")
                .Enabled(() => CanPreview(item) && (plan.Requested != 0 || ConfirmZero))).Gap(12) : null))
        .Gap(12).Padding(14)).Grow();

    async Task Submit(ScaleReview plan)
    {
        if (Browser is not { } owner || !ReferenceEquals(plan, Plan) || Dispatching || !Live(owner)) return;
        var label = $"{ConnectionLabel(owner.Lease)} · {owner.Lease.Generation:N} · {Identity(plan.Target)} → {plan.Requested}";
        Dispatching = true;
        Plan = null;
        try
        {
            var receipt = await ClusterBrowser.ScaleReceipt.SubmitAsync(owner, plan, ConfirmZero);
            if (Live(owner)) LastScale = receipt;
            var result = receipt.Outcome;
            var message = result.State switch
            {
                KState.Submitted => Words.ScaleAccepted,
                KState.Uncertain => Words.SubmissionUnknown,
                _ => Problem(result.State)
            };
            Notice = Words.VerifyUid(label, message);
        }
        catch { Notice = Words.SubmissionUnconfirmed(label); }
        finally
        {
            Dispatching = false;
            if (Live(owner)) { AgeVersion++; UpdateTasks(); }
        }
    }

    Node PortPanel(ResourceItem item) => Column(
#if !FOREHOLD_WEB
        LocalBinding(item),
#endif
        Parameters(item, false),
#if FOREHOLD_WEB
        Text(ServerLoopback).Wrap().Color(Muted),
#endif
        List(() => Targets, t => t, t => Column(HRule(), Text($"{Identity(t.Source)} · {Words.Port} {t.Port}").Wrap(),
            Text($"→ {Identity(t.Pod)} · {Words.RemotePort} {t.Remote}").Wrap(),
            Text(t.Evidence == null ? Words.NoAdditionalEvidence : Words.ForwardEvidence(Identity(t.Evidence))).Wrap().Color(Muted),
            AccentButton(Words.ConfirmForwarding, () => Start(item, t)).Enabled(() => CanPreview(item)).TestId("start-forward"))
            .Padding(4, 8).Gap(7)).Grow()).Padding(14).Gap(10).Grow();

    async Task Start(ResourceItem item, ForwardTarget target)
    {
        if (Browser is not { } owner || !Live(owner) || CurrentItem != item || Panel != ObjectTab.Forward ||
            !CanPreview(item) || LocalPort is not { } local || !Targets.Any(t => ReferenceEquals(t, target))) return;
        Dispatching = true;
        ResetForward();
        try
        {
            var (state, handle) = await owner.StartForwardAsync(target, local);
            if (!Live(owner)) return;
            if (state == KState.Ok && handle != null) Forwards = [.. Forwards, handle];
            else Notice = Problem(state);
        }
        catch { if (Live(owner)) Notice = Words.ForwardFailed; }
        finally
        {
            Dispatching = false;
            if (Live(owner)) { AgeVersion++; UpdateTasks(); }
        }
    }

    async Task Stop(ForwardHandle handle)
    {
        if (Browser is not { } owner || handle.Generation != owner.Lease.Generation || !Live(owner)) return;
        try
        {
            var state = await owner.StopForwardAsync(handle);
            if (!Live(owner)) return;
            if (state is KState.Stopped or KState.Missing or KState.Interrupted)
                Forwards = [.. Forwards.Where(h => h != handle)];
            else Notice = Problem(state);
        }
        catch { if (Live(owner)) Notice = Words.StopUnverified; }
        finally { UpdateTasks(); }
    }

    Node ForwardStrip() => Show(() => Forwards.Length != 0, () => Column(HRule(),
#if FOREHOLD_WEB
        Row(Caption(Chinese ? "服务器端口转发记录" : "Server forwarding history"), Spacer(),
            SubtleButton(Words.CheckStatus, CheckServerForwards)).AlignItems(Align.Center),
#else
        Row(Caption(Words.ForwardingHistory), Spacer(),
            SubtleButton(Words.CheckStatus, () =>
            {
                var running = tasks.Snapshot().Where(t => t.Generation == Browser?.Lease.Generation &&
                    t.ProfileId == Target?.Id && t.State is Outcome.Running or Outcome.CancelRequested)
                    .Select(t => t.Target).ToHashSet();
                Forwards = [.. Forwards.Where(h => running.Contains($"forward 127.0.0.1:{h.LocalPort}"))];
                UpdateTasks();
            })).AlignItems(Align.Center),
#endif
        List(() => Forwards, h => h, h => Row(Title($"{h.Address}:{h.LocalPort}"),
#if FOREHOLD_WEB
            ForwardLink(h),
#endif
            Caption($"→ {h.Target.Pod.Namespace}/{h.Target.Pod.Name}:{h.Target.Remote}").Grow(),
            Button(Words.Stop, () => Stop(h)).TestId("stop-forward")).Height(36).Gap(10).AlignItems(Align.Center))
            .ItemExtent(36).Height(() => Math.Min(Forwards.Length, 3) * 36)).Padding(12, 4));
}
