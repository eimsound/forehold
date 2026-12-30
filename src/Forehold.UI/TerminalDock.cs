using Forehold.Application;
using Forehold.Connections;
using Forehold.Desktop.Cluster;
using Forehold.Diagnostics;
using Fuju.Accessibility;
using KContainer = Forehold.Clusters.Container;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    // Install only on a host with an independent exec policy. Factories must
    // capture the selected attempt without I/O or retaining a resource page.
    internal Func<EngineSession, EngineRow, Instance?, ITerminalProvider>? EngineTerminal { get; init; }
    internal Func<ClusterBrowser, PodPin, ITerminalAttempt>? PodTerminal { get; init; }
    TerminalTab? reviewingTerminal;
    bool pickingTerminal;
    int terminalOwners;

    internal sealed record TerminalOrigin(Instance? Engine = null, DateTime? Inventory = null, PodPin? Pod = null);

    internal sealed class TerminalTab(SessionLease lease, ITerminalProvider provider, TerminalOrigin origin)
    {
        internal readonly CancellationTokenSource Stop = CancellationTokenSource.CreateLinkedTokenSource(lease.Lifetime);
        internal readonly Signal<ConsoleSession?> Console = new(null);
        internal readonly TerminalOrigin Origin = origin;
        internal TerminalIdentity? Identity;
        internal string Description = "";
        internal bool Paste, Retired;
        internal Task Pending = Task.CompletedTask;
        CancellationTokenRegistration revocation;

        internal void Bind(TerminalGrant grant) =>
            revocation = grant.Revoked.Register(() => _ = Stop.CancelAsync());

        internal async Task Release()
        {
            Retired = true;
            var session = Console.Value;
            Console.Value = null;
            try
            {
                await Stop.CancelAsync();
                await revocation.DisposeAsync();
                await Pending;
            }
            finally
            {
                Pending = Task.CompletedTask;
                try { if (session != null) await session.DisposeAsync(); }
                finally
                {
                    Stop.Dispose();
                    await provider.DisposeAsync();
                }
            }
        }
    }

    void RetireTerminal(TerminalTab terminal)
    {
        if (terminal.Retired) return;
        if (terminal == reviewingTerminal) reviewingTerminal = null;
        async Task Cleanup()
        {
            try { await terminal.Release(); }
            finally { terminalOwners--; }
        }
        var cleanup = Cleanup();
        retiring.Add(cleanup);
        _ = Observe(cleanup);
    }

    Node TerminalContent(LogTab tab, TerminalTab terminal) => Dynamic(() =>
    {
        if (!IsActiveWorkspace || ActiveLog != tab || LogsCollapsed || Screen != Surface.Workspace) return null;
        return terminal.Console.Value is { } session
            ? session.View(Options, terminal.Paste).Padding(8, 3).Grow()
            : Center(ProgressRing().AccessibleName(Words.Loading), Caption(Words.Loading));
    });

    bool HasEngineTerminal(EngineRow row)
    {
        if (Engine is not { } engine) return false;
#if FOREHOLD_WEB
        return engine.CanExec;
#else
        return VerifiedReader(engine);
#endif
    }

    static bool DirectTerminalSocket(EngineSession engine) => IsEngineSocket(engine.Lease.Profile) &&
        engine.Lease.Endpoint == engine.Lease.Profile.LocalPath;

    static string TerminalUnavailable => DockText("Terminal access is unavailable for this connection.", "此连接不支持终端访问。");
    static string OpenTerminalLabel => DockText("Open terminal", "打开终端");

    Node TerminalButton(object selection) => Show(() => selection is ResourceRow { Container: not null }
        or ResourceItem { Type.Projection: Projection.Pod }, () =>
        ActionIcon(I.WindowConsole20Regular, OpenTerminalLabel + " / Exec (S) · " +
            DockText("Requires a running container", "需要运行中的容器"), () =>
        {
            if (ReferenceEquals(selection, Selected) || ReferenceEquals(selection, CurrentItem)) OpenSelectedTerminal();
        }).Enabled(() => CanReviewTerminal() && (selection switch
        {
            ResourceRow { Container: { State: "running" } row } => HasEngineTerminal(row),
            ResourceItem { Phase: "Running" } pod => HasPodTerminal(pod),
            _ => false
        })).TestId("open-terminal"));

    bool TerminalOption(KContainer c) => StreamContainer(c) && (Panel != ObjectTab.Logs || LogResult == null ||
        !Previous && LogContainer == c.Name && LogResult.IsCurrent);

    bool HasPodTerminal(ResourceItem pod) => PodTerminal != null ||
        Browser is { } owner && StreamAllowed(owner, pod, true) && pod.Data.Containers.Any(TerminalOption);

    bool CanReviewTerminal() => IsActiveWorkspace && Screen == Surface.Workspace && !Picking && PickingLogs == null &&
        !pickingTerminal && !ReviewingPodLogs && !Saving && !Inspecting && !Loading && !Filtering && !EngineSubmitting &&
        ActiveWrite is not { IsDismissed: false } && !Dispatching && Error.Length == 0;

    void OpenSelectedTerminal()
    {
        if (!CanReviewTerminal() || reviewingTerminal != null) return;
        if (Selected is { Container: { } selected } row && Engine is { } reader)
        {
            if (selected.State != "running") { Notice = DockText("Container is not running.", "容器未运行。"); return; }
            if (!HasEngineTerminal(selected)) { Notice = TerminalUnavailable; return; }
            var lease = reader.Lease;
            var pin = overview?.Evidence.Source;
#if !FOREHOLD_WEB
            var inventory = Data;
            var tab = Tab;
            var area = Area;
#endif
            bool Current() =>
#if !FOREHOLD_WEB
                VerifiedReader(reader) && Data == inventory && Area == area && Tab == tab &&
#endif
                Engine == reader && slot?.Current == lease && Selected == row && Page.Contains(row) &&
                selected.Source.WorkloadId == row.Id && selected.Source.Generation == lease.Generation &&
                selected.Source.Profile == lease.ProfileId.ToString() && pin == overview?.Evidence.Source;
            ITerminalProvider Create()
            {
                if (EngineTerminal != null && DirectTerminalSocket(reader)) return EngineTerminal(reader, selected, pin);
#if FOREHOLD_WEB
                return new WebTerminal(reader, selected.Source, pin,
                    async token => await DetailRead(reader, selected.Source, pin, token));
#else
                if (VerifiedReader(reader)) return new EngineTerminalAttempt(reader, selected, pin,
                    token => CloseOnUI(uiContext, () => Task.FromResult(IsActiveWorkspace && Screen == Surface.Workspace &&
                        Current() && (reviewingTerminal?.Stop.Token == token || ActiveLog is { Terminal: { } terminal } active &&
                        Attached(active) && terminal.Stop.Token == token && !LogsCollapsed))));
                throw new UnauthorizedAccessException();
#endif
            }
            _ = ReviewTerminal(lease, DockLabel(row.Cells[0]), new(selected.Source, Data?.At), Current, Create);
        }
        else if (CurrentItem is { Type.Projection: Projection.Pod } pod && Browser is { } owner)
        {
            if (pod.Phase != "Running") { Notice = DockText("Pod is not running.", "Pod 未运行。"); return; }
            if (!HasPodTerminal(pod)) { Notice = TerminalUnavailable; return; }
            _ = PickPodTerminal(owner, pod);
        }
    }

    async Task PickPodTerminal(ClusterBrowser owner, ResourceItem pod)
    {
        static bool Eligible(KContainer c) => !c.Init && c.HasRestarts && c.Restarts >= 0 &&
            c.RuntimeId.Length > 0 && SafeText(c.RuntimeId) && SafeText(c.Name);
        var selection = selectionId;
        var approval = Review;
        var revision = pod.Revision;
        var options = pod.Data.Containers.Where(c => PodTerminal != null ? Eligible(c) : TerminalOption(c))
            .Select(c => new PodPin(pod.Namespace, pod.Name, pod.Uid, c.Name, false, c.Restarts, c.RuntimeId, "", false))
            .ToArray();
        if (options.Length == 0 || options.Select(c => c.Container).Distinct().Count() != options.Length)
        { Notice = Words.Reselect; return; }
        var choice = new Signal<PodPin?>(options.Length == 1 ? options[0] : null);
        if (options.Length > 1)
        {
            pickingTerminal = true;
            try
            {
                Node Containers()
                {
                    // The group owns its buttons. Keep one group for this Pod
                    // so arrow keys also reach choices outside the viewport.
                    var group = RadioGroup.Vertical();
                    return ScrollView(Column(options.Select(c =>
                        group.RadioButton(c.Container, () => choice.Value == c, () => choice.Value = c)
                            .TestId("terminal-container")).ToArray())
                        .Gap(4).Role(SemanticRole.RadioGroup).AccessibleName(Words.ChooseAttempt)).MaxHeight(180);
                }
                if (await ShowPodReview(new ContentDialog
                {
                    Title = Words.ChooseAttempt,
                    Content = Containers,
                    IsPrimaryButtonEnabled = () => choice.Value != null,
                    PrimaryButtonText = Words.VerifyTarget, CloseButtonText = Words.Cancel
                }, owner.Lease.Lifetime) != ContentDialogResult.Primary) return;
            }
            finally { pickingTerminal = false; }
        }
        if (choice.Value is not { } pin) return;
        if (selection != selectionId || approval != Review || revision != pod.Revision ||
            !StreamAllowed(owner, pod, true) || !ExactContainer(pod, pin)) { Notice = Words.Reselect; return; }
        var target = new PodStreamTarget(this, owner, pod, pin, true);
        await ReviewTerminal(owner.Lease, $"{DockLabel(pod.Name)} · {DockLabel(pin.Container)}",
            new(Pod: pin), target.Current, () => PodTerminal != null ? PodTerminal(owner, pin) :
                new PodTerminalAttempt(target, owner.Lease.Lifetime));
    }

    void WatchTerminal(LogTab tab, CancellationToken token)
    {
        token.Register(() => window.Post(() =>
        {
            if (!IsMounted || !LogTabs.Contains(tab)) return;
            if (tab.Lease.Lifetime.IsCancellationRequested && ActivityLease == tab.Lease) Disconnect();
            else CloseLog(tab);
        }));
    }

    async Task StartTerminal(LogTab tab, TerminalTab terminal, ITerminalProvider provider, CancellationToken token)
    {
        try
        {
            var session = provider is PodTerminalAttempt ? await provider.ConfirmAsync(token)
                : await Task.Run(() => provider.ConfirmAsync(token), token);
            if (!Attached(tab) || token.IsCancellationRequested)
            {
                await session.DisposeAsync();
                return;
            }
            tab.Busy.Value = false;
            terminal.Console.Value = session;
            _ = TerminalEnded(tab, session.Completion);
        }
        catch
        {
            if (!Attached(tab) || token.IsCancellationRequested) return;
            Notice = DockText("Terminal could not connect. Check the container before retrying.",
                "终端连接失败，请检查容器后再重试。");
            CloseLog(tab);
        }
    }

    async Task TerminalEnded(LogTab tab, Task completion)
    {
        try { await completion; }
        catch { /* ConsoleSession reports sanitized status. */ }
        if (Attached(tab)) { tab.Ended.Value = true; UpdateTasks(); }
    }
}
