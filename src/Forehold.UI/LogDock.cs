using Forehold.Application;
using Forehold.Connections;
using Forehold.Desktop.Cluster;
using Forehold.Diagnostics;
using KState = Forehold.Clusters.State;
using KContainer = Forehold.Clusters.Container;

namespace Forehold.Desktop;

// Each member gets its own tail quota so a noisy replica cannot evict its peers.
// Copy just the retained, strings. Never retain an inventory, observation
// (and its validity closure), raw backend response, or slice of an oversized Pod log.
internal sealed class DockTail(int sources)
{
    internal const int MaxLines = 2000, MaxChars = 256 * 1024;
    readonly List<string> lines = [];
    bool truncated;
    int written;

    internal void Add(LogSnapshot snapshot, string prefix = "")
    {
        if (++written > sources) throw new InvalidOperationException();
        int first = lines.Count, remaining = MaxChars / sources;
        truncated |= snapshot.Truncated;
        for (int i = snapshot.Count - 1; i >= 0; i--)
        {
            var line = snapshot.GetText(snapshot.KeyAt(i));
            remaining -= prefix.Length + line.Length + 1;
            if (remaining < 0 || lines.Count - first >= MaxLines / sources)
            {
                truncated = true;
                break;
            }
            lines.Add(prefix + line);
        }
        lines.Reverse(first, lines.Count - first);
    }

    internal LogSnapshot Finish()
    {
        var retained = lines.ToArray();
        return new(retained.Length, i => retained[i], truncated);
    }
}

internal sealed partial class Shell
{
    internal const int TabLimit = 8, MemberLimit = 4;

    internal sealed record LogMember(Instance Source, string Label)
    {
        internal Instance? Attempt { get; set; }
    }

    internal sealed record PodPin(string Namespace, string Name, string Uid, string Container,
        bool Init, long Restarts, string Runtime, string LastRuntime, bool Previous)
    {
        internal string Label => $"{Namespace}/{Name} · {Container} · {(Previous ? Words.Previous : Words.Current)} #{Restarts - (Previous ? 1 : 0)}";

        internal bool SameAttempt(KContainer c) => c.Name == Container && c.Init == Init && c.HasRestarts &&
            c.Restarts == Restarts && c.RuntimeId == Runtime && (!Previous || c.LastRuntimeId == LastRuntime);

        internal bool Matches(ResourceItem item) => item.Namespace == Namespace && item.Name == Name &&
            item.Uid == Uid && item.Data.Containers.Any(SameAttempt);

        internal bool HasReplacement(ResourceItem? selected) =>
            selected is { Type.Projection: Projection.Pod } && selected.Namespace == Namespace && selected.Name == Name &&
            selected.Data.Containers.Any(c => c.Name == Container && c.HasRestarts && c.Restarts >= (Previous ? 1 : 0) &&
                (selected.Uid != Uid || !SameAttempt(c)));

        internal Task<(KState, PodLog?)> Read(ClusterBrowser browser)
        {
            var item = new ResourceItem(ResourceType.Pods,
                new() { Name = Name, Namespace = Namespace, Uid = Uid }, new());
            var container = new KContainer
            {
                Name = Container, Init = Init, Restarts = Restarts, RuntimeId = Runtime, LastRuntimeId = LastRuntime
            };
            return browser.Tail(item, container, Previous);
        }
    }

