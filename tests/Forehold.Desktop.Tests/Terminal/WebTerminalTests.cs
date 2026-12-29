using Forehold.Connections;
using Forehold.Desktop.Tests;
using Forehold.Diagnostics;
using Forehold.Hosting;
using Forehold.Runtime;
using Fuju.Terminal;
using Fuju.Testing;
using Xunit;

namespace Forehold.Desktop;

// Run the Web provider and engine stream against the native console. Hold the
// Exit frame during socket close so sends deterministically race the final read.
internal sealed class WebStream : IAsyncDisposable
{
    public const int MaxChunk = 16384;
    public bool Duplex => true;
    public readonly TaskCompletionSource Exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public volatile bool ReceivedExit;
    public volatile bool Broken, ExitOnWrite;

    public async ValueTask<(int Count, int? ExitCode)> ReadAsync(Memory<byte> buffer, CancellationToken token)
    {
        await Exit.Task.WaitAsync(token);
        return (0, 17);
    }

    public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken token)
    {
        if (ExitOnWrite && !data.IsEmpty) ReceivedExit = true;
        ObjectDisposedException.ThrowIf(ReceivedExit || Broken, this);
        return ValueTask.CompletedTask;
    }

    public ValueTask ResizeAsync(ushort columns, ushort rows, CancellationToken token) => WriteAsync(default, token);
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal static class WebApi { public static CancellationToken PageLifetime => default; }
internal sealed record WebExecReview(Instance Attempt, string Identity, string Fingerprint, DateTimeOffset ExpiresAt);

internal sealed partial class EngineSession(SessionLease lease, TaskRegistry tasks, WebStream socket)
{
    public SessionLease Lease => lease;
    public SessionLease Channel => lease;
    public bool CanExec => true;
    public bool RevokeOnAttach;
    public Task<Forehold.Application.Overview> OverviewAsync(Instance source, CancellationToken token) => throw new NotSupportedException();
    public Task<WebExecReview> ReviewExecAsync(Instance pin, ContainerShell shell, CancellationToken token) =>
        Task.FromResult(new WebExecReview(pin, "docker/fixture", "unix/0/1/123", DateTimeOffset.UtcNow.AddMinutes(1)));
    public Task<WebExecReview> PreviewTerminalAsync(Instance pin, string[] argv, CancellationToken token) =>
        ReviewExecAsync(pin, default, token);
    public Task<WebExecReview> PreviewExecAsync(Instance pin, string[] argv, CancellationToken token) =>
        ReviewExecAsync(pin, default, token);
    public Task<int?> ConfirmExecAsync(WebExecReview review, Stream stdout, Stream stderr, CancellationToken token) =>
        Task.FromResult<int?>(0);
    public Task DiscardExecAsync(WebExecReview review) => Task.CompletedTask;
    public Task<WebEngineStream> ConfirmExecAsync(WebExecReview review, bool approved, CancellationToken token)
    {
        var operation = tasks.Start(lease, "terminal");
        var stop = CancellationTokenSource.CreateLinkedTokenSource(operation.Token, token);
        var peer = new WebEngineStream(socket, operation, stop, lease.ThrowIfExpired);
        if (RevokeOnAttach) stop.Cancel();
        return Task.FromResult(peer);
    }

    static Forehold.Desktop.Messages.Snapshot Words => UiText.Words;
    Task<WebEngineStream> OpenFollowAsync(Instance source, Func<CancellationToken, Task<IDisposable>>? enter,
        CancellationToken token) => throw new NotSupportedException();
}

[Collection(nameof(DesktopScreenshotCollection))]
public sealed class WebTerminalTests : IAsyncLifetime
{
    static readonly TimeSpan Bound = TimeSpan.FromSeconds(5);
    readonly Session owner = new();
    readonly CancellationTokenSource tab = new();
    readonly TaskRegistry tasks = new();
    readonly WebStream socket = new();
    readonly EngineSession reader;
    readonly WebTerminal provider;
    TerminalGrant grant = null!;

