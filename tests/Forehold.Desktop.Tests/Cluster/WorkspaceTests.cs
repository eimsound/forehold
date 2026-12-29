using System.Collections.Concurrent;
using Forehold.Application;
using Forehold.Clusters;
using Forehold.Connections;
using Forehold.Desktop.Cluster;
using Forehold.Diagnostics;
using Xunit;

namespace Forehold.Desktop.Tests.Cluster;

public sealed class WorkspaceTests : IDisposable
{
    [Fact]
    public void DesktopAdaptsThePortableBrowser()
    {
        var client = typeof(ClusterBrowser).Assembly;
        Assert.Equal("Forehold.Client", client.GetName().Name);
        Assert.Same(client, typeof(ResourceView).Assembly);
        Assert.Same(client, typeof(ClusterGrants).Assembly);
        Assert.Same(client, typeof(ClusterReview).Assembly);
        Assert.Same(client, typeof(KubePreview).Assembly);
        Assert.Same(client, typeof(ContextInfo).Assembly);
        Assert.DoesNotContain(client.GetReferencedAssemblies(), a =>
            a.Name is "Forehold" or "Forehold.Desktop" or "Forehold.Web" or "Forehold.Service");
        Assert.NotSame(client, typeof(ClusterWorkspace).Assembly);
        Assert.Same(client, typeof(DirectClusterIO).Assembly);
        foreach (var contract in new[] { typeof(IClusterIO), typeof(IManifestIO), typeof(IWorkloadIO),
            typeof(IPodStreamIO), typeof(IResourceWatch) })
        {
            Assert.Same(client, contract.Assembly);
            Assert.Contains(contract, typeof(DirectClusterIO).GetInterfaces());
        }
    }

    sealed class Clock : TimeProvider
    {
        internal TimeSpan Offset;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch + Offset;
        public override long GetTimestamp() => Offset.Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    }

    sealed class Fixture(SessionLease lease) : IClusterIO
    {
        public SessionLease Lease => lease;
        internal Func<Request, Task<Reply>> Read = _ => throw new InvalidOperationException();
        internal readonly ConcurrentQueue<Request> Calls = new();
        internal readonly List<(PodSnapshot Pod, bool Previous)> Logs = [];
        internal int Previews, Confirms, Resolves, Starts, Stops;
        internal Action? OnCommand;
        internal Task<Reply>? StartReply;
        internal State ConfirmState = State.Submitted;

        public Task<Reply> ReadAsync(Request request)
        {
            Calls.Enqueue(request);
            return Read(request);
        }

        public Task<(State, LogEntry?)> LogsAsync(PodSnapshot snapshot, bool previous)
        {
            Logs.Add((snapshot, previous));
            var source = snapshot.Overview.Evidence.Source;
            return Task.FromResult<(State, LogEntry?)>((State.Ok,
                new(source, DateTimeOffset.UnixEpoch, null, Channel.Combined, "sensitive\r\n\nend\n", null)));
        }

        public Task<Reply> PreviewAsync(Reference source, int replicas)
        {
            Previews++;
            return Task.FromResult(new Reply { State = State.Ok, Plan = new()
            {
                Target = source, Revision = "11", Token = "private", Before = 1, Requested = replicas,
                Server = replicas, ExpiresUnixMs = 60_000
            } });
        }

        public Task<Reply> ConfirmAsync(string ticket, bool zero)
        {
            OnCommand?.Invoke();
            Confirms++;
            Assert.Equal("private", ticket);
            Assert.True(zero);
            return Task.FromResult(new Reply { State = ConfirmState, Revision = "12", Replicas = 0 });
        }

        public Task<Reply> ResolveAsync(Reference source, uint port)
        {
            Resolves++;
            return Task.FromResult(new Reply { State = State.Ok, Choices = { new Choice
            {
                Source = source, Pod = new Reference { Kind = "Pod", Uid = "target" }, Port = port, Remote = 8080
            } } });
        }

        public Task<Reply> StartAsync(Choice choice, uint local)
        {
            OnCommand?.Invoke();
            Starts++;
            Assert.Equal("target", choice.Pod.Uid);
            return StartReply ?? Task.FromResult(new Reply
                { State = State.Ok, Token = "forward", Address = "127.0.0.1", LocalPort = 12345 });
        }

        public Task<Reply> StopAsync(string ticket)
        {
            OnCommand?.Invoke();
            Stops++;
            Assert.Equal("forward", ticket);
            return Task.FromResult(new Reply { State = State.Stopped });
        }
    }

    readonly Clock clock = new();
    readonly Session owner = new();
    readonly Fixture io;
    readonly ClusterBrowser browser;