    internal sealed class LogTab(SessionLease lease, string title, LogMember[] members, PodPin? pod = null,
        bool project = false, DateTime? inventory = null)
    {
        internal TerminalTab? Terminal { get; init; }
        internal readonly SessionLease Lease = lease;
        internal readonly LogMember[] Members = members;
        internal readonly PodPin? Pod = pod;
        internal readonly bool Project = project;
        internal readonly DateTime? InventoryTime = inventory;
        internal string Title => Pod?.Label ?? title;
        internal readonly Signal<LiveLogFeed?> Live = new(null);
        internal readonly Signal<LogSnapshot?> Snapshot = new(null);
        internal readonly Signal<bool> Paused = new(false), Ended = new(false), Busy = new(false);
        internal readonly Signal<string> Error = new("");
        internal readonly Signal<DateTimeOffset?> Observed = new(null), Tried = new(null);
        internal string Query = "";
        internal bool OnlyMatches = true, Follow = true;

        internal bool Matches(LogTab other)
        {
            if (Terminal != null || other.Terminal != null || Lease != other.Lease || Project != other.Project) return false;
            if (Pod != null || other.Pod != null) return Pod == other.Pod;
            if (Ended.Value && InventoryTime != other.InventoryTime) return false;
            return Members.Length == other.Members.Length && Members.Zip(other.Members).All(pair =>
                pair.First.Source == pair.Second.Source &&
                (pair.Second.Attempt == null || pair.Second.Attempt == pair.First.Attempt));
        }

        internal CancellationTokenSource? Request, Aging;

        internal void Stop()
        {
            Cancel(ref Request);
            Busy.Value = false;
            Error.Value = Words.Canceled;
        }

        internal void Release()
        {
            Stop();
            Live.Value?.Release();
            Live.Value = null;
            Cancel(ref Aging);
            Snapshot.Value = null;
            Query = "";
        }
    }

    [State] internal partial LogTab[] LogTabs { get; set; } = [];
    [State] internal partial LogTab? ActiveLog { get; set; }
    [State] internal partial bool LogsCollapsed { get; set; }
    [State] private partial bool LogsMaximized { get; set; }
    bool DockMaximized => LogsMaximized && !LogsCollapsed && ActiveLog != null && Screen == Surface.Workspace;
    [State] internal partial float LogsHeight { get; set; } = 280;
    [State] internal partial ResourceRow? PickingLogs { get; set; }
    CancellationTokenRegistration logExpiry;
    readonly SemaphoreSlim logReads = new(1);

    static string DockText(string english, string chinese) => Chinese ? chinese : english;
    static string DockLabel(string name) => name;

    void ReleaseTab(LogTab tab)
    {
        if (tab.Terminal is { } terminal) RetireTerminal(terminal);
        tab.Release();
    }

    void CloseLogs()
    {
        logExpiry.Unregister();
        if (reviewingTerminal is { } review) RetireTerminal(review);
        foreach (var tab in LogTabs) ReleaseTab(tab);
        ActiveLog = null;
        LogsMaximized = false;
        LogTabs = [];
    }

    void CloseLog(LogTab tab)
    {
        int index = Array.IndexOf(LogTabs, tab);
        if (index < 0) return;
        if (LogTabs.Length == 1) { CloseLogs(); return; }
        // Use TabView's neighbour even when the strip is offscreen. The
        // selected key stays valid throughout removal, including a collapsed dock.
        if (ActiveLog == tab) ActivateLog(LogTabs[index + 1 < LogTabs.Length ? index + 1 : index - 1], LogsCollapsed);
        ReleaseTab(tab);
        LogTabs = LogTabs.Where(t => t != tab).ToArray();
    }

    bool Attached(LogTab tab) => IsMounted && LogTabs.Contains(tab) &&
        (Engine?.Lease ?? Browser?.Lease) == tab.Lease && !tab.Lease.Lifetime.IsCancellationRequested;

    bool AttachTab(LogTab tab)
    {
        if (LogTabs.Length >= TabLimit)
        {
            Notice = DockText($"Close a dock tab first (limit {TabLimit}).", $"请先关闭一个面板标签页（上限 {TabLimit}）。");
            return false;
        }
        if (LogTabs.Length == 0 && Engine is { } owner)
            logExpiry = owner.Lease.Lifetime.Register(() => window.Post(() =>
            {
                if (IsMounted && Engine == owner) Disconnect();
            }));
        LogTabs = [.. LogTabs, tab];
        ActivateLog(tab);
        return true;
    }

    void OpenLog(LogTab tab, LogSnapshot? existing = null, DateTimeOffset? at = null)
    {
        var same = LogTabs.FirstOrDefault(t => t.Matches(tab));
        if (same != null) { ActivateLog(same); return; }
        if (!AttachTab(tab)) return;
        if (existing == null) _ = RefreshLog(tab);
        else
        {
            var tail = new DockTail(1);
            tail.Add(existing);
            PublishLog(tab, tail.Finish(), at ?? existing.Created);
        }
    }

