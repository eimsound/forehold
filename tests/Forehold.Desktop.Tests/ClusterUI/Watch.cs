using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Forehold.Clusters;
using Forehold.Connections;
using Forehold.Desktop.Cluster;
using Fuju.Testing;
using Xunit;

namespace Forehold.Desktop.Tests.ClusterUI;

public sealed partial class Interactions
{
    sealed partial class Fixture : IResourceWatch
    {
        internal readonly List<Request> Watches = [];
        internal int StopsWatching;
        internal readonly Channel<WatchBatch> Updates = Channel.CreateUnbounded<WatchBatch>();

        public async IAsyncEnumerable<WatchBatch> SubscribeAsync(Request query, [EnumeratorCancellation] CancellationToken token)
        {
            Watches.Add(query);
            try
            {
                yield return new WatchBatch { State = State.Ok, WatchId = query.WatchId };
                await foreach (var batch in Updates.Reader.ReadAllAsync(token))
                {
                    batch.WatchId = query.WatchId;
                    yield return batch;
                    if (batch.State != State.Ok) yield break;
                }
            }
            finally { Interlocked.Increment(ref StopsWatching); }
        }

        internal void Send(string cursor, params ResourceChange[] changes)
        {
            var batch = new WatchBatch { State = State.Ok, Cursor = cursor };
            batch.Changes.AddRange(changes);
            Assert.True(Updates.Writer.TryWrite(batch));
        }

        internal void Fail(State state) => Assert.True(Updates.Writer.TryWrite(new WatchBatch { State = state }));
    }

    static ResourceChange Delta(string name, string revision, bool deleted = false, string? uid = null) =>
        new() { Deleted = deleted, Row = new Row
        {
            Name = name, Namespace = "demo", Uid = uid ?? name, Revision = revision,
            Phase = revision == "1" ? "Pending" : "Running"
        }};

    UITest ObservePods(Session session, out Fixture io, out Shell shell, TestTime? time = null)
    {
        var source = io = Transport(session);
        source.Respond = q =>
        {
            var rows = Rows(Delta("a", "1").Row, Delta("b", "1").Row);
            rows.WatchId = "list-" + source.Reads;
            return Task.FromResult(rows);
        };
        var ui = Mount(out var s);
        shell = s;
        s.ActivateBrowser(new ClusterBrowser(io, default, null, time ?? TimeProvider.System), "demo");
        ui.RunUntilIdle();
        Assert.Empty(io.Watches);
        Assert.Equal(0, io.Reads);
        ui.Click("nav-Pod");
        ui.Click("use-ns");
        Idle(ui, s);
        ui.RunUntilIdle();
        Assert.Equal(State.Ok, s.WatchState);
        var query = Assert.Single(source.Watches);
        Assert.Equal((Operation.Subscribe, "demo", "pods", "list-1", ""),
            (query.Operation, query.Namespace, query.Resource, query.WatchId, query.WatchCursor));
        Assert.Equal(TimeSpan.FromSeconds(30), s.InactiveWatchDelay);
        return ui;
    }

    [Fact]
    public void WatchPreservesUnchangedRowsAndFencesReplacementWithoutRelisting()
    {
        using var session = new Session();
        var time = new TestTime();
        using var ui = ObservePods(session, out var io, out var s, time);
        var page = s.Snapshot!;
        var rows = s.KPage;
        ui.Click(ui.FindByText("a"));
        var picked = s.CurrentItem;
        Assert.Same(rows[0], picked);
        time.Ticks = 21;
        io.Send("batch", Delta("b", "2"), Delta("c", "3"));
        Wait(ui, () => s.KPage.Length == 3);
        Assert.False(page.IsCurrent);
        Assert.Same(picked, s.CurrentItem);
        s.View!.RequireCurrent(picked!, action: true);
        Assert.Throws<InvalidOperationException>(() => s.View.RequireCurrent(rows[1]));
        Assert.Equal("Running", s.KPage[1].Phase);
        Assert.Equal("c", s.KPage[2].Name);
        Assert.Equal(page.AttemptedAt, s.Snapshot!.AttemptedAt);
        io.Send("bookmark");
        Wait(ui, () => s.Snapshot.Value!.Cursor == "bookmark");
        io.Send("next", Delta("a", "4"), Delta("b", "5", deleted: true));
        Wait(ui, () => s.CurrentItem?.Revision == "4");
        Assert.Equal(["a", "c"], s.KPage.Select(r => r.Name));
        Assert.Throws<InvalidOperationException>(() => s.View.RequireCurrent(picked!));
        time.Ticks = 31;
        Assert.True(s.Snapshot.IsStale);
        Assert.Throws<InvalidOperationException>(() => s.View.RequireCurrent(s.CurrentItem!, action: true));
        io.Send("replacement", Delta("a", "6", uid: "new"));
        Wait(ui, () => s.CurrentItem == null);
        Assert.Equal("new", s.KPage[0].Uid);
        Assert.Empty(s.KSelection);
        Assert.Single(io.Watches);
        Assert.Equal(1, io.Reads);
        Assert.Equal(0, io.Tails + io.Resolves + io.Confirms);
    }

