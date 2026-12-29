using Forehold.Clusters;
using Forehold.Connections;
using Forehold.Desktop.Cluster;
using Fuju.Testing;
using Xunit;

namespace Forehold.Desktop.Tests.ClusterUI;

public sealed partial class Interactions
{
    sealed class TestTime : TimeProvider
    {
        public long Ticks;
        public override long GetTimestamp() => Ticks;
        public override long TimestampFrequency => 1;
    }

    Fixture Transport(Session session)
    {
        var profile = Profile.ForTarget(new KubeconfigTarget(), Path.Combine(dir.FullName, "fixture"), "lab");
        Files.Change(null, profile);
        return new(session.Activate(profile, "fixture", "lab", "pin", false));
    }

    static Reference Ref(string kind, string name, string? uid = null) =>
        new() { Kind = kind, Name = name, Uid = uid ?? name, Controller = true };

    static Row Item(string name, Reference? owner = null)
    {
        var row = new Row { Name = name, Uid = name, Namespace = "demo" };
        if (owner != null) row.Owners.Add(owner);
        return row;
    }

    static Reply Rows(params Row[] rows)
    {
        var reply = new Reply { State = State.Ok };
        reply.Rows.AddRange(rows);
        return reply;
    }

    static Reply Data(Request request)
    {
        var service = Item("front");
        service.Selector["app"] = "backend";
        var pod = Item("broken", Ref("ReplicaSet", "blue"));
        pod.Labels["app"] = "backend";
        pod.Containers.Add(new Container { Reason = "CrashLoopBackOff", Restarts = 5, Ready = false });
        var slice = Item("slice");
        slice.Service = "front";
        slice.Targets.Add(Ref("Pod", "broken"));
        var wrong = Item("old");
        wrong.Service = "front";
        wrong.Owners.Add(Ref("Service", "front", "deleted"));
        wrong.Targets.Add(Ref("Pod", "broken", "deleted"));
        var ev = Item("ev");
        ev.Involved = Ref("Pod", "broken");
        ev.Reason = "BackOff";
        ev.Count = 4;
        var stale = Item("other");
        stale.Involved = Ref("Pod", "broken", "old");
        var other = Item("other-ns", Ref("ReplicaSet", "blue"));
        other.Namespace = "other";
        var deploy = Item("release");
        deploy.Desired = 2;
        deploy.Ready = 1;
        return request.Resource switch
        {
            "deployments" => Rows(deploy),
            "replicasets" => Rows(Item("blue", Ref("Deployment", "release")), Item("green", Ref("Deployment", "release", "old"))),
            "pods" => Rows(pod, Item("wrong", Ref("ReplicaSet", "blue", "bad")), other, Item("front")),
            "services" => Rows(service, Item("broken")),
            "endpointslices" => Rows(slice, wrong),
            "events" => Rows(ev, stale),
            _ => Rows()
        };
    }

    static void Idle(UITest ui, Shell s) => Wait(ui, () => !s.Loading && !s.Filtering && s.ReadingRelation == null);

