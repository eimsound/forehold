using Forehold.Application;
using Forehold.Clusters;
using Forehold.Diagnostics;
using Scope = Forehold.Clusters.Scope;

namespace Forehold.Desktop.Cluster;

/// <summary>Combined-channel tail with indexed lines over one string.</summary>
public sealed class PodLog
{
    readonly int[] starts;
    public LogEntry Entry { get; }
    public int Count => starts.Length;

    internal PodLog(LogEntry entry)
    {
        Entry = entry;
        var text = entry.Text!;
        int count = text.AsSpan().Count('\n') + (text.Length != 0 && !text.EndsWith('\n') ? 1 : 0);
        starts = new int[count];
        for (int i = 1; i < count; i++) starts[i] = text.IndexOf('\n', starts[i - 1]) + 1;
    }

    public ReadOnlyMemory<char> this[int index]
    {
        get
        {
            var text = Entry.Text!;
            int start = starts[index];
            int end = index + 1 < Count ? starts[index + 1] : text.Length;
            if (end > start && text[end - 1] == '\n') end--;
            if (end > start && text[end - 1] == '\r') end--;
            return text.AsMemory(start, end - start);
        }
    }
}

public sealed partial class ResourceView
{
    public const string All = "*";
    readonly ClusterBrowser browser;
    readonly CancellationTokenSource queue = new();
    readonly ReadSlot<ResourcePage> page;
    ReadSlot<ResourceItem>? detail;
    (string Namespace, string Name, string Uid) selection;
    ReadSlot<PodLog>? log;
    (ResourceItem Item, string Container, bool Previous) attempt;
    internal object? PendingAction;
    internal CancellationToken Queue => queue.Token;
    internal bool UsesNamespacePage => page == browser.NamespacePage;
    public ResourceType Type { get; }
    public string Namespace { get; }
    public bool IsCurrent => browser.Current(this);

    internal ResourceView(ClusterBrowser browser, ResourceType type, string ns)
    {
        (this.browser, Type, Namespace) = (browser, type, ns);
        page = type.Gvr == ResourceType.Namespaces.Gvr ? browser.NamespacePage : new();
    }

    internal void Check()
    {
        if (!IsCurrent) throw new OperationCanceledException("Resource selection expired.");
    }

    internal void Retire()
    {
        ResetDetail();
        queue.Cancel();
        queue.Dispose();
    }

    void ClearAction()
    {
        ClusterBrowser.DiscardPendingWorkload(PendingAction);
        PendingAction = null;
    }

    void ResetDetail()
    {
        detail = null;
        log = null;
        attempt = default;
        ClearAction();
    }

    public void ClearDetail()
    {
        lock (browser.Gate) ResetDetail();
    }

    Request RequestFor(Operation operation, string? exactNamespace = null) => new()
    {
        Group = Type.Group, Version = Type.Version, Resource = Type.Resource, Operation = operation,
        Scope = !Type.Namespaced ? Scope.Cluster : exactNamespace == null && Namespace == All ? Scope.All : Scope.Namespace,
        Namespace = exactNamespace ?? (Namespace == All ? "" : Namespace)
    };

    public Task<Observation<ResourcePage>> RowsAsync(bool refresh = false, CancellationToken token = default)
    {
        lock (browser.Gate)
        {
            Check();
            token.ThrowIfCancellationRequested();
            if (UsesNamespacePage) return NamespaceRows(refresh, token);
            if (refresh || page.Latest == null) ResetDetail();
            return browser.Read(page, refresh, token, () => browser.Query(
                RequestFor(Type.Projection == Projection.Metrics ? Operation.Metrics : Operation.List),
                r => new ResourcePage(Type, r)), this);
        }
    }

    async Task<Observation<ResourcePage>> NamespaceRows(bool refresh, CancellationToken token)
    {
        var result = await browser.NamespacesAsync(refresh, token).ConfigureAwait(false);
        if (result.State != State.Unauthorized) Check();
        return new(result, this);
    }

