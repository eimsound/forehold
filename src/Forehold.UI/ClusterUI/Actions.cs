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
        var label = scale ? Words.Replicas : item.Type.Projection == Projection.Service ? Words.ServicePort : Words.RemotePort;
        var hint = scale ? Local("Enter zero or more replicas", "请输入非负副本数") :
            Local("Enter a port between 1 and 65535", "请输入 1 到 65535 之间的端口");
        int? Number() => Parameter.All(char.IsAsciiDigit) && int.TryParse(Parameter, out var n) &&
            (scale || n is > 0 and <= 65535) ? n : null;
        bool ValidParameter() => Number() != null && (scale || LocalPort != null);
        void Change(string value)
        {
            if (Parameter == value) return;
            Parameter = value;
            Plan = null;
            Targets = [];
            ConfirmZero = false;
            DetailError = "";
        }
        int? Replicas() => Parameter != "" ? Number() :
            item.Desired is >= 0 and <= int.MaxValue and var count ? (int)count : null;
        Node Step(int delta) => ActionIcon(delta > 0 ? I.Add20Regular : I.Subtract20Regular,
            delta > 0 ? Local("Add one replica", "增加一个副本") : Local("Remove one replica", "减少一个副本"),
            () =>
            {
                if (Replicas() is { } count && (delta > 0 ? count < int.MaxValue : count > 0))
                    Change((count + delta).ToString());
            }).Enabled(() => delta > 0 ? Replicas() < int.MaxValue : Replicas() > 0)
            .TestId(delta > 0 ? "replicas-more" : "replicas-less");
        async Task PreviewAction()
        {
            if (!CanPreview(item) || !ValidParameter() || Number() is not { } value || Browser is not { } owner) return;
            var requested = (Parameter, LocalPort);
            ConfirmZero = false;
            Plan = null;
            Targets = [];
            if (scale)
            {
                await InspectObject(_ => owner.PreviewScaleAsync(item, value), r =>
                {
                    if (r.State == KState.Ok && Parameter == requested.Parameter) Plan = r.Value;
                });
                if (!Options.ConfirmChanges && Plan is { } plan && CanPreview(item))
                {
                    ConfirmZero = value == 0;
                    await Submit(plan);
                }
            }
            else
            {
                await InspectObject(_ => owner.ResolveAsync(item, (uint)value), r =>
                {
                    if (r.State != KState.Ok || requested != (Parameter, LocalPort)) return;
                    Targets = r.Value!;
                    if (Targets.Count == 0) DetailError = Words.NoEligibleTargetPods;
                });
            }
        }
        var fields = Row(Text(label).Width(82)).AlignItems(Align.Center).Gap(6).Enabled(() => CanPreview(item));
        if (scale) fields.Add(Step(-1));
        fields.Add(TextField(() => Parameter, Change).AccessibleName(label)
            .Placeholder(scale ? item.Desired?.ToString() ?? "—" : "").MaxLength(10).Grow().TestId("parameter"));
        if (scale) fields.Add(Step(1));
        fields.Add(Button(() => scale ? Options.ConfirmChanges ? Words.DryRun : Words.Scale : Words.ResolveTarget, PreviewAction)
            .Enabled(ValidParameter).ToolTip(hint).TestId("preview-action"));
        return Column(fields,
            Show(() => Parameter.Length > 0 && Number() == null,
                () => Text(hint).Wrap().Color(ThemeColors.Critical).FontSize(12).TestId("parameter-error")),
            Show(() => !Inspecting && !Dispatching && !CanPreview(item),
                () => Text(Words.RequireUidAndVersion).Wrap().Color(Muted).FontSize(12)))
            .Gap(6);
    }

    static string Identity(ObjectIdentity obj) => $"{obj.Kind} {obj.Namespace}/{obj.Name} · UID {obj.Uid}";

    Node ScalePanel(ResourceItem item) => ScrollView(Column(Dynamic(() => ScaleStatus(item)),
        Show(() => item.Desired != null, () => Row(
            Caption($"{Words.Desired} {item.Desired}"), Caption($"{Words.Ready} {item.Ready?.ToString() ?? "—"}"),
            Caption($"{Words.Available} {item.Available?.ToString() ?? "—"}")).Gap(16).TestId("replicas-current")),
        Parameters(item, true),
        Dynamic(() => Plan is { } plan ? PageEntrance(Column(HRule(), Title(Words.ConfirmScaling),
            Text($"{Words.Session} · {Browser?.Lease.Generation}").Wrap(), Text(Identity(plan.Target)).Wrap(), Text(Words.PlanRevision(plan.Revision)).Wrap(),
            Text(Words.ScalePreview(plan.Before, plan.Requested, plan.Server)).Wrap(),
            Caption(Words.ExpiresAt(plan.ExpiresAt.LocalDateTime.ToString("HH:mm:ss"))),
            Show(() => plan.Requested == 0, () => CheckBox(Words.ConfirmZero, () => ConfirmZero,
                value => ConfirmZero = value).TestId("zero")),
            AccentButton(Words.ConfirmSubmission, () => Submit(plan)).TestId("submit")
                .Enabled(() => CanPreview(item) && (plan.Requested != 0 || ConfirmZero))).Gap(12)) : null))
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
        Show(() => Targets.Count != 0, () => Text(() => $"{Words.Target} · {Words.ItemCount(Targets.Count)}")
            .FontSize(12).Color(Muted).TestId("forward-target-count")),
        List(() => Targets, t => t, t => Column(HRule(), Text($"{Identity(t.Source)} · {Words.Port} {t.Port}").Wrap(),
            Text($"→ {Identity(t.Pod)} · {Words.RemotePort} {t.Remote}").Wrap(),
            Text(t.Evidence == null ? Words.NoAdditionalEvidence : Words.ForwardEvidence(Identity(t.Evidence))).Wrap().Color(Muted),
            AccentButton(Words.ConfirmForwarding, () => Start(item, t)).Enabled(() => CanPreview(item)).TestId("start-forward"))
            .Padding(4, 8).Gap(7).Enter(static s => s.Opacity(0), FluentMotion.ControlFast)).Grow())
        .Padding(14).Gap(10).Grow();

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