    [Fact]
    public void GroupExpansionSharesManualDiscoveryAndNeverFansOut()
    {
        using var session = new Session();
        var io = Transport(session);
        var calls = new List<(string, string)>();
        io.Respond = r =>
        {
            calls.Add((r.Group, r.Version));
            if (r.Operation != Operation.Discover) return Task.FromResult(Rows(Item("widget")));
            var reply = Rows();
            if (r.Version == "") reply.GroupVersions.AddRange(["demo.test/v1", "multi.test/v1", "multi.test/v2"]);
            else if (r.Version == "v2") reply.State = State.Denied;
            else reply.Resources.Add(new Resource { Name = "widgets", Kind = "Widget", Namespaced = true });
            return Task.FromResult(reply);
        };
        using var ui = Mount(out var s);
        ui.Window.Resize(new Fuju.Size(1350, 1600), 1);
        s.ActivateBrowser(new ClusterBrowser(io, default, null, TimeProvider.System), "demo");
        ui.RunUntilIdle();
        Assert.Empty(calls);
        ui.Click("section-ApiGroups");
        Wait(ui, () => s.SidebarRows.Any(r => r.Api == "demo.test"));
        ui.Click("group-multi.test");
        Assert.Single(calls);
        ui.Click("version-multi.test/v2");
        Wait(ui, () => s.SidebarRows.Any(r => r.Label.Contains(UiText.Words.PermissionDenied)));
        ui.Click("group-demo.test");
        Wait(ui, () => s.SidebarRows.Any(r => r.Type?.Kind == "Widget"));
        ui.Click("group-demo.test");
        ui.Click("group-demo.test");
        ui.Click("api-groups");
        ui.Click("api-demo.test/v1");
        ui.Click("api-Widget");
        Assert.Equal([("", ""), ("multi.test", "v2"), ("demo.test", "v1")], calls);
        ui.Click("use-ns");
        Idle(ui, s);
        Assert.Equal("widget", Assert.Single(s.KPage).Name);
        Assert.Equal(4, io.Reads);
        ui.Click("back");
        ui.Click("forward");
        Idle(ui, s);
        Assert.Equal(5, io.Reads);
        Assert.Equal("demo.test", s.View!.Type.Group);
    }

    [Fact]
    public void ExplicitChainAndUidHistory()
    {
        using var session = new Session();
        var io = Transport(session);
        io.Respond = r => Task.FromResult(Data(r));
        using var ui = Mount(out var s);
        s.ActivateBrowser(new ClusterBrowser(io, default, null, TimeProvider.System), "demo");
        ui.RunUntilIdle();
        ui.Click("nav-Deployment");
        ui.Click("all-ns");
        Idle(ui, s);
        ui.Type("k-filter", "rel");
        Idle(ui, s);
        ui.Click(ui.FindByText("release"));
        ui.Click("related-Children");
        Assert.Equal(1, io.Reads);
        ui.Click("load-ReplicaSets");
        Idle(ui, s);
        Assert.Equal("blue", Assert.Single(s.Related[Relation.ReplicaSets].Value!).Id.Name);
        Assert.Equal(2, io.Reads);
        ui.Click("load-Pods");
        Idle(ui, s);
        Assert.True(Assert.Single(s.Related[Relation.Pods].Value!).Issue);
        Assert.Equal(3, io.Reads);
        ui.Click("toggle-blue");
        ui.Expect("jump-Pod-broken").IsAbsent();
        ui.Click("toggle-blue");
        ui.Expect("jump-Pod-broken").IsVisible();
        Assert.Equal(3, io.Reads);
        Shot(ui, "children");
        ui.Click("related-Network");
        ui.Click("load-Slices");
        Idle(ui, s);
        Assert.Equal("slice", Assert.Single(s.Related[Relation.Slices].Value!).Id.Name);
        ui.Click("related-Children");
        ui.Click("jump-Pod-broken");
        Idle(ui, s);
        Assert.Equal("broken", s.CurrentItem!.Uid);
        Assert.Equal("demo", s.View!.Namespace);
        Assert.Equal(5, io.Reads);
        ui.Click("back");
        Idle(ui, s);
        Assert.Equal("release", s.CurrentItem!.Uid);
        Assert.Equal("rel", s.Query);
        Assert.Equal(ResourceView.All, s.View!.Namespace);
        Assert.Equal(SummaryTab.Children, s.SummarySection);
        Assert.Empty(s.Related);
        Assert.Equal(6, io.Reads);
        ui.Click("forward");
        Idle(ui, s);
        Assert.Equal("broken", s.CurrentItem!.Uid);
        ui.Click("related-Owners");
        ui.Click("jump-ReplicaSet-blue");
        Idle(ui, s);
        Assert.Equal("blue", s.CurrentItem!.Uid);
        io.Respond = r =>
        {
            var reply = Data(r);
            reply.Rows[0].Uid = "replacement";
            return Task.FromResult(reply);
        };
        ui.Click("back");
        Idle(ui, s);
        Assert.Null(s.CurrentItem);
        Assert.Equal(UiText.Words.Reselect, s.Error);
        Assert.Equal(9, io.Reads);
    }

