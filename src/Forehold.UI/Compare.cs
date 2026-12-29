using System.Runtime.CompilerServices;
using Forehold.Connections;
using Forehold.Desktop.Cluster;
using Forehold.Diagnostics;
using Fuju.Accessibility;
using KState = Forehold.Clusters.State;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    ComparePins Pins => ComparePins.For(files);
    readonly ConditionalWeakTable<ResourceItem, object> supersededRows = new();
    Scope? pinScope;
    Instance? changedAttempt;
    static string CompareTitle => Local("Compare containers", "对比容器");

    Node CompareButton()
    {
        if (pinScope == null || pinScope.IsDisposed)
        {
            // Observe only publications already made by this workspace. Detail
            // navigation must neither dispose the pins nor trigger new reads.
            var scope = pinScope = new Scope(null);
            Unmounted.Register(scope.Dispose);
            scope.Run(() =>
            {
                Guid? generation = null;
                Effect.Start(() =>
                {
                    var active = ActivityLease?.Generation;
                    if (generation is Guid old && old != active)
                    {
                        Pins.Remove(old, static _ => true);
                        changedAttempt = null;
                    }
                    generation = active;
                });
                Effect.Start(CheckEngineAttempt);
                Effect.Start(CheckInventory);
                Effect.Start(CheckPodPage);
                Effect.Start(CheckPodAttempt);
            });
        }
        return Row(Button(CompareTitle, OpenComparison).AccessibleName(CompareTitle)
            .Enabled(() => !Saving && !Loading && !Inspecting && !Dispatching)
            .TestId("compare")).Padding(10, 3);
    }

    void CheckInventory()
    {
        if (Engine is not { } engine || Data is not { } current || current.Source == null && current.Totals == null) return;
        var rows = (current.Source ?? current).Rows;
        Pins.Remove(engine.Lease.Generation, pin => !rows.Any(r => r.Id == pin.Source.WorkloadId));
    }

    void CheckEngineAttempt()
    {
        if (Engine is not { } engine || Selected?.Container is not { } selected || Inspecting) return;
        var attempt = overview?.Evidence.Source;
        if (DetailError == Words.InstanceChanged) changedAttempt = attempt;
        Pins.Remove(engine.Lease.Generation, pin => selected.Source.WorkloadId == pin.Source.WorkloadId &&
            (DetailError == Words.InstanceChanged || attempt != null && attempt != pin.Source));
    }

    void CheckPodPage()
    {
        if (Browser is not { } browser || View is not { Type.Projection: Projection.Pod } view ||
            Snapshot is not { State: KState.Ok, IsCurrent: true, Value: { } page }) return;
        Pins.Remove(browser.Lease.Generation, pin =>
        {
            if (view.Namespace != ResourceView.All && view.Namespace != pin.Namespace) return false;
            var row = page.Items.FirstOrDefault(pin.Matches);
            return row == null || !supersededRows.TryGetValue(row, out _) && pin.Replaced(row);
        });
    }

    void CheckPodAttempt()
    {
        if (Browser is not { } browser || CurrentItem is not { Type.Projection: Projection.Pod } item) return;
        bool invalid = DetailResult?.State is KState.Changed or KState.Missing ||
            LogResult?.State is KState.Changed or KState.Missing;
        // A successful UID read leaves the original list selectable. Don't let
        // returning to that older row undo evidence of a changed attempt.
        if (DetailResult?.Value == item && KSelection.FirstOrDefault() is { } prior && prior != item)
            supersededRows.GetOrCreateValue(prior);
        if (!invalid && supersededRows.TryGetValue(item, out _)) return;
        Pins.Remove(browser.Lease.Generation, pin => pin.Matches(item) && (invalid || pin.Replaced(item)));
    }

    DateTimeOffset? PodObservation(ResourceItem item)
    {
        _ = AgeVersion;
        if (Browser is not { RequiresApproval: false } || View?.IsCurrent != true ||
            CurrentItem != item || item.Uid.Length == 0 || Inspecting || Loading ||
            supersededRows.TryGetValue(item, out _)) return null;
        if (DetailResult is { } detail)
            return !detail.IsStale && detail.Value == item ? detail.ObservedAt : null;
        return Snapshot is { IsStale: false, Value: { } page } snapshot &&
            page.Contains(item) ? snapshot.ObservedAt : null;
    }

    bool CanPinEngine() => Engine is { } engine && !engine.Lease.Lifetime.IsCancellationRequested &&
        Selected?.Container is { } selected && overview?.Evidence.Source is { } source &&
        source.WorkloadId == selected.Source.WorkloadId && source.ContainerInstanceId != source.WorkloadId &&
        source != changedAttempt && !Inspecting && !Loading && DetailError.Length == 0;

    void OpenComparison()
    {
        if (WindowHost is not { } host || Saving || Dispatching || ActivityLease is not { } lease ||
            !SameConnection(lease.Profile, Target) || lease.Lifetime.IsCancellationRequested) return;
        Saving = true;
        try { host.ShowOverlay(new CompareDialog(this, lease), modal: true); }
        catch { Saving = false; throw; }
    }

    sealed partial class CompareDialog(Shell shell, SessionLease lease) : Component
    {
        [State] private partial string Error { get; set; } = "";
        CancellationTokenRegistration revoked, closed;

        void Close() => WindowHost?.RemoveOverlay(this);
        protected override void OnUnmount()
        {
            revoked.Unregister();
            closed.Unregister();
            shell.Saving = false;
            base.OnUnmount();
        }

        bool Current => shell.IsMounted && shell.ActivityLease == lease && SameConnection(shell.Target, lease.Profile) &&
            !lease.Lifetime.IsCancellationRequested && shell.Browser?.RequiresApproval != true;

        void Pin(int side, Forehold.Clusters.Container? container)
        {
            if (!Current) return;
            ComparePin? pin = null;
            try
            {
                if (container == null && shell.CanPinEngine())
                    pin = ComparePin.FromEngine(shell.overview!.Evidence, DateTimeOffset.UtcNow);
                else if (container != null && shell.CurrentItem is { } item &&
                    shell.PodObservation(item) is { } at && item.Type.Projection == Projection.Pod)
                {
                    pin = ComparePin.FromPod(item, container, lease, at, DateTimeOffset.UtcNow);
                    if (pin != null)
                        pin = pin with { Excerpt = shell.View!.CompareExcerpt(item, container.Name, pin.Source) };
                }
            }
            catch (OperationCanceledException) { Close(); return; }
            if (pin == null) { Error = Words.Reselect; return; }
            if (!Current) return;
            Error = "";
            shell.Pins.Set(side, pin, lease, shell.Unmounted, shell.window);
        }

        Node Candidate(string name, Forehold.Clusters.Container? container = null)
        {
            bool Available() => Current && (container == null ? shell.CanPinEngine() :
                shell.CurrentItem is { } item && shell.PodObservation(item) != null && ComparePin.HasAttempt(container));
            Node PinButton(int side, string label) =>
                Button(label, () => Pin(side, container)).AccessibleName($"{label} · {name}")
                    .Enabled(Available).TestId($"compare-pin-{side}");
            return Row(Title(name).ToolTip(name).Grow(),
                Show(() => !Available(), () => Caption(Local("Refresh or check attempt", "请刷新或核对运行实例"))),
                PinButton(0, Local("Pin A", "固定到 A")), PinButton(1, Local("Pin B", "固定到 B")))
                .Height(40).AlignItems(Align.Center).Gap(8).TestId("compare-choice");
        }

        Node Candidates()
        {
            if (shell.CurrentItem is not { Type.Projection: Projection.Pod } item)
                return Candidate(shell.Selected?.Cells[0] ?? Words.Container);
            if (item.ContainerCount == 0) return Caption(Words.Unknown);
            return List(() => item.Data.Containers, c => c.Name,
                c => Candidate($"{(c.Init ? Words.InitContainer : Words.Container)} · {c.Name}", c))
                .Height(40 * Math.Min(3, item.ContainerCount)).ItemExtent(40);
        }

        Node Results()
        {
            if (!Current) return Caption(Words.AuthorizationExpired);
            var pins = shell.Pins;
            var (left, right) = (pins[0], pins[1]);
            if (left == null && right == null)
                return Center(Title(Local("No containers pinned", "尚未固定容器")),
                    Text(Local("Choose a side above. Close this dialog to select another container.",
                        "请在上方选择固定位置。关闭对话框后可选择另一个容器。")).Wrap().Color(Muted));

            Node Heading(ComparePin? pin, int index, string side) => Row(
                Title($"{side}   {pin?.Container ?? pin?.Name ?? Local("Not pinned", "未固定")}").Grow(),
                SubtleButton(Local("Clear", "取消固定"), () => pins.Clear(index))
                    .AccessibleName($"{Local("Clear", "取消固定")} {side}").Enabled(pin != null)
                    .TestId($"compare-clear-{index}")).Gap(4).AlignItems(Align.Center).Grow();

            var rows = CompareRows(left, right).ToArray();
            return Column(Row(Caption(Words.ReadOnly).Width(148), Heading(left, 0, "A"), Heading(right, 1, "B"))
                    .Padding(10, 4).Gap(10).Background(Tint),
                List(() => rows.Select((r, i) => (r, i)), x => x.i, x =>
                {
                    if (!Current || !ReferenceEquals(pins[0], left) || !ReferenceEquals(pins[1], right)) return Row();
                    var r = x.r;
                    return Column(Row(Column(Text(r.Label).Wrap().FontWeight(600),
                                Text(r.Result).Color(Muted).Wrap().FontSize(12)).Width(148),
                            Text(r.A).Wrap(TextWrapping.WrapAnywhere).Grow(),
                            Text(r.B).Wrap(TextWrapping.WrapAnywhere).Grow()).Gap(10).Padding(10, 7), HRule())
                        .TestId("compare-row");
                }).SelectionArea().Grow()).Grow();
        }

        protected override Node Build()
        {
            var window = AppWindow.Current;
            void Dismiss() => window.Post(() => { if (IsMounted) Close(); });
            revoked = lease.Lifetime.Register(Dismiss);
            closed = shell.Unmounted.Register(Dismiss);
            return Column(Column(
                Row(Text(CompareTitle).FontSize(20).FontWeight(600).Grow(),
                    Button(Words.Close, Close).TestId("compare-close")).AlignItems(Align.Center),
                Text(Local("Pin A and B in active workspaces. Pins stay fixed until replaced or cleared. Matching tags cannot prove image identity.",
                    "在已连接的工作区分别固定 A 和 B。固定内容不会自动更新。标签相同不能证明镜像相同。")).Wrap().Color(Muted),
                Candidates(), Text(() => Error).Visible(() => Error != "").Color(ThemeColors.Critical).LiveRegion(),
                Dynamic(Results)).Width(() => Math.Min(1140, window.Size.Width * .95f))
                .Height(() => Math.Min(860, window.Size.Height * .93f)).Padding(18).Gap(8)
                .Background(Paper).CornerRadius(9).FontSize(13))
                .AlignItems(Align.Center).Justify(Justify.Center).Background(Color.Hex(0x000000).WithAlpha(.4f))
                .FocusScope(contain: true).AccessibleName(CompareTitle)
                .Semantics(s => s.Role(SemanticRole.Dialog).Modal()).Shortcut(new(Key.Escape), Close);
        }
    }
}
