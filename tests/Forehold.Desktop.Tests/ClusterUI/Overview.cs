using Forehold.Clusters;
using Forehold.Connections;
using Forehold.Desktop.Cluster;
using Xunit;
using Scope = Forehold.Clusters.Scope;

namespace Forehold.Desktop.Tests.ClusterUI;

public sealed partial class Interactions
{
    [Fact]
    public void OverviewRefreshAndIssueDrilldownPreserveHistoryAndDetails()
    {
        using var session = new Session();
        var io = Transport(session);
        io.Respond = r => Task.FromResult(Data(r));
        using var ui = Mount(out var s);
        s.ActivateBrowser(new ClusterBrowser(io, default, null, TimeProvider.System), "demo");
        ui.RunUntilIdle();
        ui.Click("overview-refresh");
        Wait(ui, () => s.OverviewBusy == null && s.Readings.Count == 3);
        Assert.Equal(3, io.Reads);
        ui.Click("overview-pods");
        Idle(ui, s);
        Assert.True(s.IssuesOnly);
        Assert.Equal("broken", Assert.Single(s.KPage).Name);
        ui.Click(ui.FindByText("broken"));
        ui.Click("related-Events");
        ui.Click("k-expand");
        ui.Expect("k-table").IsAbsent();
        Assert.Equal(SummaryTab.Events, s.SummarySection);
        ui.Click("k-restore");
        ui.Expect("k-table").IsVisible();
        Assert.Equal("broken", s.CurrentItem!.Uid);
        ui.Click("nav-Deployment");
        Idle(ui, s);
        Assert.False(s.IssuesOnly);
        ui.Click("back");
        Idle(ui, s);
        Assert.True(s.IssuesOnly);
        Assert.Equal("broken", Assert.Single(s.KPage).Name);
        Assert.Equal("broken", s.CurrentItem!.Uid);
        Assert.Equal(SummaryTab.Events, s.SummarySection);
    }

    [Fact]
    public void OverviewUsesWholeCachedPageAndJumpsByUid()
    {
        using var session = new Session();
        var io = Transport(session);
        io.Respond = r => Task.FromResult(Data(r));
        using var ui = Mount(out var s);
        s.ActivateBrowser(new ClusterBrowser(io, default, null, TimeProvider.System), "demo");
        ui.RunUntilIdle();
        ui.Click("overview-identity");
        ui.Click("overview-identity");
        ui.Click("nav-Pod");
        Idle(ui, s);
        ui.Type("k-filter", "front");
        Idle(ui, s);
        Assert.Single(s.KPage);
        ui.Click("nav-overview");
        Wait(ui, () => s.Readings.ContainsKey(ResourceType.Pods));
        var sample = s.Readings[ResourceType.Pods].Summary!;
        Assert.Equal(3, sample.Total);
        Assert.Equal("CrashLoopBackOff", Assert.Single(sample.Examples).Reason);
        Assert.Equal(1, io.Reads);
        ui.Click("overview-issue-broken");
        Idle(ui, s);
        Assert.Equal("broken", s.CurrentItem!.Uid);
        Assert.Equal(1, io.Reads);
        ui.Click("back");
        ui.Click("overview-read-Deployment");
        Wait(ui, () => s.OverviewBusy == null);
        Assert.Equal(2, io.Reads);
        Assert.Equal(1, s.Readings[ResourceType.Deployments].Summary!.Issues);
        io.Respond = _ =>
        {
            var replacement = Item("broken");
            replacement.Uid = "new";
            return Task.FromResult(Rows(replacement));
        };
        ui.Click("overview-issue-broken");
        Idle(ui, s);
        Assert.Null(s.CurrentItem);
        Assert.Equal(UiText.Words.Reselect, s.Error);
        Assert.Equal(3, io.Reads);
        Assert.Equal(0, io.Tails);
    }