    [EnvFact]
    public void RestrictedServiceRelationships()
    {
        var profile = Profile.ForTarget(new KubeconfigTarget(), Environment.GetEnvironmentVariable("FOREHOLD_KUBECONFIG")!,
            Environment.GetEnvironmentVariable("FOREHOLD_LIMITED_CONTEXT")!);
        Files.Change(null, profile);
        using var ui = Mount(out var s);
        ui.Click("connect");
        Wait(ui, () => !s.Connecting);
        ui.Click("nav-Service");
        Idle(ui, s);
        ui.Click(ui.FindByText("web"));
        ui.Click("related-Network");
        ui.Click("load-Slices");
        Idle(ui, s);
        Assert.Equal(State.Denied, s.Related[Relation.Slices].State);
        Assert.Null(s.Related[Relation.Slices].Value);
        ui.Click("load-Pods");
        Idle(ui, s);
        var pod = Assert.Single(s.Related[Relation.Pods].Value!);
        Assert.Equal("web", pod.Id.Name);
        ui.Click("jump-Pod-web");
        Idle(ui, s);
        Assert.Equal(pod.Id.Uid, s.CurrentItem!.Uid);
        ui.Click("related-Events");
        ui.Click("load-Events");
        Idle(ui, s);
        Assert.Equal(State.Ok, s.Related[Relation.Events].State);
        ui.Click("workspace-close-1");
    }

    [Fact]
    public void NetworkEventsAndDenial()
    {
        using var session = new Session();
        var io = Transport(session);
        io.Respond = r => Task.FromResult(Data(r));
        using var ui = Mount(out var s);
        s.ActivateBrowser(new ClusterBrowser(io, default, null, TimeProvider.System), "demo");
        ui.RunUntilIdle();
        ui.Click("nav-Service");
        ui.Click("use-ns");
        Idle(ui, s);
        ui.Click(ui.FindByText("front"));
        ui.Click("related-Network");
        Assert.Equal(1, io.Reads);
        ui.Click("load-Slices");
        Idle(ui, s);
        Assert.Equal("slice", Assert.Single(s.Related[Relation.Slices].Value!).Id.Name);
        ui.Click("load-Pods");
        Idle(ui, s);
        Assert.Equal("broken", Assert.Single(s.Related[Relation.Pods].Value!).Id.Name);
        ui.Click("jump-EndpointSlice-slice");
        Idle(ui, s);
        ui.Click("related-Network");
        ui.Click("jump-Pod-broken");
        Idle(ui, s);
        ui.Click("related-Network");
        ui.Click("load-Services");
        Idle(ui, s);
        Assert.Equal("front", Assert.Single(s.Related[Relation.Services].Value!).Id.Name);
        ui.Click("related-Events");
        Assert.Equal(6, io.Reads);
        ui.Click("load-Events");
        Idle(ui, s);
        var events = s.Related[Relation.Events];
        Assert.Equal(4, Assert.Single(events.Value!).Count);
        io.Respond = _ => Task.FromResult(new Reply { State = State.Denied });
        ui.Click("load-Events");
        Idle(ui, s);
        var denied = s.Related[Relation.Events];
        Assert.True(denied.IsStale);
        Assert.Same(events.Value, denied.Value);
        Assert.False(events.IsCurrent);
        ui.ExpectText(UiText.Words.PermissionDenied).IsVisible();
        Assert.Equal(8, io.Reads);
        io.Respond = _ => Task.FromResult(new Reply { State = State.Unauthorized });
        ui.Click("load-Events");
        Wait(ui, () => s.Browser == null);
        Assert.Empty(s.Related);
    }

