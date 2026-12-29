using Forehold.Runtime;

namespace Forehold.Desktop;

// One provider instance per review. Identify is read-only. Preview binds the exact
// execution and shell and must not dispatch. Confirm consumes that grant once.
// Keep lifetime registered through EOF. Revoked means loss of authority, never EOF.
// Stream adapters transfer their callbacks to ConsoleSession.OpenAsync.
internal interface ITerminalProvider : IAsyncDisposable
{
    Task<TerminalGrant> PreviewAsync(ContainerShell shell, CancellationToken lifetime);
    Task<TerminalGrant> PreviewCommandAsync(string[] argv, bool tty, CancellationToken lifetime) =>
        throw new NotSupportedException();
    Task<int?> ExecAsync(Stream stdout, Stream stderr, CancellationToken lifetime) => throw new NotSupportedException();
    Task<ConsoleSession> ConfirmAsync(CancellationToken lifetime);
}

// Desktop engine readers can identify the target before requesting a writable review.
// Gateways instead return the verified identity with the selected shell's preview.
internal interface ITerminalAttempt : ITerminalProvider
{
    Task<TerminalIdentity> IdentifyAsync(CancellationToken lifetime);
}

internal sealed record TerminalIdentity(string Peer, string Fingerprint, string Execution);
internal sealed record TerminalGrant(Guid Generation, DateTimeOffset ExpiresAt, CancellationToken Revoked,
    TerminalIdentity? Identity = null);