    [Fact]
    public void OverviewRequiresScopeCoalescesAndShowsDenial()
    {
        using var session = new Session();
        var io = Transport(session);
        var clock = new TestTime();
        using var ui = Mount(out var s);
        s.ActivateBrowser(new ClusterBrowser(io, default, null, clock), "demo");
        ui.RunUntilIdle();
        ui.Click("namespace");
        ui.Click("all-ns");
        ui.RunUntilIdle();
        Assert.True(s.ReadOverview(ResourceType.Pods).IsCompletedSuccessfully);
        Assert.Equal(1, io.Reads);
        ui.Click("namespace");
        ui.Type("namespace-input", "demo");
        ui.Click("use-ns");
        Request? request = null;
        var pending = new TaskCompletionSource<Reply>(TaskCreationOptions.RunContinuationsAsynchronously);
        io.Respond = r => { request = r; return pending.Task; };
        ui.Click("overview-read-Pod");
        Assert.True(s.ReadOverview(ResourceType.Pods).IsCompletedSuccessfully);
        Wait(ui, () => request != null);
        var sent = request!;
        Assert.Equal((Operation.List, Scope.Namespace, "demo", "pods"),
            (sent.Operation, sent.Scope, sent.Namespace, sent.Resource));
        pending.SetResult(Data(sent));
        Wait(ui, () => s.OverviewBusy == null);
        Assert.Equal(2, io.Reads);
        var first = s.Readings[ResourceType.Pods];
        Assert.False(first.Expired());
        var warning = Item("warn");
        warning.Phase = "Warning";
        warning.Reason = "BackOff";
        warning.Involved = Ref("Pod", "broken");
        warning.Count = 7;
        io.Respond = r => Task.FromResult(r.Resource == "events" ? Rows(warning, Item("normal")) : Data(r));
        ui.Click("overview-read-Event");
        Wait(ui, () => s.OverviewBusy == null);
        ui.Click("overview-read-Deployment");
        Wait(ui, () => s.OverviewBusy == null);
        Assert.Equal(4, io.Reads);
        Assert.Equal(7, Assert.Single(s.Readings[RelatedReads.TypeFor(Relation.Events)].Summary!.Examples).Count);
        Shot(ui, "overview-loaded");
        io.Respond = _ => Task.FromResult(new Reply { State = State.Denied });
        ui.Click("overview-read-Pod");
        Wait(ui, () => s.OverviewBusy == null);
        var denied = s.Readings[ResourceType.Pods];
        Assert.Equal(State.Denied, denied.State);
        Assert.True(denied.Expired());
        Assert.Same(first.Summary, denied.Summary);
        ui.ExpectText(UiText.Words.PermissionDenied).IsVisible();
        Assert.Equal(5, io.Reads);
        clock.Ticks = 31;
        Assert.True(first.Expired());
        s.AgeVersion++;
        ui.Window.Resize(new Fuju.Size(800, 560), 1);
        ui.RunUntilIdle();
        Shot(ui, "overview-stale");
        Assert.Equal(5, io.Reads);
        io.Respond = _ => Task.FromResult(new Reply { State = State.Unauthorized });
        ui.Click("overview-read-Deployment");
        Wait(ui, () => s.Browser == null);
        Assert.Empty(s.Readings);
        Assert.Equal(6, io.Reads);
    }

    [Fact]
    public void OverviewRetiresPendingReadAndLimitsExamples()
    {
        using var session = new Session();
        var io = Transport(session);
        using var ui = Mount(out var s);
        s.ActivateBrowser(new ClusterBrowser(io, default, null, TimeProvider.System), "demo");
        ui.RunUntilIdle();
        io.Respond = _ => Task.FromResult(Rows(Enumerable.Range(0, 32768).Select(i =>
            new Row
            {
                Namespace = "demo", Name = $"pod-{i}", Uid = $"uid-{i}",
                Phase = i % 2 == 0 ? "Failed" : "Pending"
            }).ToArray()));
        ui.Click("overview-read-Pod");
        Wait(ui, () => s.OverviewBusy == null);
        var pods = s.Readings[ResourceType.Pods].Summary!;
        Assert.Equal(16384, pods.Issues);
        Assert.Equal(OverviewSummary.Limit, pods.Examples.Length);
        Assert.InRange(ui.FindAll(n => n.TestIdentifier?.StartsWith("overview-issue-") == true).Count, 1, 32);
        var pending = new TaskCompletionSource<Reply>(TaskCreationOptions.RunContinuationsAsynchronously);
        io.Respond = _ => pending.Task;
        ui.Click("overview-read-Event");
        Wait(ui, () => io.Reads == 2);
        ui.Click("namespace");
        ui.Click("all-ns");
        pending.SetResult(Rows(Item("late")));
        io.Respond = _ => Task.FromResult(Rows());
        ui.Click("nav-Deployment");
        Idle(ui, s);
        Assert.Empty(s.Readings);
        Assert.Equal(4, io.Reads);
        Assert.Null(s.OverviewBusy);
    }

    [Fact]
    public void NamespacePickerFiltersCachedRowsByDisplayedStatus()
    {
        using var session = new Session();
        var io = Transport(session);
        io.Respond = _ => Task.FromResult(Rows(new Row { Name = "one", Phase = "Active" },
            new Row { Name = "two", Phase = "Terminating" }));
        using var ui = Mount(out var s);
        s.ActivateBrowser(new ClusterBrowser(io, default, null, TimeProvider.System), "");
        ui.RunUntilIdle();
        ui.Click("namespace");
        Wait(ui, () => s.NamespaceMatches.Length == 2);
        ui.Type("namespace-input", Expected("Terminating", "终止中"));
        Wait(ui, () => s.NamespaceMatches.Length == 1);
        Assert.Equal("two", s.NamespaceMatches[0].Name);
        Assert.Equal(1, io.Reads);
    }

