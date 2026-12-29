using Forehold.Diagnostics;
using Forehold.Hosting;
using Forehold.Runtime;

namespace Forehold.Desktop;

// The gateway stores one overview and binds a review to that exact selection.
// Hold the detail gate through attachment, never through the interactive session.
internal sealed partial class WebTerminal(EngineSession reader, Instance source, Instance? pin,
    Func<CancellationToken, Task<IDisposable>> acquire) : IAsyncDisposable
{
    Func<CancellationToken, Task<IDisposable>>? acquirePin = acquire;
    IDisposable? guard;
    CancellationToken owner;
    WebExecReview? pending;
    CancellationTokenSource? authority;
    CancellationTokenRegistration canceled;
    internal CancellationToken Lifetime { get; private set; }

    internal async Task<WebExecReview> ReviewAsync(ContainerShell shell, CancellationToken lifetime, string[]? argv = null, bool tty = true)
    {
        if (!reader.CanExec || !lifetime.CanBeCanceled) throw new UnauthorizedAccessException();
        if (Interlocked.Exchange(ref acquirePin, null) is not { } enter) throw new InvalidOperationException();
        lifetime.ThrowIfCancellationRequested();
        owner = lifetime;
        authority = CancellationTokenSource.CreateLinkedTokenSource(lifetime, reader.Lease.Lifetime,
            reader.Channel.Lifetime, WebApi.PageLifetime);
        Lifetime = authority.Token;
        try
        {
            Lifetime.ThrowIfCancellationRequested();
            guard = await enter(Lifetime);
            Lifetime.ThrowIfCancellationRequested();
            // DetailRead restores a displaced detail pin. Only Summary may have no pin yet.
            var attempt = pin ?? (await reader.OverviewAsync(source, Lifetime)).Evidence.Source;
            if (attempt.WorkloadId != source.WorkloadId || attempt == source) throw new InvalidOperationException();
            return pending = argv == null ? await reader.ReviewExecAsync(attempt, shell, Lifetime)
                : tty ? await reader.PreviewTerminalAsync(attempt, argv, token: Lifetime)
                : await reader.PreviewExecAsync(attempt, argv, token: Lifetime);
        }
        catch
        {
            ReleasePin();
            throw;
        }
    }

    void ReleasePin() => Interlocked.Exchange(ref guard, null)?.Dispose();

    internal async Task<WebEngineStream> AttachAsync(CancellationToken lifetime)
    {
        if (Interlocked.Exchange(ref pending, null) is not { } review) throw new InvalidOperationException();
        try
        {
            if (lifetime != owner)
            {
                await reader.DiscardExecAsync(review);
                throw new UnauthorizedAccessException();
            }
            var peer = await reader.ConfirmExecAsync(review, approved: true, Lifetime);
            // Task cancellation revokes the tab. Clean EOF leaves its history readable.
            canceled = peer.Lifetime.Register(() => _ = authority!.CancelAsync());
            return peer;
        }
        finally { ReleasePin(); }
    }

    // TerminalTab cancels its lifetime and drains pending work before disposal.
    public async ValueTask DisposeAsync()
    {
        acquirePin = null;
        ReleasePin();
        if (authority == null) return;
        try
        {
            await authority.CancelAsync();
            await canceled.DisposeAsync();
            if (Interlocked.Exchange(ref pending, null) is { } review)
            {
                try { await reader.DiscardExecAsync(review); }
                catch (InvalidOperationException) { /* A newer review already replaced this one. */ }
            }
        }
        finally { authority.Dispose(); authority = null; }
    }
}

#if FOREHOLD_WEB || WEB_TERMINAL_TEST
internal sealed partial class WebTerminal : ITerminalProvider
{
    public async Task<TerminalGrant> PreviewAsync(ContainerShell shell, CancellationToken lifetime)
    {
        var review = await ReviewAsync(shell, lifetime);
        // A clock difference must not hold the overview past the engine's one-minute review window.
        var deadline = DateTimeOffset.UtcNow.AddMinutes(1);
        return new(reader.Lease.Generation, review.ExpiresAt < deadline ? review.ExpiresAt : deadline, Lifetime,
            new(review.Identity, review.Fingerprint, review.Attempt.ContainerInstanceId));
    }

    public async Task<TerminalGrant> PreviewCommandAsync(string[] argv, bool tty, CancellationToken lifetime)
    {
        var review = await ReviewAsync(default, lifetime, argv, tty);
        return new(reader.Lease.Generation, review.ExpiresAt, Lifetime,
            new(review.Identity, review.Fingerprint, review.Attempt.ContainerInstanceId));
    }

    public async Task<int?> ExecAsync(Stream stdout, Stream stderr, CancellationToken lifetime)
    {
        if (lifetime != owner || Interlocked.Exchange(ref pending, null) is not { } review)
            throw new InvalidOperationException();
        try { return await reader.ConfirmExecAsync(review, stdout, stderr, Lifetime); }
        finally { ReleasePin(); }
    }

    public async Task<ConsoleSession> ConfirmAsync(CancellationToken lifetime)
    {
        var peer = await AttachAsync(lifetime);
        // Console shutdown may run before cancellation reaches the stream's linked source.
        ValueTask Close() => Lifetime.IsCancellationRequested ? new(peer.Close(Outcome.Canceled)) : peer.DisposeAsync();

        // The stream releases its cancellation links on EOF. History still belongs to the tab.
        return await ConsoleSession.OpenAsync(Lifetime, peer.ReadAsync, peer.WriteAsync, peer.ResizeAsync,
            () => peer.ExitCode, Close);
    }
}
#endif
