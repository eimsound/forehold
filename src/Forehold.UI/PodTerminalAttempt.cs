using Forehold.Application;
using Forehold.Desktop.Cluster;
using Forehold.Runtime;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    sealed class PodTerminalAttempt : ITerminalAttempt
    {
        PodStreamTarget? target;
        PodReview? review;
        readonly TerminalIdentity identity;
        readonly CancellationToken revoked;

        internal PodTerminalAttempt(PodStreamTarget target, CancellationToken revoked) =>
            (this.target, identity, this.revoked) = (target, target.Identify(), revoked);

        public Task<TerminalIdentity> IdentifyAsync(CancellationToken lifetime)
        {
            lifetime.ThrowIfCancellationRequested();
            return Task.FromResult(identity);
        }

        public async Task<TerminalGrant> PreviewAsync(ContainerShell shell, CancellationToken lifetime)
        {
            if (target is not { } selected || review != null) throw new InvalidOperationException();
            review = await selected.Prepare(shell switch
            {
                ContainerShell.Sh => PodShell.Sh,
                ContainerShell.Bash => PodShell.Bash,
                _ => throw new ArgumentException(nameof(shell))
            }, lifetime);
            return new(selected.Attempt.Generation, selected.Expires, revoked);
        }

        public async Task<TerminalGrant> PreviewCommandAsync(string[] argv, bool tty, CancellationToken lifetime)
        {
            if (target is not { } selected || review != null) throw new InvalidOperationException();
            review = await selected.Prepare(null, lifetime, argv, tty);
            return new(selected.Attempt.Generation, selected.Expires, revoked);
        }

        public async Task<int?> ExecAsync(Stream stdout, Stream stderr, CancellationToken lifetime)
        {
            if (Interlocked.Exchange(ref review, null) is not { Terminal: false } plan ||
                Interlocked.Exchange(ref target, null) is not { } selected) throw new InvalidOperationException();
            await using var peer = await selected.Start(plan, lifetime);
            var bytes = new byte[16384];
            while (await peer.ReadAsync(bytes, lifetime) is var count && count > 0)
                await stdout.WriteAsync(bytes.AsMemory(0, count), lifetime);
            return peer.ExitCode;
        }

        public async Task<ConsoleSession> ConfirmAsync(CancellationToken lifetime)
        {
            if (Interlocked.Exchange(ref review, null) is not { } plan ||
                Interlocked.Exchange(ref target, null) is not { } selected) throw new InvalidOperationException();
            var peer = await selected.Start(plan, lifetime);
            return await ConsoleSession.OpenAsync(lifetime, peer.ReadAsync, peer.WriteAsync, peer.ResizeAsync,
                () => peer.ExitCode, peer.DisposeAsync);
        }

        public ValueTask DisposeAsync()
        {
            target = null;
            review = null;
            return ValueTask.CompletedTask;
        }
    }
}