    [Fact]
    public void OverviewReadsEachWorkloadOnlyOnActivation()
    {
        using var session = new Session();
        var io = Transport(session);
        var calls = new List<Request>();
        io.Respond = request =>
        {
            calls.Add(request);
            return Task.FromResult(request.Resource == "namespaces" ? new Reply { State = State.Denied } : Rows());
        };
        using var ui = Mount(out var s);
        s.ActivateBrowser(new ClusterBrowser(io, default, null, TimeProvider.System), "demo");
        ui.RunUntilIdle();
        ui.Click("namespace");
        Wait(ui, () => !s.NamespaceBusy);
        ui.Click("use-ns");
        ui.RunUntilIdle();
        ui.ExpectText(UiText.Words.NavNamespace + " · " + UiText.Words.PermissionDenied +
            " " + UiText.Words.NoSnapshot(s.NamespaceResult!.AttemptedAt.LocalDateTime.ToString("HH:mm:ss"))).IsVisible();
        Assert.True(s.ReadOverview(ResourceType.Namespaces).IsCompletedSuccessfully);
        Assert.Single(calls);
        // Fit even the last virtualized Access row in the viewport for real clicks.
        ui.Window.Resize(new Fuju.Size(1320, 1200), 1);
        ui.RunUntilIdle();
        foreach (var type in ResourceType.BuiltIns.Where(t => t.Section == Desktop.Cluster.Section.Workloads))
        {
            int before = calls.Count;
            ui.Click($"overview-read-{type.Kind}");
            Wait(ui, () => s.OverviewBusy == null);
            Assert.Equal(before + 1, calls.Count);
            var request = calls[^1];
            Assert.Equal((type.Group, type.Version, type.Resource), (request.Group, request.Version, request.Resource));
            Assert.Equal((Operation.List, Scope.Namespace, "demo"), (request.Operation, request.Scope, request.Namespace));
            Assert.Equal(0, s.Readings[type].Summary!.Total);
        }
    }

    [Fact]
    public void OverviewHandlesMissingFieldsCompletedPodsAndInitCrash()
    {
        var failed = Item("failed");
        failed.Phase = "Failed";
        var partial = Item("partial");
        partial.Phase = "Running";
        partial.Conditions.Add(new Condition { Type = "Ready", Status = "False" });
        partial.Containers.Add(new Container { Ready = false });
        partial.Containers.Add(new Container());
        var crash = Item("init");
        crash.Phase = "Running";
        crash.Containers.Add(new Container { Ready = false, Reason = "ImagePullBackOff" });
        crash.Containers.Add(new Container { Init = true, Reason = "CrashLoopBackOff", LastExitCode = 1 });
        var completed = Item("done");
        completed.Phase = "Succeeded";
        completed.Containers.Add(new Container { Ready = false });
        var pending = Item("starting");
        pending.Phase = "Pending";
        var evicted = Item("evicted");
        evicted.Reason = "Evicted";
        var page = new ResourcePage(ResourceType.Pods,
            Rows(crash, failed, partial, Item("unknown"), completed, pending, evicted));
        var result = OverviewSummary.Project(page, "demo", default);
        Assert.Equal(7, result.Total);
        Assert.Equal(4, result.Issues);
        Assert.Equal(page.Issues, result.Issues);
        Assert.Equal(["init", "failed", "partial", "evicted"], result.Examples.Select(e => e.Id.Name));
        Assert.Equal("CrashLoopBackOff", result.Examples[0].Reason);
        Assert.Equal(1, result.Examples[0].Exit);
        Assert.Null(result.Examples[2].Ready);
        Assert.Equal("Ready=False", result.Examples[2].Reason);
    }

    [Fact]
    public void OverviewUsesTypedWorkloadIssuesOncePerScopedRow()
    {
        var jobs = ResourceType.BuiltIns.Single(t => t.Projection == Projection.Job);
        var failed = Item("failed");
        failed.Job = new() { Failed = 2 };
        failed.Conditions.Add(new Condition { Type = "FailureTarget", Status = "True", Reason = "DeadlineExceeded" });
        var done = Item("complete");
        done.Job = new() { Failed = 1 };
        done.Conditions.Add(new Condition { Type = "Complete", Status = "True" });
        var foreign = failed.Clone();
        foreign.Namespace = "elsewhere";
        var result = OverviewSummary.Project(new ResourcePage(jobs, Rows(failed, done, foreign)), "demo", default);
        Assert.Equal(2, result.Total);
        Assert.Equal(1, result.Issues);
        var job = Assert.Single(result.Examples);
        Assert.Equal("DeadlineExceeded", job.Reason);
        Assert.Equal(2, job.Failed);

        var daemonSets = ResourceType.BuiltIns.Single(t => t.Projection == Projection.DaemonSet);
        var daemon = Item("daemon");
        daemon.Workload = new() { Misscheduled = 2, Unavailable = 1 };
        var ds = OverviewSummary.Project(new ResourcePage(daemonSets, Rows(daemon)), "demo", default);
        Assert.Equal(1, ds.Issues);
        Assert.Equal(2, Assert.Single(ds.Examples).Misscheduled);
        Assert.Equal(1, ds.Examples[0].Unavailable);

        var hpa = ResourceType.BuiltIns.Single(t => t.Projection == Projection.Autoscaler);
        var blocked = Item("blocked");
        blocked.Conditions.Add(new Condition { Type = "ScalingActive", Status = "False", Reason = "ScalingDisabled" });
        var issue = Assert.Single(OverviewSummary.Project(new ResourcePage(hpa, Rows(blocked)), "demo", default).Examples);
        Assert.Equal("ScalingDisabled", issue.Reason);
    }
}