    // Use a distinct slot so concurrent waiters share one check without publishing
    // a new page or resetting the original observation time.
    public async Task<State> CheckChangesAsync(Observation<ResourcePage> snapshot, CancellationToken token = default)
    {
        Task<Observation<object>> pending;
        lock (browser.Gate)
        {
            Check();
            token.ThrowIfCancellationRequested();
            if (Type.Projection == Projection.Metrics || Type.Group == "metrics.k8s.io") return State.Unsupported;
            if (snapshot.IsStale || snapshot.Value is not { WatchId.Length: > 0 } rows ||
                page.Latest?.Value != rows) return State.Expired;
            var request = RequestFor(Operation.CheckChanges);
            request.WatchId = rows.WatchId;
            pending = browser.Read(rows.Changes, true, token, async () =>
            {
                if (!snapshot.IsCurrent) throw new OperationCanceledException();
                if (snapshot.IsStale) return (State.Expired, null);
                var state = await browser.CheckList(request).ConfigureAwait(false);
                // The namespace picker and compact overview may outlive this view.
                if (state is State.Changed or State.Expired or State.Missing) rows.Stamp.Changed = true;
                return (state, null);
            }, UsesNamespacePage ? null : this, () => page.Latest?.Value == rows && !page.Invalid, completed: state =>
            {
                if (rows.Stamp.Changed)
                {
                    Invalidate();
                    ResetDetail();
                }
            });
        }
        return (await pending.ConfigureAwait(false)).State;
    }

    internal void RequireCurrent(ResourceItem item, bool action = false)
    {
        Check();
        if (item.Uid.Length == 0 || Type.Gvr != item.Type.Gvr || Type.Projection == Projection.Metrics)
            throw new InvalidOperationException("A UID-bound resource is required.");
        // Reads recheck UID on the server, even when the snapshot has aged out.
        if (page.Latest is { State: State.Ok, IsCurrent: true } rows && rows.Value!.Contains(item)
            && (!action || !rows.IsStale)) return;
        if (!action && detail?.Latest is { State: State.Ok, IsCurrent: true } d && d.Value == item) return;
        throw new InvalidOperationException("Refresh and select a current row.");
    }

    internal void Invalidate(bool clearAction = true)
    {
        page.Invalid = true;
        if (detail != null) detail.Invalid = true;
        if (clearAction) ClearAction();
    }

    internal bool InvalidateAttempt(Func<ResourceItem, bool> matches)
    {
        if (detail?.Latest is { IsCurrent: true, Value: { } item } && matches(item))
            Invalidate();
        else if (page.Latest is { IsCurrent: true, Value: { } rows } && rows.Items.Any(matches))
        {
            // A separate UID-checked detail may already show a newer attempt.
            page.Invalid = true;
            ClearAction();
        }
        else return false;
        return true;
    }

    internal void ActionReviewed(State state)
    {
        if (state is State.Changed or State.Missing) Invalidate(clearAction: false);
    }

    /// <summary>Explicit GET for get-only RBAC. Select one namespace first.</summary>
    public Task<Observation<ResourceItem>> LookupAsync(string exactName, bool refresh = false,
        CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(exactName);
        if (Namespace == All || Type.Projection == Projection.Metrics || exactName.Length > 253)
            throw new ArgumentException("Use an exact object name and scope.");
        return ReadDetail(Namespace, exactName, "", refresh, token);
    }

    /// <summary>The list already contains details. Use this only for an explicit UID-checked GET.</summary>
    public Task<Observation<ResourceItem>> DetailAsync(ResourceItem item, bool refresh = false,
        CancellationToken token = default)
    {
        lock (browser.Gate)
        {
            RequireCurrent(item);
            return ReadDetail(item.Namespace, item.Name, item.Uid, refresh, token);
        }
    }