    [Fact]
    public void WatchMergesOnlyTheChangedRowsIntoLargeSortedAndFilteredResults()
    {
        using var session = new Session();
        var io = Transport(session);
        var browser = new ClusterBrowser(io, default, null, TimeProvider.System);
        var view = browser.Select(ResourceType.Pods, "demo");
        var list = new Reply { State = State.Ok, WatchId = "list-1" };
        for (int i = 0; i < 32768; ++i) list.Rows.Add(Delta($"object-{i:D5}", "1").Row);
        var before = new ResourcePage(ResourceType.Pods, list);
        var batch = new WatchBatch
        {
            State = State.Ok, WatchId = list.WatchId, Cursor = "2",
            Changes =
            {
                Delta("object-01234", "2", deleted: true),
                Delta("object-32767", "2"),
                Delta("object-32767", "3"),
                Delta("object-12345", "2"),
                Delta("object-12345", "3", deleted: true),
                Delta("object-12345", "4", uid: "replacement"),
                Delta("object-00000", "8"),
                Delta("object-20000", "7", deleted: true, uid: "other"),
                Delta("fresh", "1")
            }
        };
        var page = new ResourcePage(before, view, batch, default);
        int comparisons = 0;
        KubeColumn[] fields = [new("Phase", r => { comparisons++; return r.Phase; }), new("Name", r => r.Name)];
        var order = Fuju.TableViewSort.By(0, true).ThenBy(1, false);
        var sorted = Shell.MergeRows(page, batch, before.Items.ToArray(), "  ", order, fields, default);
        Assert.InRange(comparisons, 1, 256);
        Assert.Equal(32768, sorted.Length);
        Assert.Equal(page.Items.OrderByDescending(r => r.Phase, StringComparer.Ordinal)
            .ThenBy(r => r.Name, StringComparer.Ordinal).ToArray(), sorted);
        Assert.Same(before.Items[20000], page.Find("demo", "object-20000"));
        Assert.Equal("replacement", page.Find("demo", "object-12345")!.Uid);
        foreach (var query in new[] { "  pending ", "Running", "123", "missing" })
        {
            var filtered = Shell.MergeRows(page, batch, before.Filter(query).ToArray(), query,
                Fuju.TableViewSort.None, fields, default);
            Assert.Equal(page.Filter(query).ToArray(), filtered);
        }
        Assert.Equal(0, io.Reads);
    }

    [Fact]
    public void WatchFiltersChangedPodsByDisplayedPhaseWithoutRelisting()
    {
        using var session = new Session();
        using var ui = ObservePods(session, out var io, out var s);
        ui.Type("k-filter", Expected("Pending", "等待中"));
        Wait(ui, () => !s.Filtering);
        Assert.Equal(["a", "b"], s.KPage.Select(r => r.Name));

        var added = Delta("c", "1");
        added.Row.Containers.Add(new Container { Reason = "ImagePullBackOff" });
        io.Send("changed", Delta("a", "2"), added);
        Wait(ui, () => s.KPage.Any(r => r.Name == "c"));
        Assert.Equal(["b", "c"], s.KPage.Select(r => r.Name));
        Assert.Equal("ImagePullBackOff", s.KPage[1].Status);
        Assert.Single(io.Watches);
        Assert.Equal(1, io.Reads);
    }

