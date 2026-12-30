using Forehold.Application;
using Forehold.Diagnostics;
using Forehold.Clusters;
using Forehold.Connections;
using Forehold.Desktop.Cluster;
using Xunit;
using Scope = Forehold.Clusters.Scope;

namespace Forehold.Desktop.Tests.ClusterUI;

public sealed partial class Interactions
{
    static void SubmitZero(Fuju.Testing.UITest ui, Shell s, Fixture io, bool forward = false)
    {
        s.ActivateBrowser(new ClusterBrowser(io, new(true, forward), null, TimeProvider.System), "demo");
        ui.RunUntilIdle();
        ui.Click("nav-Deployment");
        Idle(ui, s);
        ui.Click(ui.FindByText("test-00000"));
        ui.Click("k-Scale");
        ui.Type("parameter", "0");
        ui.Click("preview-action");
        Wait(ui, () => !s.Inspecting);
        ui.Click("zero");
        ui.Click("submit");
        Wait(ui, () => !s.Dispatching);
    }

    [Fact]
    public void ReplicaStepsUseDesiredCountAndRetireConfirmation()
    {
        using var session = new Session();
        var io = Transport(session);
        var deployment = Item("release");
        deployment.Revision = "12";
        deployment.Desired = 1;
        deployment.Ready = 0;
        io.Respond = _ => Task.FromResult(Rows(deployment));
        using var ui = Mount(out var s);
        s.ActivateBrowser(new ClusterBrowser(io, new(Scale: true), null, TimeProvider.System), "demo");
        ui.RunUntilIdle();
        ui.Click("nav-Deployment");
        Idle(ui, s);
        ui.Click(ui.FindByText("release"));
        ui.Click("k-Scale");
        ui.Expect("replicas-current").IsVisible();
        ui.Expect("preview-action").IsDisabled();
        ui.Click("replicas-less");
        Assert.Equal("0", s.Parameter);
        ui.Expect("replicas-less").IsDisabled();
        ui.Type("parameter", "0");
        Assert.Equal("00", s.Parameter);
        ui.Click("preview-action");
        Wait(ui, () => !s.Inspecting);
        Assert.Equal(0, s.Plan!.Requested);
        ui.Expect("submit").IsDisabled();
        ui.Click("zero");
        ui.Expect("submit").IsEnabled();
        ui.Click("replicas-more");
        Assert.Equal("1", s.Parameter);
        Assert.Null(s.Plan);
        Assert.False(s.ConfirmZero);
        ui.Expect("submit").IsAbsent();
        ui.Type("parameter", "x");
        ui.Expect("parameter-error").IsVisible();
        ui.Expect("preview-action").IsDisabled();
        Assert.Equal((1, 0), (io.Reads, io.Confirms));
    }

    [Fact]
    public void ScaleRecheckAfterParameterEditAndForwardTab()
    {
        using var session = new Session();
        var io = Transport(session);
        using var ui = Mount(out var s);
        SubmitZero(ui, s, io, forward: true);
        ui.Click("k-refresh");
        Idle(ui, s);
        ui.Click(ui.FindByText("test-00000"));
        ui.Click("k-Scale");
        ui.Type("parameter", "2");
        ui.Click("preview-action");
        Wait(ui, () => !s.Inspecting);
        Assert.NotNull(s.Plan);
        ui.Type("parameter", "3");
        Assert.Null(s.Plan);
        ui.Click("scale-recheck");
        Wait(ui, () => !s.Inspecting);
        Assert.Equal("", s.DetailError);
        var first = s.LastScale!.Latest(s.View);
        Assert.Equal(State.Ok, first!.State);
        ui.Click("k-Forward");
        ui.Type("parameter", "8080");
        ui.Click("preview-action");
        Wait(ui, () => !s.Inspecting);
        Assert.Single(s.Targets);
        ui.Click("k-Scale");
        Assert.Empty(s.Targets);
        ui.Click("scale-recheck");
        Wait(ui, () => !s.Inspecting);
        Assert.Equal("", s.DetailError);
        Assert.False(first.IsCurrent);
        Assert.Equal(State.Ok, s.LastScale.Latest(s.View)!.State);
        Assert.Equal(4, io.Reads);
        Assert.Equal(1, io.Confirms);
    }

