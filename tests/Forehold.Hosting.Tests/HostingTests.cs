using Forehold.Connections;
using Forehold.Hosting;
using Xunit;

public class HostingTests
{
    private static SessionLease Open(Session session, bool readOnly = true)
        => session.Activate(Profile.Create("/socket"), "/socket", "user", "hash", readOnly);

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void ActiveChangesTrackOnlyLiveOperations()
    {
        using var session = new Session();
        var lease = Open(session);
        var registry = new TaskRegistry(historyLimit: 0);
        var changes = new List<Outcome[]>();
        registry.ActiveChanged += () => changes.Add(registry.Snapshot().Select(t => t.State).ToArray());
        using var read = registry.Start(lease, "read");
        Assert.True(registry.Cancel(read.Id));
        Assert.True(registry.Cancel(read.Id));
        read.Complete(Outcome.Canceled);
        Assert.False(registry.Cancel(read.Id));
        using var run = registry.Start(lease, "work");
        run.Complete(Outcome.Confirmed);
        using var failed = registry.Start(lease, "other");
        failed.Complete(Outcome.Rejected);
        Assert.Equal(7, changes.Count);
        Assert.Equal([Outcome.Running], changes[0]);
        Assert.Equal([Outcome.CancelRequested], changes[1]);
        foreach (var i in new[] { 2, 4, 6 }) Assert.Empty(changes[i]);
        Assert.Empty(registry.Snapshot());
    }

    [Fact]
    public void Confirmation()
    {
        var clock = new Clock();
        using var session = new Session();
        ActionPlan Plan(SessionLease l) => new(l, "frozen", TimeSpan.FromMinutes(1), clock);
        var passive = Open(session);
        Assert.Throws<UnauthorizedAccessException>(() => Plan(passive));
        var lease = Open(session, false);
        var plan = Plan(lease);
        Assert.Equal("frozen", plan.Confirm(lease));
        Assert.Throws<InvalidOperationException>(() => plan.Confirm(lease));
        plan = Plan(lease);
        clock.Now += TimeSpan.FromMinutes(1);
        Assert.Throws<TimeoutException>(() => plan.Confirm(lease));
        plan = Plan(lease);
        var next = Open(session, false);
        Assert.Throws<UnauthorizedAccessException>(() => plan.Confirm(next));
        Assert.Throws<OperationCanceledException>(() => plan.Confirm(lease));
    }

    [Fact]
    public async Task TasksAndReaders()
    {
        using var session = new Session();
        var lease = Open(session);
        var tasks = new TaskRegistry(1);
        using var first = tasks.Start(lease, "one");
        using var forward = tasks.Start(lease, "forward");
        Assert.True(tasks.Cancel(first.Id));
        Assert.True(first.Token.IsCancellationRequested);
        Assert.False(forward.Token.IsCancellationRequested);
        first.Complete(Outcome.Canceled);
        var pool = new SharedReads<string, MemoryStream>();
        var a = pool.Acquire(lease, "key", _ => new());
        var b = pool.Acquire(lease, "key", _ => throw new Exception());
        a.Dispose();
        Assert.True(b.Value.CanRead);
        b.Dispose();
        Assert.False(a.Value.CanRead);
        using var active = pool.Acquire(lease, "key", _ => new());
        session.Invalidate(lease);
        Assert.True(SpinWait.SpinUntil(() => !active.Value.CanRead, 3000));
        Assert.Throws<OperationCanceledException>(() => pool.Acquire(lease, "key", _ => new()));
        await Task.Delay(Timeout.Infinite, forward.Token).ContinueWith(_ => {}).WaitAsync(TimeSpan.FromSeconds(3));
        forward.Complete(Outcome.Unconfirmed);
        Assert.Equal(Outcome.Unconfirmed, Assert.Single(tasks.Snapshot()).State);
    }
}