    [Fact]
    public void WatchUpdatesPagingAfterFilteringAndSortingWithoutExtraRequests()
    {
        using var session = new Session();
        var io = Transport(session);
        var list = new Reply { State = State.Ok, WatchId = "list-1" };
        for (int i = 0; i < 32768; ++i) list.Rows.Add(Delta($"test-{i:D5}", "1").Row);
        io.Respond = _ => Task.FromResult(list);
        using var ui = Mount(out var s);
        s.ActivateBrowser(new ClusterBrowser(io, default, null, TimeProvider.System), "demo");
        ui.RunUntilIdle();
        ui.Click("nav-Pod");
        ui.Click("use-ns");
        Idle(ui, s);
        ui.Click(ui.FindByText(Expected("Status", "状态")));
        Wait(ui, () => !s.Filtering);
        ui.Type("k-filter", "pending");
        Wait(ui, () => !s.Filtering);
        ui.Click("k-next-page");
        ui.Click(ui.FindByText("test-04096"));
        io.Send("shift", Delta("test-00000", "2"), Delta("test-31000", "2"));
        Wait(ui, () => s.Count == 32766);
        Assert.Equal("test-04096", s.CurrentItem!.Name);
        Assert.Equal(0, s.Offset);
        Assert.Same(s.CurrentItem, s.KPage[^1]);
        io.Send("leave", Delta("test-04096", "2"));
        Wait(ui, () => s.Count == 32765);
        Assert.Null(s.CurrentItem);
        Assert.InRange(ui.FindAll(n => n.TestIdentifier == "k-name").Count, 2, 60);
        Assert.Single(io.Watches);
        Assert.Equal(1, io.Reads);
    }

    [Fact]
    public void WatchYieldsToOtherWorkspacesAndResumesWithoutAnotherList()
    {
        using var session = new Session();
        using var ui = ObservePods(session, out var io, out var s);
        ui.Click("workspace-open");
        ui.RunUntilIdle();
        Assert.False(s.IsActiveWorkspace);
        Assert.Equal(0, io.StopsWatching);
        io.Send("in-background", Delta("c", "3"));
        Wait(ui, () => s.KPage.Length == 3);
        ui.Click("workspace-1");
        ui.RunUntilIdle();
        Assert.Single(io.Watches);
        s.InactiveWatchDelay = TimeSpan.FromMilliseconds(60);
        ui.Click("workspace-2");
        Wait(ui, () => io.StopsWatching == 1);
        Assert.Single(io.Watches);
        ui.Click("workspace-1");
        Wait(ui, () => io.Watches.Count == 2);
        Assert.Equal("in-background", io.Watches[1].WatchCursor);
        Assert.Equal(1, io.Reads);
        ui.Click("nav-Deployment");
        Wait(ui, () => io.StopsWatching == 2 && io.Watches.Count == 3);
        Assert.Equal("deployments", io.Watches[2].Resource);
        Assert.Equal("", io.Watches[2].WatchCursor);
        Assert.Equal(2, io.Reads);
        ui.Click("workspace-close-1");
        Wait(ui, () => io.StopsWatching == 3);
    }