    Task<Observation<ResourceItem>> ReadDetail(string ns, string name, string uid, bool refresh, CancellationToken token)
    {
        lock (browser.Gate)
        {
            Check();
            token.ThrowIfCancellationRequested();
            if (page.Pending != null) throw new InvalidOperationException("List in progress.");
            if (selection != (ns, name, uid)) ResetDetail();
            selection = (ns, name, uid);
            var slot = detail ??= new();
            if (refresh || slot.Latest == null)
            {
                ClearAction();
                log = null;
            }
            var request = RequestFor(uid.Length == 0 ? Operation.Lookup : Operation.Detail, ns);
            request.Name = name;
            request.Uid = uid;
            return browser.Read(slot, refresh, token, () => browser.Query(request,
                r => new ResourceItem(Type, r.Rows.Single(), new object())), this, () => slot == detail,
                completed: state =>
                {
                    if (state is State.Changed or State.Missing) Invalidate();
                    // A successful unpinned lookup may have observed a replacement.
                    if (state == State.Ok && uid.Length == 0) page.Invalid = true;
                });
        }
    }

    // The Logs panel clears its UI selection on tab changes. Peek at the one
    // redacted attempt still held by the view. Never initiate or await a read.
    internal string? CompareExcerpt(ResourceItem item, string name, Instance source,
        string redacted, Func<string, string> mask)
    {
        lock (browser.Gate)
        {
            if (!browser.CanReadLogs || attempt != (item, name, false) ||
                log?.Latest is not { IsStale: false, Value: { Count: > 0 } tail } ||
                tail.Entry.Source != source || tail.Entry.Gap != null) return null;

            var lines = new List<string>(4);
            for (int i = Math.Max(0, tail.Count - 4); i < tail.Count; i++)
            {
                var line = tail[i];
                if (browser.Direct) lines.Add(line.ToString());
                else if (line.Length > 256 || line.Span.Contains('=')) lines.Add(redacted);
                else lines.Add(mask(line.ToString()));
            }
            return string.Join('\n', lines);
        }
    }

    public Task<Observation<PodLog>> LogsAsync(ResourceItem pod, string container, bool previous = false,
        bool refresh = false, CancellationToken token = default)
    {
        lock (browser.Gate)
        {
            token.ThrowIfCancellationRequested();
            RequireCurrent(pod);
            if (Type.Projection != Projection.Pod || !browser.CanReadLogs)
                throw new InvalidOperationException("Pod and configured log redactor required.");
            var c = pod.Data.Containers.Single(x => x.Name == container);
            if (!c.HasRestarts || c.Restarts < 0 || previous && c.Restarts == 0)
                throw new InvalidOperationException("Attempt was not observed.");
            if (attempt != (pod, container, previous)) log = null;
            attempt = (pod, container, previous);
            var slot = log ??= new();
            return browser.Read(slot, refresh, token, () => browser.Tail(pod, c, previous), this, () => slot == log,
                completed: state =>
                {
                    if (state is State.Changed or State.Missing) Invalidate();
                });
        }
    }
}

public sealed partial class ClusterBrowser
{
    internal bool InvalidatePodAttempt(string ns, Func<ResourceItem, bool> matches, ResourceView? visible)
    {
        lock (Gate)
        {
            if (active is not { Type.Projection: Projection.Pod } view ||
                (view.Namespace != ns && view.Namespace != ResourceView.All) || !view.InvalidateAttempt(matches))
                return false;
            // RowsAsync reuses even invalid snapshots. Retire a parked list so the
            // next explicit visit reads once, while a visible list stays marked stale.
            if (view != visible) ClearSelection();
            return view == visible;
        }
    }

    // Reuse the observed container instead of listing pods a second time. Application checks
    // UID, restart count and runtime IDs before and after the bounded log read.
    internal async Task<(State, PodLog?)> Tail(ResourceItem pod, Container c, bool previous)
    {
        var snapshot = ClusterSession.ProjectPod(pod.Data, c, Lease);
        var (state, entry) = await io.LogsAsync(snapshot, previous).ConfigureAwait(false);
        if (state != State.Ok) return (state, null);
        if (Direct) return (state, new PodLog(entry ?? throw new InvalidDataException()));
        var text = redact!(entry?.Text ?? throw new InvalidDataException());
        if (text is null || text.Length > 512 * 1024) throw new InvalidDataException("Invalid redactor output.");
        return (state, new PodLog(entry! with { Text = text }));
    }
}
