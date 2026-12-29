using Forehold.Application;
using Forehold.Connections;
using Forehold.Diagnostics;
using Forehold.Runtime;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    sealed class EngineTerminalAttempt(EngineSession reader, EngineRow selected, Instance? pinned,
        Func<CancellationToken, Task<bool>> current) : ITerminalAttempt
    {
        SessionLease Lease => reader.Lease;
        TerminalIdentity? target;
        TerminalReview? ticket;

        static string CheckFingerprint(EngineSession engine, string? expected = null)
        {
            var fingerprint = engine.OperationFingerprint();
            if (expected != null && fingerprint != expected) throw new UnauthorizedAccessException();
            return fingerprint;
        }

        public async Task<TerminalIdentity> IdentifyAsync(CancellationToken lifetime)
        {
            var fingerprint = CheckFingerprint(reader);
            var peer = await reader.EngineIdentityAsync(lifetime);
            var current = await reader.OverviewAsync(selected.Source, lifetime);
            var source = current.Evidence.Source;
            if (current.State != "running" || source == selected.Source || pinned != null && source != pinned ||
                !source.ContainerInstanceId.StartsWith(selected.Source.WorkloadId + "/", StringComparison.Ordinal))
                throw new InvalidOperationException();
            CheckFingerprint(reader, fingerprint);
            return target = new(peer, fingerprint, source.ContainerInstanceId);
        }

        async Task<Instance> RecheckAsync(EngineSession engine, CancellationToken lifetime)
        {
            CheckFingerprint(reader, target!.Fingerprint);
            var lease = engine.Lease;
            if (lease != Lease ||
                await reader.EngineIdentityAsync(lifetime) != target.Peer)
                throw new UnauthorizedAccessException();
            var row = (await engine.ListAsync(lifetime)).Single(r => r.Source.WorkloadId == selected.Source.WorkloadId);
            if (row.State != "running" || !row.Names.SequenceEqual(selected.Names)) throw new InvalidOperationException();
            var current = await engine.OverviewAsync(row.Source, lifetime);
            var attempt = current.Evidence.Source;
            if (current.State != "running" || attempt.ContainerInstanceId != target.Execution ||
                attempt.Profile != Lease.ProfileId.ToString() || attempt.Generation != lease.Generation)
                throw new InvalidOperationException();
            CheckFingerprint(reader, target.Fingerprint);
            return attempt;
        }

        public Task<TerminalGrant> PreviewAsync(ContainerShell shell, CancellationToken lifetime) =>
            PreviewCommandAsync([shell == ContainerShell.Bash ? "/bin/bash" : "/bin/sh"], true, lifetime);

        public async Task<TerminalGrant> PreviewCommandAsync(string[] argv, bool tty, CancellationToken lifetime)
        {
            if (target == null || ticket != null) throw new InvalidOperationException();
            var attempt = await RecheckAsync(reader, lifetime);
            var grant = new ExecAuthorization(Lease, ExecPermission.InteractiveShell, lifetime);
            ticket = tty ? await reader.PreviewTerminalAsync(attempt, argv, grant, token: lifetime)
                : await reader.PreviewExecAsync(attempt, argv, grant, token: lifetime);
            if (ticket.Generation != Lease.Generation ||
                $"{ticket.Attempt.Id}/{ticket.Attempt.StartedAt}" != target.Execution)
                throw new UnauthorizedAccessException();
            return new(ticket.Generation, ticket.ExpiresAt, Lease.Lifetime);
        }

        public async Task<int?> ExecAsync(Stream stdout, Stream stderr, CancellationToken lifetime) =>
            await reader.ConfirmExecAsync(await Claim(lifetime), stdout, stderr, lifetime);

        async Task<TerminalReview> Claim(CancellationToken lifetime)
        {
            if (Interlocked.Exchange(ref ticket, null) is not { } review) throw new UnauthorizedAccessException();
            await RecheckAsync(reader, lifetime);
            if (!await current(lifetime) || review.ExpiresAt <= DateTimeOffset.UtcNow) throw new UnauthorizedAccessException();
            lifetime.ThrowIfCancellationRequested();
            return review;
        }

        public async Task<ConsoleSession> ConfirmAsync(CancellationToken lifetime)
        {
            var peer = await reader.ConfirmTerminalAsync(await Claim(lifetime), lifetime);
            return await ConsoleSession.FromContainerAsync(peer, lifetime);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

internal sealed partial class ConsoleSession
{
    // ContainerTerminal.Closed also fires on clean EOF. Supply the host's
    // authorization/lease lifetime separately, never the stream's Closed token.
    internal static Task<ConsoleSession> FromContainerAsync(RuntimeClient.ContainerTerminal peer, CancellationToken lifetime) =>
        OpenAsync(lifetime, peer.ReadAsync, peer.WriteAsync,
            (columns, rows, token) => new(peer.ResizeAsync(columns, rows, token)),
            () => peer.ExitCode, () => { peer.Dispose(); return ValueTask.CompletedTask; });
}