    public WorkspaceTests()
    {
        var profile = Profile.ForTarget(new KubeconfigTarget(), Path.GetFullPath("fixture"), "exact");
        io = new(owner.Activate(profile, "server", "exact", "pin"));
        browser = new(io, new(true, true), s => s.Replace("sensitive", "masked"), clock);
    }

    public void Dispose() => owner.Dispose();

    static Row Row(string name = "web", string ns = "dev") => new()
    {
        Name = name, Namespace = ns, Uid = ns + "/" + name, Revision = "9"
    };
    static Reply Ok(params Row[] rows)
    {
        var reply = new Reply { State = State.Ok };
        reply.Rows.AddRange(rows);
        return reply;
    }

    [Theory]
    [InlineData(State.Changed)]
    [InlineData(State.Expired)]
    public async Task OneCheckFreezesListDetailAndReview(State state)
    {
        var view = browser.Select(ResourceType.Deployments, "dev");
        var list = Ok(Row());
        list.WatchId = "first";
        io.Read = _ => Task.FromResult(list);
        var page = await view.RowsAsync();
        var item = page.Value!.Items.Single();
        var detail = await view.DetailAsync(item);
        var plan = await browser.PreviewScaleAsync(item, 0);
        var pending = new TaskCompletionSource<Reply>(TaskCreationOptions.RunContinuationsAsynchronously);
        io.Read = _ => pending.Task;
        var checks = Enumerable.Range(0, 10).Select(_ => view.CheckChangesAsync(page)).ToArray();
        pending.SetResult(new() { State = state });
        Assert.All(await Task.WhenAll(checks), result => Assert.Equal(state, result));
        Assert.True(page.IsStale && detail.IsStale && plan.IsStale);
        Assert.Same(page, await view.RowsAsync());
        Assert.Equal(State.Expired, await view.CheckChangesAsync(page));
        await Assert.ThrowsAsync<InvalidOperationException>(() => browser.ConfirmScaleAsync(plan.Value!, true));
        Assert.Equal(0, io.Confirms);
        Assert.Equal([Operation.List, Operation.Detail, Operation.CheckChanges], io.Calls.Select(q => q.Operation));
        var q = io.Calls.Last();
        Assert.Equal(("apps", "v1", "deployments", Forehold.Clusters.Scope.Namespace, "dev", "first"),
            (q.Group, q.Version, q.Resource, q.Scope, q.Namespace, q.WatchId));
        io.Read = _ => Task.FromResult(list);
        var next = await view.RowsAsync(true);
        Assert.False(next.IsStale);
        Assert.Equal(State.Expired, await view.CheckChangesAsync(page));
        Assert.Throws<InvalidOperationException>(() => { _ = browser.PreviewScaleAsync(item, 0); });
        Assert.Equal(4, io.Calls.Count);
    }

    [Fact]
    public async Task QueuedCheckAgesOutWithoutDispatch()
    {
        var view = browser.Select(ResourceType.Pods, "dev");
        var list = Ok(Row());
        list.WatchId = "loaded";
        io.Read = _ => Task.FromResult(list);
        var page = await view.RowsAsync();
        var entered = new TaskCompletionSource();
        var pending = new TaskCompletionSource<Reply>(TaskCreationOptions.RunContinuationsAsynchronously);
        io.Read = _ => { entered.SetResult(); return pending.Task; };
        var detail = view.DetailAsync(page.Value!.Items.Single());
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var check = view.CheckChangesAsync(page);
        clock.Offset += page.MaxAge;
        pending.SetResult(Ok(Row()));
        Assert.False((await detail).IsStale);
        Assert.Equal(State.Expired, await check);
        Assert.True(page.IsStale);
        Assert.Equal([Operation.List, Operation.Detail], io.Calls.Select(q => q.Operation));
    }

    [Fact]
    public async Task CheckCannotExtendAgeOrProbeMetrics()
    {
        var view = browser.Select(ResourceType.Pods, ResourceView.All);
        var list = Ok();
        list.WatchId = "list";
        io.Read = _ => Task.FromResult(list);
        var page = await view.RowsAsync();
        clock.Offset += TimeSpan.FromSeconds(29);
        foreach (var state in new[] { State.Unchanged, State.Denied, State.Unavailable, State.Throttled })
        {
            io.Read = _ => Task.FromResult(new Reply { State = state });
            Assert.Equal(state, await view.CheckChangesAsync(page));
            Assert.Same(page, await view.RowsAsync());
        }
        Assert.Equal(DateTimeOffset.UnixEpoch, page.ObservedAt);
        clock.Offset += TimeSpan.FromSeconds(2);
        Assert.Equal(State.Expired, await view.CheckChangesAsync(page));
        Assert.True(page.IsStale);
        Assert.Equal(5, io.Calls.Count);
        io.Read = _ => Task.FromResult(list);
        var metrics = browser.Select(ResourceType.BuiltIns.First(t => t.Projection == Projection.Metrics && t.Namespaced), "dev");
        Assert.Equal(State.Unsupported, await metrics.CheckChangesAsync(await metrics.RowsAsync()));
        Assert.Equal(Operation.Metrics, io.Calls.Last().Operation);
    }