    public WebTerminalTests()
    {
        var profile = Profile.ForTarget(new SocketTarget(SocketKind.Docker), "/fixture.sock");
        var lease = owner.Activate(profile, profile.LocalPath, "docker", "fixture");
        reader = new(lease, tasks, socket);
        var row = new Instance("fixture", lease.Generation, "id", "id");
        var pin = new Instance("fixture", lease.Generation, "id", "id/start");
        provider = new(reader, row, pin, _ => Task.FromResult<IDisposable>(new SemaphoreSlim(1)));
    }

    public async Task InitializeAsync() => grant = await provider.PreviewAsync(ContainerShell.Sh, tab.Token);

    public async Task DisposeAsync()
    {
        await provider.DisposeAsync();
        tab.Dispose();
        owner.Dispose();
    }

    [Fact]
    public async Task AlreadyCanceledPeerRevokesGrantBeforeConsoleOpens()
    {
        reader.RevokeOnAttach = true;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.ConfirmAsync(tab.Token));
        Assert.True(grant.Revoked.IsCancellationRequested);
        Assert.Equal(Outcome.Canceled, Assert.Single(tasks.Snapshot()).State);
    }

    [Theory]
    [InlineData("task")]
    [InlineData("tab")]
    [InlineData("lease")]
    public async Task RevocationCancelsConnectedConsole(string reason)
    {
        await using var session = await provider.ConfirmAsync(tab.Token);
        Assert.Equal(ConsoleStatus.Connected, session.Status);
        if (reason == "task") Assert.True(tasks.Cancel(Assert.Single(tasks.Snapshot()).Id));
        else if (reason == "lease") Assert.True(owner.Invalidate(reader.Lease));
        else tab.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.Completion.WaitAsync(Bound));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.Delay(Timeout.Infinite, grant.Revoked).WaitAsync(Bound));
        Assert.Equal(ConsoleStatus.Closed, session.Status);
        Assert.Equal(Outcome.Canceled, Assert.Single(tasks.Snapshot()).State);
    }

    [Theory]
    [InlineData("idle")]
    [InlineData("write")]
    [InlineData("resize")]
    public async Task ExitKeepsHistoryUntilAuthorityEnds(string race)
    {
        await using var session = await provider.ConfirmAsync(tab.Token);
        if (race != "idle")
        {
            using var ui = UITest.Mount(() => session.View(new()));
            var terminal = ui.Find<TerminalNode>().Session;
            socket.ExitOnWrite = race == "write";
            socket.ReceivedExit = race == "resize";
            ui.Await(race == "resize" ? terminal.ResizeAsync(95, 28) : terminal.SendTextAsync("input"));
            Assert.True(socket.ReceivedExit);
        }
        socket.ReceivedExit = true;
        socket.Exit.SetResult();
        await session.Completion.WaitAsync(Bound);
        Assert.Equal(17, session.ExitCode);
        Assert.Equal(ConsoleStatus.Exited, session.Status);
        Assert.False(grant.Revoked.IsCancellationRequested);
        var operation = Assert.Single(tasks.Snapshot());
        Assert.Equal(Outcome.Confirmed, operation.State);
        Assert.False(tasks.Cancel(operation.Id));

        if (race == "idle") Assert.True(owner.Invalidate(reader.Lease));
        else tab.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.Delay(Timeout.Infinite, grant.Revoked).WaitAsync(Bound));
        Assert.Equal(ConsoleStatus.Closed, session.Status);
    }

    [Fact]
    public async Task SocketFailureWithoutExitStillFaultsConsole()
    {
        await using var session = await provider.ConfirmAsync(tab.Token);
        using var ui = UITest.Mount(() => session.View(new()));
        socket.Broken = true;
        ui.Type(ui.Find<TerminalNode>(), "input");
        ui.RunUntil(() => session.Completion.IsCompleted);
        Assert.Equal(ConsoleStatus.Failed, session.Status);
        Assert.IsType<InvalidDataException>(session.Completion.Exception!.InnerException);
        Assert.Equal(Outcome.Unknown, Assert.Single(tasks.Snapshot()).State);
    }
}
