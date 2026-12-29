using Forehold.Hosting;
using Forehold.Diagnostics;
using Forehold.Runtime;
using Forehold.Service.Tests;
using Xunit;

namespace Forehold.Desktop;

public partial class WebEngineBrowserTests
{
    sealed class PinGuard(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }

    readonly SemaphoreSlim detail = new(1, 1);
    async Task<IDisposable> Acquire(CancellationToken token)
    {
        await detail.WaitAsync(token);
        return new PinGuard(detail);
    }

    static Instance Row(Instance attempt) =>
        new(attempt.Profile, attempt.Generation, attempt.WorkloadId, attempt.WorkloadId);

    [Theory]
    [InlineData("close")]
    [InlineData("task")]
    [InlineData("exit")]
    public async Task WebTerminalOwnsReviewUntilAttachedAndSessionUntilRetirement(string end)
    {
        await using var fixture = new WebAuthTests();
        grant = await fixture.BrowserGrants();
        await using var slot = new DesktopSlot(tasks);
        var (reader, source) = await Select(slot);
        using var tab = new CancellationTokenSource();
        await using var provider = new WebTerminal(reader, Row(source), source, Acquire);
        Assert.Equal(3, calls.Count);
        var preview = await provider.ReviewAsync(ContainerShell.Bash, tab.Token);
        Assert.Equal("/bin/bash", preview.Shell);
        Assert.Equal("docker/fixture", preview.Identity);
        Assert.Equal("unix/0/1/123", preview.Fingerprint);
        Assert.Equal(source, preview.Attempt);
        Assert.Equal(4, calls.Count);
        var metrics = Acquire(tab.Token);
        Assert.False(metrics.IsCompleted);
        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.ReviewAsync(ContainerShell.Sh, tab.Token));
        var opening = provider.AttachAsync(tab.Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.AttachAsync(tab.Token));
        await using var stream = await opening;
        using var next = await metrics.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(provider.Lifetime.IsCancellationRequested);
        Assert.Single(calls, call => call.Route == "engine/exec-confirm");
        Assert.Equal(5, calls.Count);
        if (end == "exit")
        {
            await fixture.Output(Array.Empty<byte>());
            Assert.Equal(0, await stream.ReadAsync(new byte[1], default));
            Assert.Equal(17, stream.ExitCode);
            // A console send may already have begun before its reader observes EOF.
            await stream.WriteAsync(new byte[] { 1 }, provider.Lifetime);
            await stream.ResizeAsync(80, 24, provider.Lifetime);
            Assert.False(provider.Lifetime.IsCancellationRequested);
            Assert.Equal(Outcome.Confirmed, tasks.Snapshot().Last().State);
            tab.Cancel();
            Assert.True(provider.Lifetime.IsCancellationRequested);
        }
        else
        {
            if (end == "task") Assert.True(tasks.Cancel(Assert.Single(tasks.Snapshot(), t => t.State == Outcome.Running).Id));
            else tab.Cancel();
            await fixture.Closed(0);
            Assert.True(provider.Lifetime.IsCancellationRequested);
            Assert.True(stream.Lifetime.IsCancellationRequested);
        }
        Assert.Equal(5, calls.Count);
    }

    [Theory]
    [InlineData("dismiss")]
    [InlineData("replacement")]
    [InlineData("canceled")]
    [InlineData("denied")]
    [InlineData("managed")]
    [InlineData("queued")]
    public async Task WebTerminalNeverConfirmsUnapprovedOrDisplacedReview(string reason)
    {
        if (reason == "denied") scopes = """["follow"]""";
        managed = reason == "managed";
        await using var slot = new DesktopSlot(tasks);
        var (reader, source) = await Select(slot);
        using var tab = new CancellationTokenSource();
        var row = Row(source);
        await using (var provider = new WebTerminal(reader, row, null, Acquire))
        {
            if (reason == "queued")
            {
                using var read = await Acquire(default);
                var review = provider.ReviewAsync(ContainerShell.Sh, tab.Token);
                tab.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => review);
            }
            else if (reason == "denied")
                await Assert.ThrowsAsync<UnauthorizedAccessException>(() => provider.ReviewAsync(ContainerShell.Sh, tab.Token));
            else
            {
                var review = await provider.ReviewAsync(ContainerShell.Sh, tab.Token);
                Assert.Equal(source, review.Attempt);
                Assert.Equal(0, detail.CurrentCount);
                if (reason == "replacement")
                {
                    attempt = Container + "/2026-01-02T00:00:00Z";
                    await reader.OverviewAsync(row, default);
                    await Assert.ThrowsAsync<InvalidOperationException>(() => provider.AttachAsync(tab.Token));
                }
                if (reason == "canceled")
                {
                    tab.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.AttachAsync(tab.Token));
                }
            }
        }
        Assert.Equal(1, detail.CurrentCount);
        Assert.DoesNotContain(calls, c => c.Route == "engine/exec-confirm");
        var reviewed = reason is "managed" or "dismiss" or "replacement" or "canceled";
        Assert.Equal(reviewed ? 1 : 0, calls.Count(c => c.Route == "engine/exec-review"));
        Assert.Equal(reviewed ? 1 : 0, calls.Count(c => c.Route == "engine/discard"));
        if (reason is "queued" or "denied") Assert.Equal(3, calls.Count);
    }
}