    void OpenEngineLog(ResourceRow row, ResourceRow[]? selected = null)
    {
        if (Inspecting || Engine is not { } engine || engine.Lease.Lifetime.IsCancellationRequested || Selected != row) return;
        var project = selected != null;
        if (project && (selected!.Length is < 1 or > MemberLimit || row.Members == null ||
            selected.Distinct().Count() != selected.Length || selected.Any(m => !row.Members.Contains(m)))) return;
        var rows = selected ?? [row];
        var members = new List<LogMember>();
        foreach (var member in rows.OrderBy(m => m.Id, StringComparer.Ordinal))
        {
            if (member.Container is not { } c || c.Source.Generation != engine.Lease.Generation ||
                c.Source.Profile != engine.Lease.ProfileId.ToString() || c.Source.WorkloadId != member.Id) return;
            var label = DockLabel(member.Cells[0]);
            if (project) label = $"{DockLabel(c.Service ?? Inventory.Unknown)}/{label}";
            var pin = project ? null : overview?.Evidence.Source;
            if (pin?.ContainerInstanceId.Length > 1024) { Notice = Words.InstanceChanged; return; }
            members.Add(new(c.Source, label) { Attempt = pin });
        }
        PickingLogs = null;
        var name = DockLabel(row.Cells[0]);
        OpenLog(new(engine.Lease, project ? $"Compose · {name} ({rows.Length})" : name, [.. members],
                project: project, inventory: Data?.At),
            !project && Tab == DetailTab.Logs ? Lines : null);
    }

    void OpenPodLog(ResourceItem item, string name, bool previous)
    {
        if (Inspecting || Browser is not { CanReadLogs: true } owner || !Live(owner) || View is not { } view ||
            CurrentItem != item || item.Type.Projection != Projection.Pod) return;
        try
        {
            lock (owner.Gate) view.RequireCurrent(item);
            var c = item.Data.Containers.Single(x => x.Name == name);
            if (!c.HasRestarts || c.Restarts < (previous ? 1 : 0) ||
                !new[] { item.Namespace, item.Name, item.Uid, c.Name, c.RuntimeId, c.LastRuntimeId }.All(SafeText))
                throw new InvalidOperationException();
            var pin = new PodPin(item.Namespace, item.Name, item.Uid, c.Name, c.Init, c.Restarts,
                c.RuntimeId, c.LastRuntimeId, previous);
            // A replacement must have been explicitly selected. Freeze earlier attempts
            // without ever reusing their tabs for the newly observed object.
            foreach (var prior in LogTabs)
                if (!prior.Ended.Value && prior.Pod is { } old && old.HasReplacement(item))
                {
                    if (prior.Busy.Value) prior.Stop();
                    prior.Live.Value?.Stop();
                    prior.Ended.Value = true;
                    prior.Error.Value = Words.InstanceChanged;
                }
            var cached = LogContainer == name && Previous == previous &&
                LogResult is { State: KState.Ok, IsCurrent: true } ? LogResult : null;
            OpenLog(new(owner.Lease, "", [], pin), cached?.Value is { } log ? LogSnapshot.From(log) : null, cached?.ObservedAt);
        }
        catch (Exception e) when (e is InvalidOperationException or OperationCanceledException) { Notice = Words.Reselect; }
    }

    void PublishLog(LogTab tab, LogSnapshot snapshot, DateTimeOffset at)
    {
        if (!Attached(tab)) return;
        tab.Snapshot.Value = snapshot;
        tab.Observed.Value = tab.Tried.Value = at;
        Cancel(ref tab.Aging);
        tab.Aging = new();
        _ = InvalidateAt(at + TimeSpan.FromSeconds(30) - DateTimeOffset.UtcNow, tab.Aging.Token);
    }

