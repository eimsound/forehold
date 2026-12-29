#if FOREHOLD_WEB
using Forehold.Connections;
using Forehold.Hosting;
using Forehold.Runtime;
using ServerSession = Forehold.Desktop.EngineSession;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    private partial EngineWriteHost? BindWrites() => Engine is { CanWrite: true } reader
        ? new(reader.Lease, reader.Kind, WriteVerification.SocketFields, ProfileNameLimit: 80,
            RequiresStableDetail: true, reader.CanConfigureCreate, reader.Allows,
            (action, row) => new ServerEngineWrite(tasks, reader, action, row))
        : null;

    // The browser slot owns a review on the reader's workspace channel. Only
    // Forehold.Service can turn the returned confirmation into an engine operation.
    sealed class ServerEngineWrite(TaskRegistry tasks, ServerSession reader, RuntimeAction action,
        ResourceRow? selection) : IEngineWrite
    {
        ServerSession? writer;
        WebRuntimePlan? ticket;
        WritePin? pin;
        public SessionLease? CurrentWriter => writer?.Lease;

        public async Task<WritePin> ReviewAsync(CancellationToken token)
        {
            var (operation, proof) = await reader.BindWriteAsync(tasks, action, selection, token);
            writer = operation;
            return pin = new(proof.Identity, proof.Fingerprint, proof.Execution);
        }

        public async Task<WritePreview> PreviewAsync(WriteInput input, CancellationToken token)
        {
            var plan = await (input switch
            {
                WriteInput.Pull pull => writer!.PreviewAsync(pull.Repository, pull.Tag, token, platform: pull.Platform),
                WriteInput.Create create => writer!.PreviewAsync(create.Name, "", token, create.Options),
                WriteInput.Container or WriteInput.RemoveImage => writer!.PreviewAsync("", "", token),
                _ => throw new UnauthorizedAccessException()
            });
            ticket = plan;
            return new(plan.Generation, plan.Action, plan.Target, plan.Preview, plan.ExpiresAt);
        }

        public Task<WriteResult> ConfirmAsync(Func<bool> current, CancellationToken token)
        {
            var plan = Interlocked.Exchange(ref ticket, null);
            if (plan == null || !current()) return Task.FromResult(new WriteResult(WriteState.Rejected));
            return Task.Run(async () =>
            {
                try { reader.Lease.ThrowIfExpired(); }
                catch (OperationCanceledException) { return new WriteResult(WriteState.Rejected); }
                return await writer!.ConfirmAsync(plan, token);
            }, token);
        }

        public Task DiscardAsync() => writer?.CloseAsync() ?? Task.CompletedTask;

        public async Task VerifyReaderAsync()
        {
            reader.Lease.ThrowIfExpired();
            if (await reader.EngineIdentityAsync(reader.Lease.Lifetime) != pin!.Identity)
                throw new UnauthorizedAccessException();
            reader.Lease.ThrowIfExpired();
        }
    }
}
#endif
