using System.Diagnostics;
using Forehold.Desktop.Cluster;
using KState = Forehold.Clusters.State;
using WatchBatch = Forehold.Clusters.WatchBatch;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    internal TimeSpan InactiveWatchDelay { get; set; } = TimeSpan.FromSeconds(30);
    [State] internal partial KState? WatchState { get; set; }

    sealed class CollectionWatch(ClusterBrowser owner, ResourceView view, object series)
    {
        internal readonly ClusterBrowser Owner = owner;
        internal readonly ResourceView View = view;
        internal readonly object Series = series;
        internal readonly CancellationTokenSource Stop = CancellationTokenSource.CreateLinkedTokenSource(
            owner.Lease.Lifetime, view.Queue);
        internal bool Hidden;
    }

    CollectionWatch? watching, namespaceWatch;
    KState? namespaceStatus;
    long? lastNamespaceResync;

    void StopNamespaces()
    {
        var old = namespaceWatch;
        namespaceWatch = null;
        namespaceStatus = null;
        old?.Stop.Cancel();
    }

    internal async Task RefreshNamespaces()
    {
        if (View?.UsesNamespacePage == true && IsActiveWorkspace && !Loading)
        {
            await ReadRows(true, recovery ?? Here());
            return;
        }
        await ReadNamespaces(true);
        // Recovery can finish while a hidden workspace still displays the namespace table.
        if (!Loading && View is { UsesNamespacePage: true } view && NamespaceResult is { IsCurrent: true } page &&
            (Snapshot?.Value != page.Value || Snapshot?.IsCurrent != true || Snapshot?.State != page.State))
        {
            bool changed = Snapshot?.Value != page.Value;
            Snapshot = new(page, view);
            WatchState = namespaceStatus;
            Error = Problem(page.State);
            if (changed)
            {
                var location = recovery ?? Here();
                recovery = null;
                await FilterRows(restore: location);
            }
        }
    }

    Observation<ResourcePage>? WatchPage(CollectionWatch source) =>
        source.View.UsesNamespacePage ? NamespaceResult : Snapshot;

    void SetWatchState(CollectionWatch source, KState state)
    {
        if (source.View.UsesNamespacePage)
        {
            namespaceStatus = state;
            if (View?.UsesNamespacePage != true) return;
        }
        WatchState = state;
    }

    WeakReference<ResourceView>? resynced;
    Location? recovery;
    long lastResync;

    string CollectionStatus()
    {
        _ = AgeVersion;
        if (Loading) return Words.Reading;
        if (Filtering) return Words.Filtering;
        if (Snapshot is not { } snapshot) return "";
        if (!snapshot.IsCurrent) return Words.ListExpired;
        return WatchState switch
        {
            KState.Ok => Local("Live", "实时更新"),
            KState.Denied => Local("Watch denied · manual refresh", "无监视权限 · 手动刷新"),
            KState.Throttled => Local("Rate limited · waiting", "请求受限 · 等待恢复"),
            KState.Interrupted or KState.Unavailable => Local("Reconnecting…", "正在重新连接…"),
            KState.Expired => Words.ListExpired,
            KState.Invalid or KState.Limit or KState.Missing or KState.Unsupported =>
                Local("Manual refresh", "手动刷新"),
            _ => snapshot.ObservedAt is { } time && !snapshot.IsStale
                ? $"{Words.SnapshotLabel} {time.LocalDateTime:HH:mm:ss}" : Freshness(snapshot)
        };
    }

    // Track only lifecycle changes. The effect can run for every new page, but
    // replacing its rows or filtering must not create a second subscription.
    void TrackCollection()
    {
        var (owner, view, page) = (Browser, View, Snapshot);
        bool visible = IsActiveWorkspace && window.IsOnScreen && Screen == Surface.Workspace;
        bool loading = Loading, readingNamespaces = NamespaceBusy;
        bool busy = Saving || Dispatching || Inspecting;
        _ = AgeVersion;
        var status = WatchState;
        Reactive.Untracked(() => { Reconcile(); return true; });
        void Reconcile()
        {
            if (watching is { } current && (owner != current.Owner || view != current.View ||
                page?.Value?.Series != current.Series || current.Stop.IsCancellationRequested))
                StopCollection();
            // The namespace feed belongs to the session, even while another table
            // is selected. Reconsider expiration on visibility and snapshot age ticks.
            if (visible && !busy && !loading && !readingNamespaces && namespaceStatus == KState.Expired &&
                (lastNamespaceResync == null || Stopwatch.GetElapsedTime(lastNamespaceResync.Value) >= TimeSpan.FromSeconds(30)))
            {
                lastNamespaceResync = Stopwatch.GetTimestamp();
                _ = RefreshNamespaces();
            }
            if (owner?.Watcher == null || view == null || view.UsesNamespacePage || loading || page is not
                { State: KState.Ok, Value: { WatchId.Length: > 0 } rows } || !view.IsCurrent ||
                view.Type.Projection == Projection.Metrics || view.Type.Group == "metrics.k8s.io") return;
            if (status == KState.Expired && !page.IsCurrent)
            {
                if (visible && !busy && (resynced == null || !resynced.TryGetTarget(out var previous) || previous != view ||
                    Stopwatch.GetElapsedTime(lastResync) >= TimeSpan.FromSeconds(30)))
                {
                    resynced = new(view);
                    lastResync = Stopwatch.GetTimestamp();
                    var location = recovery ?? Here();
                    _ = ReadRows(true, location);
                }
                return;
            }
            if (!page.IsCurrent) { StopCollection(); return; }
            if (watching is { } existing)
            {
                if (existing.Hidden == visible)
                {
                    existing.Hidden = !visible;
                    existing.Stop.CancelAfter(visible ? Timeout.InfiniteTimeSpan : InactiveWatchDelay);
                }
                return;
            }
            if (!visible || WatchState is KState.Denied or KState.Invalid or KState.Missing or KState.Limit or KState.Unsupported)
                return;
            var next = watching = new(owner, view, rows.Series);
            _ = ReceiveChanges(next);
        }
    }

    void StopCollection()
    {
        var old = watching;
        recovery = null;
        watching = null;
        WatchState = null;
        old?.Stop.Cancel();
    }

    bool CurrentWatch(CollectionWatch source) =>
        IsMounted && !source.Stop.IsCancellationRequested && Browser == source.Owner &&
        (source.View.UsesNamespacePage ? namespaceWatch == source : watching == source && View == source.View) &&
        WatchPage(source) is { IsCurrent: true } page && page.Value?.Series == source.Series;

    async Task ReceiveChanges(CollectionWatch source)
    {
        var token = source.Stop.Token;
        int failures = 0;
        try
        {
            while (CurrentWatch(source) && !source.Hidden)
            {
                long started = Stopwatch.GetTimestamp();
                var state = KState.Interrupted;
                uint retry = 0;
                try
                {
                    var query = source.View.Subscription(WatchPage(source)!.Value!);
                    await foreach (var batch in source.Owner.Watcher!.SubscribeAsync(query, token))
                    {
                        if (batch.State == KState.Unauthorized)
                        {
                            source.Owner.RevokeWatch();
                            if (IsMounted) Live(source.Owner);
                            return;
                        }
                        if (!CurrentWatch(source)) return;
                        if (batch.WatchId != query.WatchId) throw new InvalidDataException();
                        if (batch.State != KState.Ok)
                        {
                            state = batch.State;
                            retry = batch.RetrySeconds;
                            break;
                        }
                        if (batch.Reset || batch.Changes.Count > 0) await ApplyBatch(source, batch, token);
                        else if (batch.Cursor.Length != 0) WatchPage(source)!.Value!.Cursor = batch.Cursor;
                        if (!CurrentWatch(source)) return;
                        SetWatchState(source, KState.Ok);
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                catch (InvalidDataException) { state = KState.Invalid; }
                catch { state = KState.Unavailable; }
                if (!CurrentWatch(source)) return;
                if (state is KState.Expired or KState.Missing)
                {
                    if (source.View.UsesNamespacePage)
                    {
                        source.View.ExpireWatch(NamespaceResult!.Value!);
                        if (View?.UsesNamespacePage == true)
                        {
                            recovery = Here();
                            ClearObject();
                        }
                        SetWatchState(source, state);
                        NamespaceError = Problem(state);
                        NamespaceMatches = [];
                        AgeVersion++;
                        return;
                    }
                    recovery = Here();
                    source.View.ExpireWatch(Snapshot!.Value!);
                    ClearObject();
                    AgeVersion++;
                }
                SetWatchState(source, state);
                if (source.View.UsesNamespacePage && state is KState.Denied or KState.Invalid or KState.Limit or KState.Unsupported)
                    NamespaceError = Problem(state);
                if (source.Hidden || state is not (KState.Interrupted or KState.Unavailable or KState.Throttled)) return;
                // Retry the last applied checkpoint only. A healthy server timeout
                // does not cause a list, and a short EOF cannot become a busy loop.
                if (Stopwatch.GetElapsedTime(started) > TimeSpan.FromSeconds(15)) failures = 0;
                var seconds = Math.Max(Math.Min(60, retry), Math.Min(30, 1 << Math.Min(5, failures++)));
                await Task.Delay(TimeSpan.FromSeconds(seconds + Random.Shared.NextDouble() / 3), token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (namespaceWatch == source) namespaceWatch = null;
            if (watching == source)
            {
                watching = null;
                if (IsMounted && token.IsCancellationRequested) WatchState = null;
            }
            source.Stop.Dispose();
            if (source.View.UsesNamespacePage) source.View.Retire();
        }
    }

    // A small update should not refilter thousands of rows or re-sort the table.
    // The previous matches retain their relative order, even after a deletion.
    internal static ResourceItem[] MergeRows(ResourcePage page, WatchBatch batch, ResourceItem[] prior,
        string query, TableViewSort order, KubeColumn[] fields, CancellationToken token, bool issues = false)
    {
        var filter = new ResourceFilter(query.Trim(), issues);
        if (order.Count == 0 && filter.Empty)
            return System.Runtime.InteropServices.ImmutableCollectionsMarshal.AsArray(page.Items) ?? [];

        HashSet<ResourceItem> additions = [];
        foreach (var change in batch.Changes)
        {
            var row = page.Find(change.Row.Namespace, change.Row.Name);
            if (row?.Stamp == page.Stamp && filter.Matches(row))
                additions.Add(row);
        }
        var rows = new ResourceItem[prior.Length + additions.Count];
        int kept = 0;
        foreach (var row in prior)
        {
            token.ThrowIfCancellationRequested();
            if (page.Contains(row)) rows[kept++] = row;
        }
        if (kept == prior.Length && additions.Count == 0) return prior;

        if (additions.Count > 0)
        {
            var comparer = order.Count == 0
                ? Comparer<ResourceItem>.Create((a, b) => page.Position(a).CompareTo(page.Position(b)))
                : RowComparer(order, fields, token);
            var changed = additions.ToArray();
            Array.Sort(changed, comparer);
            // Move each run of unchanged rows at most once. Search only the
            // remaining sorted prefix, keeping expensive cell comparisons local.
            int end = kept;
            for (int i = changed.Length - 1; i >= 0; i--)
            {
                int at = Array.BinarySearch(rows, 0, end, changed[i], comparer);
                if (at < 0) at = ~at;
                Array.Copy(rows, at, rows, at + i + 1, end - at);
                rows[at + i] = changed[i];
                end = at;
            }
        }
        Array.Resize(ref rows, kept + additions.Count);
        return rows;
    }

    async Task ApplyBatch(CollectionWatch source, WatchBatch batch, CancellationToken token)
    {
        var before = WatchPage(source)!.Value!;
        var prior = Filtering || Snapshot?.Value != before ? null : matches;
        var (query, order, fields, issues) = (Query, Sort, KColumns, IssuesOnly);
        var (page, rows) = await Task.Run(() =>
        {
            var next = new ResourcePage(before, source.View, batch, token);
            return (next, prior == null ? null : MergeRows(next, batch, prior, query, order, fields, token, issues));
        }, token);
        if (!CurrentWatch(source) || WatchPage(source)?.Value != before ||
            source.View.Publish(before, page) is not { } snapshot) return;
        if (source.View.UsesNamespacePage)
        {
            SetNamespaces(snapshot);
            if (View is not { UsesNamespacePage: true } view || Snapshot?.Value != before) return;
            snapshot = new(snapshot, view);
        }
        Snapshot = snapshot;
        if (source.View.Type.Projection == Projection.Pod) CheckPodAttempts(source.Owner, page, batch);
        if (rows == null || Filtering || prior != matches || Query != query || IssuesOnly != issues || !Sort.Equals(order))
        {
            await FilterRows();
            return;
        }

        matches = rows;
        Count = rows.Length;
        int start = Math.Min(Offset, Math.Max(0, Count - 1));
        if (CurrentItem is { } item && !page.Contains(item))
        {
            var next = page.Find(item.Namespace, item.Name);
            // A GET can have selected a row outside this list. Only a change
            // for that same object can supersede the GET evidence.
            if (DetailResult == null || batch.Changes.Any(c =>
                c.Row.Namespace == item.Namespace && c.Row.Name == item.Name))
            {
                var (panel, section, parameter, expanded) = (Panel, SummarySection, Parameter, ExpandedObject);
                ClearObject();
                if (next?.Uid == item.Uid && Array.IndexOf(rows, next) is var index && index >= 0)
                {
                    start = index;
                    CurrentItem = next;
                    KSelection = new HashSet<ResourceItem> { next };
                    SummarySection = section;
                    Panel = panel;
                    Parameter = parameter;
                    ExpandedObject = expanded;
                }
                else Notice = Words.Reselect;
            }
        }
        else if (CurrentItem != null && Array.IndexOf(rows, CurrentItem) is var selected && selected >= 0) start = selected;
        Offset = start / Inventory.PageSize * Inventory.PageSize;
        KPage = Count <= Inventory.PageSize ? rows : rows[Offset..Math.Min(Offset + Inventory.PageSize, Count)];
    }

    void CheckPodAttempts(ClusterBrowser owner, ResourcePage page, WatchBatch batch)
    {
        foreach (var tab in LogTabs)
        {
            var pin = tab.Pod ?? tab.Terminal?.Origin.Pod;
            if (pin == null || tab.Lease != owner.Lease || tab.Ended.Value ||
                !batch.Changes.Any(c => c.Row.Namespace == pin.Namespace && c.Row.Name == pin.Name)) continue;
            if (page.Find(pin.Namespace, pin.Name) is { } pod && pin.Matches(pod)) continue;
            if (tab.Terminal != null) { CloseLog(tab); continue; }
            if (tab.Busy.Value) tab.Stop();
            tab.Live.Value?.Stop();
            tab.Ended.Value = true;
            tab.Error.Value = Words.InstanceChanged;
        }
    }
}