    [Fact]
    public void ScaleRecheckKeepsUncertainOutcomeAndRejectsReplacement()
    {
        using var session = new Session();
        var io = Transport(session);
        using var ui = Mount(out var s);
        SubmitZero(ui, s, io);
        var receipt = s.LastScale!;
        Assert.Equal(State.Uncertain, receipt.Outcome.State);
        Assert.Null(s.Plan);
        Assert.False(s.Snapshot!.IsCurrent);
        Assert.Equal(1, io.Reads);
        Assert.Equal(1, io.Confirms);
        var row = Item("test-00000");
        row.Uid = "uid-0";
        row.Revision = "13";
        row.Desired = 0;
        row.Generation = 4;
        row.ObservedGeneration = 3;
        row.Ready = 1;
        Request? query = null;
        io.Respond = r => { query = r; return Task.FromResult(Rows(row.Clone())); };
        ui.Click("scale-recheck");
        Wait(ui, () => !s.Inspecting);
        Assert.Equal(Operation.Detail, query!.Operation);
        Assert.Equal((Scope.Namespace, "demo", "test-00000", "uid-0"), (query.Scope, query.Namespace, query.Name, query.Uid));
        var progress = receipt.Latest(s.View)!.Value!;
        Assert.False(progress.ControllerObserved);
        Assert.Null(progress.ReplicasReady);
        row.ObservedGeneration = 4;
        row.Ready = row.Available = row.Updated = 0;
        ui.Click("scale-recheck");
        Wait(ui, () => !s.Inspecting);
        progress = receipt.Latest(s.View)!.Value!;
        Assert.True(progress.ControllerObserved);
        Assert.True(progress.ReplicasReady);
        ui.ExpectText(UiText.Words.SubmissionUnknown).IsVisible();
        Shot(ui, "scale-rechecked");
        row.Uid = "replacement";
        ui.Click("scale-recheck");
        Wait(ui, () => !s.Inspecting);
        Assert.Equal(State.Changed, receipt.Latest(s.View)!.State);
        Assert.True(receipt.Latest(s.View)!.IsStale);
        Assert.NotEmpty(s.DetailError);
        Assert.Equal(4, io.Reads);
        Assert.Equal(1, io.Confirms);
        Assert.False(s.Snapshot.IsCurrent);
        ui.Click("nav-overview");
        RetireOnlyWorkspace(ui);
        Assert.Null(s.LastScale);
    }

