using Forehold.Diagnostics;
using Forehold.Hosting;
using Forehold.Runtime;
using System.Runtime.CompilerServices;

namespace Forehold.Application;

public sealed partial class EngineSession
{
    void RequireOperationTarget()
    {
        Lease.ThrowIfExpired();
        if (!OperationTarget) throw new ContainerIOException(ContainerIOFailure.Denied);
    }

    ContainerAttempt SelectedAttempt(Instance source)
    {
        RequireOperationTarget();
        var id = CheckExecution(source);
        return new(id, source.ContainerInstanceId[(id.Length + 1)..]);
    }

    public async IAsyncEnumerable<LogEntry> FollowLogsAsync(Instance source, EnginePin pin,
        [EnumeratorCancellation] CancellationToken token = default)
    {
        var attempt = SelectedAttempt(source);
        using var operation = connection.Tasks.Start(Lease, "follow logs");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(operation.Token, token);
        try
        {
            await using var logs = client.FollowLogsAsync(Lease, pin, attempt, stop.Token).GetAsyncEnumerator();
            while (true)
            {
                try
                {
                    if (!await logs.MoveNextAsync()) break;
                }
                catch (ContainerIOException e) when (e.Reason == ContainerIOFailure.Denied)
                {
                    operation.Complete(Outcome.Rejected);
                    throw;
                }
                Lease.ThrowIfExpired();
                stop.Token.ThrowIfCancellationRequested();
                var chunk = logs.Current;
                var channel = chunk.Channel switch
                {
                    LogStream.Stdout => Channel.Stdout,
                    LogStream.Stderr => Channel.Stderr,
                    _ => Channel.Combined
                };
                yield return new(source, DateTimeOffset.UtcNow, null, channel, chunk.Text, null);
            }
            operation.Complete(Outcome.Confirmed);
        }
        finally
        {
            if (stop.IsCancellationRequested) operation.Complete(Outcome.Canceled);
        }
    }

    public Task<TerminalReview> PreviewTerminalAsync(Instance source, ContainerShell shell,
        ExecAuthorization authorization, CancellationToken token = default) =>
        PreviewCommandAsync(source, "preview terminal",
            (writer, attempt, ct) => writer.PreviewTerminalAsync(attempt, shell, authorization, ct), token);

    public Task<TerminalReview> PreviewTerminalAsync(Instance source, string[] command,
        ExecAuthorization authorization, string? user = null, string? workingDir = null, CancellationToken token = default) =>
        PreviewCommandAsync(source, "preview terminal",
            (writer, attempt, ct) => writer.PreviewTerminalAsync(attempt, command, authorization, user, workingDir, ct), token);

    public Task<TerminalReview> PreviewExecAsync(Instance source, string[] command,
        ExecAuthorization authorization, string? user = null, string? workingDir = null, CancellationToken token = default) =>
        PreviewCommandAsync(source, "preview exec",
            (writer, attempt, ct) => writer.PreviewExecAsync(attempt, command, authorization, user, workingDir, ct), token);

    async Task<RuntimeClient.Writer> CommandWriterAsync(CancellationToken token)
    {
        try { return await WriterAsync(token); }
        catch (UnauthorizedAccessException) { throw new ContainerIOException(ContainerIOFailure.Denied); }
    }

    async Task<TerminalReview> PreviewCommandAsync(Instance source, string label,
        Func<RuntimeClient.Writer, ContainerAttempt, CancellationToken, Task<TerminalReview>> preview,
        CancellationToken token)
    {
        var attempt = SelectedAttempt(source);
        var review = await connection.Run<TerminalReview?>(label, async ct =>
        {
            try { return await preview(await CommandWriterAsync(ct), attempt, ct); }
            catch (ContainerIOException e) when (e.Reason == ContainerIOFailure.Denied) { return null; }
        }, token, result => result == null ? Outcome.Rejected : Outcome.Confirmed);
        return review ?? throw new ContainerIOException(ContainerIOFailure.Denied);
    }

    static Outcome CommandFailure(Exception e, CancellationTokenSource stop) =>
        stop.IsCancellationRequested ? Outcome.Canceled :
        e is UnauthorizedAccessException or ContainerIOException { Reason: ContainerIOFailure.Denied }
            ? Outcome.Rejected : Outcome.Unknown;

    public async Task<int?> ConfirmExecAsync(TerminalReview review, Stream stdout, Stream stderr,
        CancellationToken token = default)
    {
        RequireOperationTarget();
        using var operation = connection.Tasks.Start(Lease, "container exec");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(operation.Token, token);
        try
        {
            var writer = await CommandWriterAsync(stop.Token);
            var exit = await writer.ConfirmExecAsync(review, Lease, stdout, stderr, stop.Token);
            operation.Complete(exit.HasValue ? Outcome.Confirmed : Outcome.Unknown);
            return exit;
        }
        catch (Exception e)
        {
            operation.Complete(CommandFailure(e, stop));
            throw;
        }
    }

    /// <summary>Consumes the review once. Pass a token for the entire terminal session.
    /// Canceling it after this method returns disconnects the terminal.</summary>
    public async Task<RuntimeClient.ContainerTerminal> ConfirmTerminalAsync(TerminalReview review,
        CancellationToken token = default)
    {
        RequireOperationTarget();
        // Keep cancellation registered until the stream closes, beyond Connection.Run's deadline.
        var operation = connection.Tasks.Start(Lease, "container terminal");
        var stop = CancellationTokenSource.CreateLinkedTokenSource(operation.Token, token);
        RuntimeClient.ContainerTerminal terminal;
        try
        {
            var writer = await CommandWriterAsync(stop.Token);
            terminal = await writer.ConfirmTerminalAsync(review, Lease, stop.Token);
        }
        catch (Exception e)
        {
            operation.Complete(CommandFailure(e, stop));
            stop.Dispose();
            throw;
        }
        terminal.Closed.Register(() =>
        {
            operation.Complete(stop.IsCancellationRequested ? Outcome.Canceled :
                terminal.ExitCode.HasValue ? Outcome.Confirmed : Outcome.Unknown);
            stop.Dispose();
        });
        if (Lease.Lifetime.IsCancellationRequested || terminal.Closed.IsCancellationRequested)
        {
            terminal.Dispose();
            throw new OperationCanceledException();
        }
        return terminal;
    }
}