    [Fact]
    public void WatchFollowsRailSwitchesAndKeepsEachClusterIsolated()
    {
        using var first = new Session();
        using var second = new Session();
        var a = Transport(first);
        var other = Profile.ForTarget(new KubeconfigTarget(), Path.Combine(dir.FullName, "second"), "other");
        Files.Change(null, other);
        var b = new Fixture(second.Activate(other, "other", "other", "pin-2", false));
        a.Respond = _ => Task.FromResult(new Reply { State = State.Ok, WatchId = "first", Rows = { Delta("a", "1").Row } });
        b.Respond = _ => Task.FromResult(new Reply { State = State.Ok, WatchId = "second", Rows = { Delta("b", "1").Row } });
        using var ui = Mount(out var s);
        s.ActivateBrowser(new ClusterBrowser(a, default, null, TimeProvider.System), "demo");
        ui.RunUntilIdle();
        ui.Click("nav-Pod");
        ui.Click("use-ns");
        Idle(ui, s);
        ui.Click(ui.FindByText("a"));
        a.Send("resume-here");
        Wait(ui, () => s.Snapshot!.Value!.Cursor == "resume-here");
        s.InactiveWatchDelay = TimeSpan.FromMilliseconds(75);
        ui.Click($"profile-{other.Id}");
        var next = s.LiveWorkspaces.Single(x => x.IsActiveWorkspace);
        Assert.Equal(0, b.Reads);
        Assert.Null(next.Browser);
        next.ActivateBrowser(new ClusterBrowser(b, default, null, TimeProvider.System), "demo");
        ui.RunUntilIdle();
        ui.Click(ui.Within(next).FindByTestId("nav-Pod"));
        ui.Click(ui.Within(next).FindByTestId("use-ns"));
        Idle(ui, next);
        Wait(ui, () => a.StopsWatching == 1);
        Assert.Equal("b", Assert.Single(next.KPage).Name);
        Assert.Single(b.Watches);
        ui.Click(ui.Within(next).FindByTestId($"profile-{s.Target!.Id}"));
        Wait(ui, () => s.IsActiveWorkspace && a.Watches.Count == 2);
        Assert.Equal("resume-here", a.Watches.Last().WatchCursor);
        Assert.Equal("a", s.CurrentItem!.Name);
        Assert.Equal((1, 1), (a.Reads, b.Reads));
        Assert.Equal(2, s.LiveWorkspaces.Count);
        ui.Click(ui.Within(s).FindByTestId($"profile-{other.Id}"));
        Assert.True(next.IsActiveWorkspace);
        Assert.Equal(2, next.LiveWorkspaces.Count);
        Assert.Single(b.Watches);
        Assert.Equal(0, b.StopsWatching);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WatchRefreshForActionsRequiresAnExactUid(bool replaced)
    {
        using var session = new Session();
        var clock = new TestTime();
        using var ui = ObservePods(session, out var io, out var s, clock);
        ui.Type("k-filter", "a");
        Idle(ui, s);
        ui.Click(ui.FindByText("a"));
        ui.Expect("refresh-selection").IsAbsent();
        clock.Ticks = 32;
        s.AgeVersion++;
        ui.RunUntilIdle();
        ui.Expect("refresh-selection").IsVisible();
        ui.ExpectText(Expected("Live", "实时更新")).IsVisible();
        Assert.Equal(1, io.Reads);
        Shot(ui, "watch-refresh");
        io.Respond = _ => Task.FromResult(new Reply
        {
            State = State.Ok, WatchId = "again", Rows = { Delta("a", "2", uid: replaced ? "other" : "a").Row }
        });
        ui.Click("refresh-selection");
        Idle(ui, s);
        Assert.Equal(2, io.Reads);
        Assert.Equal(2, io.Watches.Count);
        Assert.Equal("a", s.Query);
        Assert.Equal(0, io.Tails + io.Resolves + io.Confirms);
        if (replaced)
        {
            Assert.Null(s.CurrentItem);
            Assert.Equal(UiText.Words.Reselect, s.Error);
        }
        else
        {
            Assert.Equal("2", s.CurrentItem!.Revision);
            s.View!.RequireCurrent(s.CurrentItem, action: true);
            ui.Expect("refresh-selection").IsAbsent();
        }
    }

    [Fact]
    public void WatchRelistsOnlyForExpirationAndFallsBackOnDenial()
    {
        using var session = new Session();
        using var ui = ObservePods(session, out var io, out var s);
        var first = s.Snapshot!;
        ui.Click(ui.FindByText("b"));
        io.Fail(State.Expired);
        Wait(ui, () => io.Watches.Count == 2);
        Assert.False(first.IsCurrent);
        Assert.Equal(2, io.Reads);
        Assert.Equal("list-2", io.Watches[1].WatchId);
        Assert.Equal("b", s.CurrentItem!.Name);
        io.Fail(State.Denied);
        Wait(ui, () => s.WatchState == State.Denied);
        ui.ExpectText(Expected("Watch denied · manual refresh", "无监视权限 · 手动刷新")).IsVisible();
        Assert.False(s.Snapshot!.IsStale);
        Assert.Equal(2, io.Reads);
        ui.Click("k-refresh");
        Wait(ui, () => io.Watches.Count == 3);
        Assert.Equal(3, io.Reads);
        Assert.Equal(State.Ok, s.WatchState);
    }

    [Fact]
    public void WatchReconnectUsesTheLastAppliedBatchAndRejectsForeignRows()
    {
        using var session = new Session();
        using var ui = ObservePods(session, out var io, out var s);
        ui.Type("k-filter", "newpod");
        Idle(ui, s);
        Assert.Empty(s.KPage);
        io.Send("applied", Delta("newpod", "3"));
        Wait(ui, () => s.KPage.Length == 1);
        io.Fail(State.Interrupted);
        Wait(ui, () => io.Watches.Count == 2);
        Assert.Equal("applied", io.Watches[1].WatchCursor);
        var foreign = Delta("newpod", "4");
        foreign.Row.Namespace = "other";
        io.Send("bad", Delta("newpod", "5"), foreign);
        Wait(ui, () => s.WatchState == State.Invalid);
        Assert.Equal("applied", s.Snapshot!.Value!.Cursor);
        Assert.Equal("3", Assert.Single(s.KPage).Revision);
        Assert.Equal(1, io.Reads);
    }
}