    [Fact]
    public async Task ScaleRecheckCoalescesAndFencesLateResults()
    {
        using var session = new Session();
        var io = Transport(session);
        var browser = new ClusterBrowser(io, new(true), null, TimeProvider.System);
        var view = browser.Select(ResourceType.Deployments, ResourceView.All);
        var deployment = (await view.RowsAsync()).Value!.Items.Single();
        var plan = (await browser.PreviewScaleAsync(deployment, 0)).Value!;
        var receipt = await ClusterBrowser.ScaleReceipt.SubmitAsync(browser, plan, true);
        var reply = new TaskCompletionSource<Reply>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = new TaskCompletionSource<Request>(TaskCreationOptions.RunContinuationsAsynchronously);
        io.Respond = r => { sent.SetResult(r); return reply.Task; };
        var tasks = Enumerable.Range(0, 8).Select(_ => receipt.RecheckAsync(view, deployment)).ToArray();
        var request = await sent.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(Scope.Namespace, request.Scope);
        Assert.Equal("demo", request.Namespace);
        view.ClearDetail();
        reply.SetResult(Rows(deployment.CopyDetails()));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.WhenAll(tasks));
        Assert.Null(receipt.Latest(view));
        await Assert.ThrowsAsync<InvalidOperationException>(() => browser.ConfirmScaleAsync(plan, true));
        browser.ClearSelection();
        await Assert.ThrowsAsync<InvalidOperationException>(() => receipt.RecheckAsync(view, deployment));
        Assert.Equal(1, io.Confirms);
        Assert.Equal(2, io.Reads);
    }

    sealed class ScaleTransport(Fixture io, bool loseReply) : IClusterIO
    {
        public SessionLease Lease => io.Lease;
        public Task<Reply> ReadAsync(Request request) => io.ReadAsync(request);
        public Task<Reply>? Review;
        public Task<Reply> PreviewAsync(Reference source, int replicas) => Review ?? io.PreviewAsync(source, replicas);
        public async Task<Reply> ConfirmAsync(string ticket, bool zero)
        {
            await io.ConfirmAsync(ticket, zero);
            if (loseReply) throw new IOException();
            return new Reply { State = State.Submitted, Replicas = 0, Revision = "13" };
        }

        public Task<(State, LogEntry?)> LogsAsync(PodSnapshot snapshot, bool previous) => throw new NotSupportedException();
        public Task<Reply> ResolveAsync(Reference source, uint port) => Review ?? io.ResolveAsync(source, port);
        public Task<Reply> StartAsync(Choice choice, uint local) => throw new NotSupportedException();
        public Task<Reply> StopAsync(string ticket) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScaleRecheckRejectsBusyReviewAndRetiresIdleReview(bool forward)
    {
        using var session = new Session();
        var io = Transport(session);
        var transport = new ScaleTransport(io, false);
        var browser = new ClusterBrowser(transport, new(true, true), null, TimeProvider.System);
        var view = browser.Select(ResourceType.Deployments, "demo");
        var deployment = (await view.RowsAsync()).Value!.Items.Single();
        var plan = (await browser.PreviewScaleAsync(deployment, 0)).Value!;
        var receipt = await ClusterBrowser.ScaleReceipt.SubmitAsync(browser, plan, true);
        deployment = (await view.RowsAsync(refresh: true)).Value!.Items.Single();

        var pending = new TaskCompletionSource<Reply>(TaskCreationOptions.RunContinuationsAsynchronously);
        transport.Review = pending.Task;
        Task review = forward ? browser.ResolveAsync(deployment, 80) : browser.PreviewScaleAsync(deployment, 1);
        await Assert.ThrowsAsync<InvalidOperationException>(() => receipt.RecheckAsync(view, deployment));
        Assert.Equal(2, io.Reads);
        pending.SetResult(new Reply { State = State.Denied });
        await review;
        Assert.Equal(State.Ok, (await receipt.RecheckAsync(view, deployment)).State);

        transport.Review = null;
        var discarded = await browser.PreviewScaleAsync(deployment, 1);
        Assert.True(discarded.IsCurrent);
        Assert.Equal(State.Ok, (await receipt.RecheckAsync(view, deployment)).State);
        Assert.False(discarded.IsCurrent);
        await Assert.ThrowsAsync<InvalidOperationException>(() => browser.ConfirmScaleAsync(discarded.Value!));
        Assert.Equal(4, io.Reads);
        Assert.Equal(1, io.Confirms);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ScaleRecheckAfterDispatchRequiresSameLeaseAndUid(bool loseReply)
    {
        using var session = new Session();
        var io = Transport(session);
        var browser = new ClusterBrowser(new ScaleTransport(io, loseReply), new(true), null, TimeProvider.System);
        var view = browser.Select(ResourceType.Deployments, "demo");
        var deployment = (await view.RowsAsync()).Value!.Items.Single();
        var plan = (await browser.PreviewScaleAsync(deployment, 0)).Value!;
        var rejected = await ClusterBrowser.ScaleReceipt.SubmitAsync(browser, plan, false);
        Assert.Equal(State.ZeroConfirmationRequired, rejected.Outcome.State);
        await Assert.ThrowsAsync<InvalidOperationException>(() => rejected.RecheckAsync(view, deployment));
        Assert.Equal(0, io.Confirms);
        var receipt = await ClusterBrowser.ScaleReceipt.SubmitAsync(browser, plan, true);
        Assert.Equal(loseReply ? State.Uncertain : State.Submitted, receipt.Outcome.State);
        Assert.Null(receipt.Latest(view));
        Assert.Equal(1, io.Reads);
        var row = deployment.CopyDetails();
        row.Generation = 5;
        row.ObservedGeneration = 4;
        row.Desired = 2;
        row.Ready = row.Updated = row.Available = 2;
        io.Respond = _ => Task.FromResult(Rows(row));
        var result = await receipt.RecheckAsync(view, deployment);
        Assert.False(result.Value!.ControllerObserved);
        Assert.True(result.Value.ReplicasReady);
        Assert.Equal(2, result.Value.Desired);
        io.Respond = _ => Task.FromResult(new Reply { State = State.Denied });
        var denied = await receipt.RecheckAsync(view, deployment);
        Assert.True(denied.IsStale);
        Assert.False(result.IsCurrent);
        session.Invalidate(browser.Lease);
        await Assert.ThrowsAsync<InvalidOperationException>(() => receipt.RecheckAsync(view, deployment));
        Assert.Equal(3, io.Reads);
        Assert.Equal(1, io.Confirms);
    }
}