    [Fact]
    public void HistoryRestoresSortPageAndUidWithoutRetainingOldRows()
    {
        using var session = new Session();
        var io = Transport(session);
        using var ui = Mount(out var s);
        s.ActivateBrowser(new ClusterBrowser(io, default, null, TimeProvider.System), "demo");
        ui.RunUntilIdle();
        ui.Click("nav-Pod");
        ui.Click("use-ns");
        Idle(ui, s);
        ui.Click(ui.FindByText(UiText.Words.Restarts));
        Idle(ui, s);
        ui.Click("k-next-page");
        var first = s.KPage[0];
        ui.Click(ui.FindByText(first.Name));
        ui.Click("nav-Deployment");
        Idle(ui, s);
        ui.Click("back");
        Idle(ui, s);
        Assert.Equal(1, s.Sort.Count);
        Assert.Equal(Inventory.PageSize, s.Offset);
        Assert.Equal(first.Uid, s.CurrentItem!.Uid);
        Assert.NotSame(first, s.CurrentItem);
        Assert.Equal(3, io.Reads);
        ui.Click("back");
        ui.Click("forward");
        Assert.Equal(first.Uid, s.CurrentItem!.Uid);
        Assert.Equal(3, io.Reads);
        ui.Click("back");
        ui.Click(ui.FindByText(s.KPage[1].Name));
        Assert.Equal(s.Position, s.Last);
    }

    [Fact]
    public async Task NoSelectorOrForeignScopeNeverReadsPods()
    {
        using var session = new Session();
        var io = Transport(session);
        var browser = new ClusterBrowser(io, default, null, TimeProvider.System);
        var view = browser.Select(RelatedReads.TypeFor(Relation.Services), "demo");
        var foreign = Item("foreign");
        foreign.Namespace = "other";
        foreign.Selector["app"] = "test";
        io.Respond = _ => Task.FromResult(Rows(Item("manual"), foreign));
        var page = await view.RowsAsync();
        foreach (var service in page.Value!.Items)
        {
            var reads = new RelatedReads(browser, view, service, page, null);
            await Assert.ThrowsAsync<InvalidOperationException>(() => reads.ReadAsync(Relation.Pods));
        }
        Assert.Equal(1, io.Reads);
    }

    [Fact]
    public async Task RelatedCoalescingExpiryAndRetirement()
    {
        using var session = new Session();
        var io = Transport(session);
        var clock = new TestTime();
        var browser = new ClusterBrowser(io, default, null, clock);
        var view = browser.Select(ResourceType.Deployments, ResourceView.All);
        io.Respond = r => Task.FromResult(Data(r));
        var page = await view.RowsAsync();
        var reads = new RelatedReads(browser, view, page.Value!.Items.Single(), page, null);
        var reply = new TaskCompletionSource<Reply>(TaskCreationOptions.RunContinuationsAsynchronously);
        Request? sent = null;
        io.Respond = r => { sent = r; return reply.Task; };
        await Assert.ThrowsAsync<InvalidOperationException>(() => reads.ReadAsync(Relation.Pods));
        var tasks = Enumerable.Range(0, 16).Select(_ => reads.ReadAsync(Relation.ReplicaSets)).ToArray();
        reply.SetResult(Data(new Request { Resource = "replicasets" }));
        var results = await Task.WhenAll(tasks);
        Assert.All(results, result => Assert.Same(results[0], result));
        Assert.Equal(Scope.Namespace, sent!.Scope);
        Assert.Equal("demo", sent.Namespace);
        Assert.Equal(2, io.Reads);
        clock.Ticks = 31;
        Assert.True(results[0].IsStale);
        await Assert.ThrowsAsync<InvalidOperationException>(() => reads.ReadAsync(Relation.Pods));
        Assert.Equal(2, io.Reads);
        io.Respond = r => Task.FromResult(Data(r));
        page = await view.RowsAsync(true);
        reads = new(browser, view, page.Value!.Items.Single(), page, null);
        reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
        io.Respond = _ => reply.Task;
        var pending = reads.ReadAsync(Relation.ReplicaSets);
        reads.Retire();
        reply.SetResult(Rows());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }
}