    static async Task<Instance> PinExecution(EngineSession engine, Instance source, Instance? pin, CancellationToken token)
    {
#if !FOREHOLD_WEB
        if (pin == source) throw new InvalidOperationException();
        if (pin != null) return pin;
#endif
        var attempt = (await Task.Run(() => engine.OverviewAsync(source, token), token)).Evidence.Source;
        if (attempt == source || attempt.ContainerInstanceId.Length > 1024 || pin != null && pin != attempt)
            throw new InvalidOperationException();
        return attempt;
    }

    static async Task<LogSnapshot> EngineTail(EngineSession engine, LogTab tab, CancellationToken token)
    {
        var tail = new DockTail(tab.Members.Length);
        int index = 0;
        foreach (var member in tab.Members)
        {
            token.ThrowIfCancellationRequested();
            var attempt = await PinExecution(engine, member.Source, member.Attempt, token);
            token.ThrowIfCancellationRequested();
            // Commit on the UI thread before requesting logs, even if reading them fails.
            member.Attempt = attempt;
            var lines = await Task.Run(async () =>
            {
                var entries = await engine.LogsAsync(attempt, token);
                token.ThrowIfCancellationRequested();
                return Tail.Snapshot(entries);
            }, token);
            tail.Add(lines, tab.Project ? $"[{++index} {member.Label}] " : "");
        }
        return tail.Finish();
    }

    async Task RefreshLog(LogTab tab)
    {
        if (!Attached(tab) || tab.Paused.Value || tab.Ended.Value || tab.Busy.Value) return;
        using var request = tab.Request = CancellationTokenSource.CreateLinkedTokenSource(tab.Lease.Lifetime);
        var token = request.Token;
        tab.Busy.Value = true;
        tab.Tried.Value = DateTimeOffset.UtcNow;
        tab.Error.Value = "";
        bool Current() => tab.Request == request && Attached(tab) && !token.IsCancellationRequested;
        var engine = Engine;
        try
        {
            await logReads.WaitAsync(token);
            try
            {
                if (!Current()) return;
                if (tab.Pod is { } pod && Browser is { } owner && owner.CanReadLogs && Live(owner))
                {
                    // Use the browser's serialized, approval-fenced reader, independent of the
                    // transient detail slot. Cancel queued reads before dispatch. A dispatched
                    // Allow the pending request to report authorization failures.
                    var result = await owner.Read(new ReadSlot<PodLog>(), true, CancellationToken.None,
                        () => pod.Read(owner), valid: () => !token.IsCancellationRequested);
                    if (!Live(owner) || !Current() || !result.IsCurrent) return;
                    if (result.State != KState.Ok)
                    {
                        tab.Ended.Value = result.State is KState.Changed or KState.Missing;
                        tab.Error.Value = Problem(result.State);
                        if (tab.Ended.Value)
                        {
                            ExpirePodOverview(pod.Namespace);
                            if (owner.InvalidatePodAttempt(pod.Namespace, pod.Matches, View))
                            {
                                AgeVersion++;
                                Error = Words.ListExpired;
                            }
                        }
                        return;
                    }
                    var tail = new DockTail(1);
                    tail.Add(LogSnapshot.From(result.Value!));
                    PublishLog(tab, tail.Finish(), result.ObservedAt!.Value);
                }
                else if (engine != null)
                {
#if FOREHOLD_WEB
                    detailPinDisplaced = overview != null;
#endif
                    var snapshot = await EngineTail(engine, tab, token);
                    if (Current()) PublishLog(tab, snapshot, DateTimeOffset.UtcNow);
                }
            }
            finally { logReads.Release(); }
        }
        catch (Exception e)
        {
            if (Browser is { } browser && browser.Lease == tab.Lease && !Live(browser)) return;
            if (!Current()) return;
            tab.Ended.Value = engine != null && e is (InvalidOperationException or
                HttpRequestException { StatusCode: System.Net.HttpStatusCode.NotFound });
            tab.Error.Value = tab.Ended.Value ? Words.InstanceChanged : Describe(e);
        }
        finally
        {
            if (tab.Request == request)
            {
                tab.Request = null;
                tab.Busy.Value = false;
                UpdateTasks();
            }
        }
    }
}