    [Theory]
    [InlineData(State.Changed)]
    [InlineData(State.Unauthorized)]
    public async Task LateWatchCannotPublishAfterNavigation(State result)
    {
        var view = browser.Select(ResourceType.Deployments, "dev");
        var list = Ok(Row());
        list.WatchId = "loaded";
        io.Read = _ => Task.FromResult(list);
        var page = await view.RowsAsync();
        var entered = new TaskCompletionSource();
        var pending = new TaskCompletionSource<Reply>(TaskCreationOptions.RunContinuationsAsynchronously);
        io.Read = _ => { entered.SetResult(); return pending.Task; };
        var check = view.CheckChangesAsync(page);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var other = browser.Select(ResourceType.Deployments, "prod");
        pending.SetResult(new() { State = result });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => check);
        Assert.True(page.IsStale);
        Assert.Equal(result == State.Unauthorized, browser.RequiresApproval);
        Assert.Equal(result != State.Unauthorized, other.IsCurrent);
        Assert.Equal(2, io.Calls.Count);
    }

    [Fact]
    public async Task StatefulColumnsAndIssuesShareOneReadUntilExplicitUidDetail()
    {
        var type = ResourceType.BuiltIns.Single(t => t.Projection == Projection.StatefulSet);
        var view = browser.Select(type, "dev");
        var row = Row();
        row.Service = "database";
        row.Ready = 0;
        row.Desired = 2;
        row.Workload = new() { Strategy = "RollingUpdate" };
        io.Read = _ => Task.FromResult(Ok(row));
        var snapshot = await view.RowsAsync();
        var item = Assert.Single(snapshot.Value!.Filter("database"));
        Assert.Equal(1, snapshot.Value.Issues);
        Assert.Contains(KubeColumn.For(view), c => c.Show(item) == "RollingUpdate");
        Assert.Same(snapshot, await view.RowsAsync());
        Assert.Single(io.Calls);
        Assert.Equivalent(row, (await view.DetailAsync(item, refresh: true)).Value!.CopyDetails());
        Assert.Equal([Operation.List, Operation.Detail], io.Calls.Select(r => r.Operation));
        Assert.Equal(row.Uid, io.Calls.Last().Uid);
        Assert.Throws<ArgumentException>(() => { _ = browser.PreviewScaleAsync(item, 3); });
    }

    [Fact]
    public async Task OneListForConcurrentConsumersAndLargeLocalSearch()
    {
        var view = browser.Select(ResourceType.Pods, "dev");
        Assert.Same(view, browser.Select(ResourceType.Pods, "dev"));
        Assert.Empty(io.Calls);
        var pending = new TaskCompletionSource<Reply>(TaskCreationOptions.RunContinuationsAsynchronously);
        io.Read = _ => pending.Task;
        using var cancel = new CancellationTokenSource();
        var first = view.RowsAsync(token: cancel.Token);
        var consumers = Enumerable.Range(0, 50).Select(_ => view.RowsAsync(refresh: true)).ToArray();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        pending.SetResult(Ok(Enumerable.Range(0, 32_768).Select(i => Row("pod-" + i)).ToArray()));
        var observations = await Task.WhenAll(consumers);
        var current = await view.RowsAsync();
        Assert.All(observations, result => Assert.Same(current, result));
        var page = current.Value!;
        Assert.Equal(32_768, page.Items.Length);
        Assert.Same(page.Items[32767], Assert.Single(page.Filter("POD-32767")));
        Assert.Empty(page.Filter("absent"));
        Assert.Equal("pod-9", page.Items[9].CopyDetails().Name);
        Assert.Equal(Operation.List, Assert.Single(io.Calls).Operation);
    }

    [Fact]
    public async Task ExplicitRefreshPreservesStaleRowsAndFailureUntilRetried()
    {
        var view = browser.Select(ResourceType.Deployments, "dev");
        io.Read = _ => Task.FromResult(Ok(Row()));
        var initial = await view.RowsAsync();
        Assert.False(initial.IsStale);
        clock.Offset += TimeSpan.FromSeconds(31);
        Assert.True(initial.IsStale);
        Assert.Same(initial, await view.RowsAsync());
        Assert.Single(io.Calls);
        io.Read = _ => Task.FromResult(new Reply { State = State.Throttled });
        var failed = await view.RowsAsync(refresh: true);
        Assert.False(initial.IsCurrent);
        Assert.True(failed.IsStale);
        Assert.Equal(initial.ObservedAt, failed.ObservedAt);
        Assert.Same(initial.Value, failed.Value);
        Assert.Equal(State.Throttled, (await view.RowsAsync()).State);
        Assert.Equal(2, io.Calls.Count);
        Assert.Throws<InvalidOperationException>(() => { _ = browser.PreviewScaleAsync(failed.Value!.Items[0], 3); });
        io.Read = _ => Task.FromResult(Ok());
        Assert.Empty((await view.RowsAsync(true)).Value!.Items);
        Assert.Equal(3, io.Calls.Count);
    }

    [Fact]
    public async Task LateResultsAndQueuedWorkCannotCrossSelectionOrLease()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<Reply>(TaskCreationOptions.RunContinuationsAsynchronously);
        io.Read = r =>
        {
            started.TrySetResult();
            return r.Namespace == "one" ? release.Task : Task.FromResult(Ok(Row(ns: r.Namespace)));
        };
        var first = browser.Select(ResourceType.Pods, "one").RowsAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var skipped = browser.Select(ResourceType.Pods, "two").RowsAsync();
        var latest = browser.Select(ResourceType.Pods, "three").RowsAsync();
        release.SetResult(Ok(Row(ns: "one")));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => skipped);
        var page = await latest;
        Assert.Equal("three", page.Value!.Items[0].Namespace);
        Assert.Equal(["one", "three"], io.Calls.Select(r => r.Namespace));
        Assert.True(owner.Invalidate(io.Lease));
        Assert.False(page.IsCurrent);
        Assert.Throws<OperationCanceledException>(() => browser.Select(ResourceType.Pods, "four"));
    }

    [Fact]
    public async Task DeniedNamespaceAndAllScopeDoNotBlockManualLookup()
    {
        io.Read = r => Task.FromResult(r.Operation == Operation.Lookup ? Ok(Row()) : new Reply { State = State.Denied });
        Assert.Equal(State.Denied, (await browser.NamespacesAsync()).State);
        Assert.Null((await browser.NamespacesAsync()).Value);
        var all = browser.Select(ResourceType.Pods, ResourceView.All);
        Assert.Equal(State.Denied, (await all.RowsAsync()).State);
        Assert.Throws<ArgumentException>(() => { _ = all.LookupAsync("web"); });
        Assert.Throws<ArgumentException>(() => browser.Select(ResourceType.Pods, ""));
        var dev = browser.Select(ResourceType.Pods, "dev");
        var row = (await dev.LookupAsync("web")).Value!;
        Assert.Equal("dev/web", row.Uid);
        Assert.Equal([Scope.Cluster, Scope.All, Scope.Namespace], io.Calls.Select(r => r.Scope));
        Assert.Equal(Operation.Lookup, io.Calls.Last().Operation);
        Assert.Empty(io.Calls.Last().Uid);
    }

    [Fact]
    public async Task DiscoveryExpandsOnlySelectedVersionAndCachesFailures()
    {
        io.Read = r => Task.FromResult(r.Version switch
        {
            "" => new Reply { State = State.Ok, GroupVersions = { "v1", "custom.example/v2", "custom.example/v1", "other/v1" } },
            "v2" => new Reply { State = State.Ok, Resources = { new Resource
                { Name = "widgets", Kind = "Pod", Namespaced = false, Verbs = { "get" } } } },
            _ => new Reply { State = State.Denied }
        });
        var groups = await browser.GroupsAsync();
        Assert.Equal(3, groups.Value!.Count);
        Assert.Same(groups, await browser.GroupsAsync());
        Assert.Single(io.Calls);
        var widget = Assert.Single((await browser.DiscoverAsync("custom.example", "v2")).Value!);
        Assert.Equal(Projection.Metadata, widget.Projection);
        Assert.False(widget.Namespaced);
        Assert.Equal("get", Assert.Single(widget.Verbs));
        Assert.Equal(State.Denied, (await browser.DiscoverAsync("other", "v1")).State);
        Assert.Equal(State.Denied, (await browser.DiscoverAsync("other", "v1")).State);
        Assert.Same(widget, (await browser.DiscoverAsync("custom.example", "v2")).Value![0]);
        Assert.Equal(3, io.Calls.Count);
        clock.Offset += TimeSpan.FromMinutes(6);
        Assert.True(groups.IsStale);
        await browser.GroupsAsync(true);
        Assert.Equal(4, io.Calls.Count);
    }

    [Fact]
    public async Task PodTailUsesExactNamespaceAttemptAndRedactorWithoutRelist()
    {
        var pod = Row(ns: "other");
        pod.Containers.Add(new Container { Name = "app", RuntimeId = "runtime", LastRuntimeId = "prior",
            Ready = false, Restarts = 2, Reason = "BackOff" });
        pod.Containers.Add(new Container { Name = "init", Init = true });
        var list = Ok(pod);
        list.WatchId = "pods";
        io.Read = _ => Task.FromResult(list);
        var view = browser.Select(ResourceType.Pods, ResourceView.All);
        var page = await view.RowsAsync();
        var item = page.Value!.Items[0];
        item.CopyDetails().Containers.Clear();
        Assert.Equal(0, item.ReadyContainers);
        Assert.Equal(1, item.RegularContainers);
        Assert.Null(item.Restarts);
        Assert.Equal("BackOff", item.ContainerReason);
        Assert.Throws<InvalidOperationException>(() => { _ = view.LogsAsync(item, "init"); });
        var tail = await view.LogsAsync(item, "app", previous: true);
        Assert.Equal(3, tail.Value!.Count);
        Assert.Equal("masked", tail.Value[0].ToString());
        Assert.Empty(tail.Value[1].ToString());
        Assert.Equal("end", tail.Value[2].ToString());
        Assert.Same(tail, await view.LogsAsync(item, "app", previous: true));
        var (snapshot, previous) = Assert.Single(io.Logs);
        Assert.True(previous);
        Assert.Equal("runtime", snapshot.RuntimeId);
        Assert.Equal("prior", snapshot.LastRuntimeId);
        Assert.Equal(io.Lease.Generation, snapshot.Overview.Evidence.Source.Generation);
        Assert.Equal(item.Uid, snapshot.Overview.Evidence.Source.WorkloadId);
        Assert.Single(io.Calls);
        var detail = await view.DetailAsync(item);
        Assert.Equal("other", io.Calls.Last().Namespace);
        Assert.Equal(Scope.Namespace, io.Calls.Last().Scope);
        Assert.Equal(item.Uid, io.Calls.Last().Uid);

        var current = await view.LogsAsync(detail.Value!, "app");
        Assert.False(current.IsStale);
        io.Read = _ => Task.FromResult(new Reply { State = State.Changed });
        Assert.Equal(State.Changed, await view.CheckChangesAsync(page));
        Assert.True(page.IsStale && detail.IsStale && current.IsStale);
        foreach (var stale in new[] { item, detail.Value! })
            Assert.Throws<InvalidOperationException>(() => { _ = view.LogsAsync(stale, "app"); });
        Assert.Equal(2, io.Logs.Count);
        Assert.Equal([Operation.List, Operation.Detail, Operation.CheckChanges], io.Calls.Select(q => q.Operation));
    }

    [Theory]
    [InlineData(State.Submitted)]
    [InlineData(State.Uncertain)]
    [InlineData(State.Conflict)]
    public async Task ScaleIsSingleUseAndRequiresRefreshAfterDispatch(State outcome)
    {
        io.ConfirmState = outcome;
        io.Read = _ => Task.FromResult(Ok(Row()));
        var view = browser.Select(ResourceType.Deployments, "dev");
        var row = (await view.RowsAsync()).Value!.Items[0];
        var preview = (await browser.PreviewScaleAsync(row, 0)).Value!;
        await Assert.ThrowsAsync<InvalidOperationException>(() => browser.ConfirmScaleAsync(preview with { }, true));
        Assert.Equal(State.ZeroConfirmationRequired, (await browser.ConfirmScaleAsync(preview)).State);
        Assert.Equal(0, io.Confirms);
        var result = await browser.ConfirmScaleAsync(preview, true);
        Assert.Equal(outcome, result.State);
        await Assert.ThrowsAsync<InvalidOperationException>(() => browser.ConfirmScaleAsync(preview, true));
        Assert.Equal(1, io.Confirms);
        Assert.Throws<InvalidOperationException>(() => { _ = browser.PreviewScaleAsync(row, 3); });
        Assert.Equal(1, io.Previews);
        Assert.Single(io.Calls);
    }

    [Fact]
    public async Task LeaseLossDuringConfirmPreservesSubmissionButFencesFurtherWork()
    {
        io.Read = _ => Task.FromResult(Ok(Row()));
        var view = browser.Select(ResourceType.Deployments, "dev");
        var row = (await view.RowsAsync()).Value!.Items[0];
        var plan = (await browser.PreviewScaleAsync(row, 0)).Value!;
        io.OnCommand = () => Assert.True(owner.Invalidate(io.Lease));
        Assert.Equal(State.Submitted, (await browser.ConfirmScaleAsync(plan, true)).State);
        Assert.True(browser.RequiresApproval);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => browser.ConfirmScaleAsync(plan, true));
        Assert.Equal(1, io.Confirms);
    }

    [Fact]
    public async Task CommandsEnterTransportOutsideCallerThreadAndBrowserLock()
    {
        Task<T> Invoke<T>(Func<Task<T>> command) => Task.Factory.StartNew(() =>
        {
            var caller = Thread.CurrentThread;
            io.OnCommand = () =>
            {
                Assert.False(browser.Gate.IsHeldByCurrentThread);
                Assert.NotSame(caller, Thread.CurrentThread);
            };
            return command();
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();

        io.Read = _ => Task.FromResult(Ok(Row()));
        var view = browser.Select(ResourceType.Deployments, "dev");
        var row = (await view.RowsAsync()).Value!.Items[0];
        var target = Assert.Single((await browser.ResolveAsync(row, 80)).Value!);
        var (_, handle) = await Invoke(() => browser.StartForwardAsync(target));
        Assert.Equal(State.Stopped, await Invoke(() => browser.StopForwardAsync(handle!)));
        var plan = (await browser.PreviewScaleAsync(row, 0)).Value!;
        Assert.Equal(State.Submitted, (await Invoke(() => browser.ConfirmScaleAsync(plan, true))).State);
    }

    [Theory]
    [InlineData(State.Changed)]
    [InlineData(State.Missing)]
    public async Task FailedForwardIdentityRequiresFreshSource(State state)
    {
        io.Read = _ => Task.FromResult(Ok(Row()));
        var release = new TaskCompletionSource<Reply>(TaskCreationOptions.RunContinuationsAsynchronously);
        io.StartReply = release.Task;
        var view = browser.Select(ResourceType.Deployments, "dev");
        var page = await view.RowsAsync();
        var row = page.Value!.Items[0];
        var detail = await view.DetailAsync(row);
        var target = Assert.Single((await browser.ResolveAsync(row, 80)).Value!);
        var start = browser.StartForwardAsync(target);
        var queued = browser.ResolveAsync(row, 80);
        release.SetResult(new Reply { State = state });
        var result = await start;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        Assert.Equal(state, result.State);
        Assert.Null(result.Handle);
        Assert.False(page.IsCurrent);
        Assert.False(detail.IsCurrent);
        await Assert.ThrowsAsync<InvalidOperationException>(() => browser.StartForwardAsync(target));
        Assert.Throws<InvalidOperationException>(() => { _ = browser.ResolveAsync(row, 80); });
        Assert.Throws<InvalidOperationException>(() => { _ = browser.PreviewScaleAsync(row, 2); });
        Assert.Equal(1, io.Starts);
        Assert.Equal(1, io.Resolves);
        Assert.Equal(0, io.Previews);
        Assert.Equal([Operation.List, Operation.Detail], io.Calls.Select(r => r.Operation));
        var fresh = (await view.RowsAsync(refresh: true)).Value!.Items[0];
        Assert.Equal(State.Ok, (await browser.ResolveAsync(fresh, 80)).State);
    }

    [Fact]
    public async Task ForwardChoiceIsBoundToSelectionAndStopSurvivesNavigation()
    {
        io.Read = _ => Task.FromResult(Ok(Row()));
        var view = browser.Select(ResourceType.Pods, "dev");
        var row = (await view.RowsAsync()).Value!.Items[0];
        var target = Assert.Single((await browser.ResolveAsync(row, 8080)).Value!);
        await Assert.ThrowsAsync<InvalidOperationException>(() => browser.StartForwardAsync(target with { Remote = 80 }));
        var (state, handle) = await browser.StartForwardAsync(target);
        Assert.Equal(State.Ok, state);
        Assert.Equal(12345u, handle!.LocalPort);
        await Assert.ThrowsAsync<InvalidOperationException>(() => browser.StartForwardAsync(target));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<Reply>(TaskCreationOptions.RunContinuationsAsynchronously);
        io.Read = _ => { started.TrySetResult(); return release.Task; };
        var loading = browser.Select(ResourceType.Deployments, "dev").RowsAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stop = browser.StopForwardAsync(handle);
        Assert.Same(stop, browser.StopForwardAsync(handle));
        release.SetResult(Ok());
        await loading;
        Assert.Equal(State.Stopped, await stop);
        Assert.Equal(1, io.Starts);
        Assert.Equal(1, io.Stops);
    }

    [Fact]
    public async Task NamespacePickerSharesSnapshotButRetiresTheResourceView()
    {
        io.Read = _ => Task.FromResult(Ok(Row("dev", "")));
        var picker = await browser.NamespacesAsync();
        var view = browser.Select(ResourceType.Namespaces, "");
        var names = await view.RowsAsync();
        Assert.Same(picker.Value, names.Value);
        Assert.Single(io.Calls);
        browser.Select(ResourceType.Pods, "dev");
        Assert.True(picker.IsCurrent);
        Assert.False(names.IsCurrent);
    }

    [Fact]
    public async Task DiscoveredNamespacesShareAgedRowsAndPickerRefreshFencesDetail()
    {
        io.Read = r => Task.FromResult(r.Operation == Operation.Discover
            ? new Reply { State = State.Ok, Resources = { new Resource { Name = "namespaces", Kind = "Namespace" } } }
            : Ok(Row("dev", "")));
        var type = Assert.Single((await browser.DiscoverAsync("", "v1")).Value!);
        var view = browser.Select(type, "");
        var picker = await browser.NamespacesAsync();
        var page = await view.RowsAsync();
        Assert.Same(picker.Value, page.Value);
        clock.Offset += TimeSpan.FromSeconds(31);
        Assert.True(page.IsStale);
        var row = page.Value!.Items[0];
        var detail = await view.DetailAsync(row);
        Assert.Equal(row.Uid, io.Calls.Last().Uid);
        Assert.True(detail.IsCurrent);
        var release = new TaskCompletionSource<Reply>(TaskCreationOptions.RunContinuationsAsynchronously);
        io.Read = _ => release.Task;
        var refresh = browser.NamespacesAsync(refresh: true);
        var joined = view.RowsAsync();
        Assert.False(detail.IsCurrent);
        Assert.False(page.IsCurrent);
        Assert.Throws<InvalidOperationException>(() => { _ = view.LookupAsync("dev"); });
        release.SetResult(Ok(Row("test", "")));
        Assert.Same((await refresh).Value, (await joined).Value);
        Assert.Throws<InvalidOperationException>(() => { _ = view.DetailAsync(row); });
        Assert.Equal([Operation.Discover, Operation.List, Operation.Detail, Operation.List],
            io.Calls.Select(r => r.Operation));
    }

    [Theory]
    [InlineData(State.Changed)]
    [InlineData(State.Missing)]
    [InlineData(State.Ok)]
    public async Task NamespaceIdentityChangesInvalidatePickerAndList(State state)
    {
        io.Read = _ => Task.FromResult(Ok(Row("dev", "")));
        var view = browser.Select(ResourceType.Namespaces, "");
        var page = await view.RowsAsync();
        var picker = await browser.NamespacesAsync();
        var row = page.Value!.Items[0];
        var replacement = Row("dev", "");
        replacement.Uid = "replacement";
        io.Read = _ => Task.FromResult(state == State.Ok ? Ok(replacement) : new Reply { State = state });
        var detail = state == State.Ok ? await view.LookupAsync("dev") : await view.DetailAsync(row);
        Assert.Equal(state, detail.State);
        Assert.True(detail.IsCurrent);
        Assert.False(picker.IsCurrent);
        Assert.False(page.IsCurrent);
        Assert.Throws<InvalidOperationException>(() => { _ = view.DetailAsync(row); });
        Assert.Same(picker, await browser.NamespacesAsync());
        Assert.Equal(2, io.Calls.Count);
        io.Read = _ => Task.FromResult(Ok(replacement));
        var fresh = await browser.NamespacesAsync(refresh: true);
        Assert.False(detail.IsCurrent);
        Assert.Equal("replacement", (await view.RowsAsync()).Value!.Items[0].Uid);
        Assert.True(fresh.IsCurrent);
        Assert.Equal(3, io.Calls.Count);
    }

    [Fact]
    public async Task ChangedInvalidatesListAndNeverLooksUpReplacement()
    {
        io.Read = _ => Task.FromResult(Ok(Row()));
        var view = browser.Select(ResourceType.Deployments, "dev");
        var page = await view.RowsAsync();
        var original = page.Value!.Items[0];
        io.Read = _ => Task.FromResult(new Reply { State = State.Changed });
        var changed = await view.DetailAsync(original);
        Assert.Equal(State.Changed, changed.State);
        Assert.True(page.IsStale);
        Assert.Same(page, await view.RowsAsync());
        Assert.Throws<InvalidOperationException>(() => { _ = browser.PreviewScaleAsync(original, 2); });
        Assert.Equal([Operation.List, Operation.Detail], io.Calls.Select(r => r.Operation));
        var replacement = Row();
        replacement.Uid = "replacement";
        io.Read = _ => Task.FromResult(Ok(replacement));
        var fresh = (await view.RowsAsync(true)).Value!.Items[0];
        Assert.False(changed.IsCurrent);
        Assert.Throws<InvalidOperationException>(() => { _ = browser.PreviewScaleAsync(original, 2); });
        Assert.Equal("replacement", (await browser.PreviewScaleAsync(fresh, 2)).Value!.Target.Uid);
    }

    [Fact]
    public async Task OptionalFieldsAndMetricsNeverInventZerosOrIdentity()
    {
        var deployment = Row();
        deployment.Ready = 0;
        deployment.ObservedGeneration = 3;
        io.Read = _ => Task.FromResult(Ok(deployment));
        var deployments = browser.Select(ResourceType.Deployments, "dev");
        var item = (await deployments.RowsAsync()).Value!.Items[0];
        Assert.Null(item.Updated);
        Assert.Null(item.Generation);
        Assert.Equal(3, item.ObservedGeneration);
        Assert.Equal(0, item.Ready);
        var type = ResourceType.BuiltIns.Single(t => t.Projection == Projection.Metrics && t.Resource == "nodes");
        var metrics = browser.Select(type, "");
        io.Read = _ => Task.FromResult(Ok(new Row { Name = "node", Samples = { new Forehold.Clusters.Sample { CpuNanos = 0 } } }));
        var sample = (await metrics.RowsAsync()).Value!.Items[0];
        Assert.Equal(Operation.Metrics, io.Calls.Last().Operation);
        Assert.False(sample.SampleAt(0).HasMemoryBytes);
        Assert.True(sample.SampleAt(0).HasCpuNanos);
        Assert.Throws<InvalidOperationException>(() => { _ = metrics.DetailAsync(sample); });
    }

    [Fact]
    public async Task ReadOnlyBrowserRefusesActionsAndUnredactedLogs()
    {
        var readOnly = new ClusterBrowser(io, default, null, clock);
        io.Read = _ => Task.FromResult(Ok(Row()));
        var view = readOnly.Select(ResourceType.Pods, "dev");
        var item = (await view.RowsAsync()).Value!.Items[0];
        Assert.Throws<UnauthorizedAccessException>(() => { _ = readOnly.ResolveAsync(item, 80); });
        Assert.Throws<UnauthorizedAccessException>(() => { _ = readOnly.PreviewScaleAsync(item, 1); });
        Assert.Throws<InvalidOperationException>(() => { _ = view.LogsAsync(item, "app"); });
        Assert.Empty(io.Logs);
        Assert.Single(io.Calls);
    }

    [Fact]
    public async Task LateUnauthorizedBlocksQueuedReadAndForeignTypesAreRefused()
    {
        io.Read = _ => Task.FromResult(new Reply { State = State.Ok, Resources =
            { new Resource { Kind = "Pod", Name = "pods", Namespaced = true } } });
        var type = Assert.Single((await browser.DiscoverAsync("", "v1")).Value!);
        using var other = new WorkspaceTests();
        Assert.Throws<InvalidOperationException>(() => other.browser.Select(type, "dev"));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<Reply>(TaskCreationOptions.RunContinuationsAsynchronously);
        io.Read = _ => { started.TrySetResult(); return release.Task; };
        var pending = browser.Select(type, "dev").RowsAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var queued = browser.Select(type, "other").RowsAsync();
        release.SetResult(new Reply { State = State.Unauthorized });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => queued);
        Assert.True(browser.RequiresApproval);
        Assert.Equal(2, io.Calls.Count);
    }

    [Fact]
    public async Task UnauthorizedRequiresNewReview()
    {
        io.Read = _ => Task.FromResult(new Reply { State = State.Unauthorized });
        var view = browser.Select(ResourceType.Deployments, "dev");
        Assert.Equal(State.Unauthorized, (await view.RowsAsync()).State);
        Assert.True(browser.RequiresApproval);
        Assert.Throws<UnauthorizedAccessException>(() => { _ = browser.NamespacesAsync(); });
        Assert.Single(io.Calls);
    }
}
