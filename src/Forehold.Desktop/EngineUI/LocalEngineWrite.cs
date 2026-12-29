#if !FOREHOLD_WEB
using Forehold.Application;
using Forehold.Connections;
using Forehold.Runtime;
using LocalSession = Forehold.Application.EngineSession;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    internal Func<SessionLease, EngineWriteHost>? WriteHostFactory { get; init; }

    private partial EngineWriteHost? BindWrites()
    {
        if (Engine is not { } reader || !VerifiedReader(reader)) return null;
        if (WriteHostFactory != null) return WriteHostFactory(reader.Lease);
        var verification = EngineTarget(reader.Lease.Profile) is SocketTarget
            ? WriteVerification.SocketHost : WriteVerification.RemotePeer;
        return new(reader.Lease, reader.Kind, verification, ProfileNameLimit: 2048,
            RequiresStableDetail: true, ConfigureCreate: true, _ => true,
            (action, row) => new LocalEngineWrite(reader, row, overview));
    }

    sealed class LocalEngineWrite(LocalSession reader,
        ResourceRow? selection, Overview? detail) : IEngineWrite
    {
        RuntimePlan? ticket;
        WritePin? pin;
        public SessionLease? CurrentWriter => reader.Lease;

        public async Task<WritePin> ReviewAsync(CancellationToken token)
        {
            var proof = await Task.Run(async () =>
            {
                var fingerprint = reader.OperationFingerprint();
                var identity = await reader.EngineIdentityAsync(token);
                CheckDisplay(identity, 2048);
                string? execution = null;
                if (selection?.Container is { } row)
                {
                    var current = await reader.OverviewAsync(row.Source, token);
                    var attempt = current.Evidence.Source;
                    if (current.State != row.State || detail != null && detail.Evidence.Source != attempt ||
                        row.State == "running" && attempt == row.Source) throw new InvalidOperationException();
                    execution = attempt.ContainerInstanceId;
                    CheckDisplay(execution, 256);
                }
                if (reader.OperationFingerprint() != fingerprint) throw new UnauthorizedAccessException();
                return new WritePin(identity, fingerprint, execution);
            }, token);
            return pin = proof with { PeerEvidence = OperationEvidence(reader.Lease, proof.Identity, proof.Fingerprint) };
        }

        void CheckFingerprint()
        {
            reader.Lease.ThrowIfExpired();
            if (reader.OperationFingerprint() != pin?.Fingerprint) throw new UnauthorizedAccessException();
        }

        StandaloneSelection ReviewedContainer()
        {
            var original = selection!.Container!;
            if (original.Source.Generation != reader.Lease.Generation ||
                original.Source.Profile != reader.Lease.ProfileId.ToString() ||
                original.Source.WorkloadId != selection.Id || selection.Id.Any(char.IsAsciiLetterUpper))
                throw new UnauthorizedAccessException();
            return new(original.Source, original.Names, original.State, Managed: original.ManagedBy != ContainerManager.None,
                Execution: pin!.Execution ?? throw new UnauthorizedAccessException());
        }

        public Task<WritePreview> PreviewAsync(WriteInput input, CancellationToken token) => Task.Run(async () =>
        {
            CheckFingerprint();
            EngineOperation operation = input switch
            {
                WriteInput.Pull pull => new EngineOperation.Pull(pull.Repository, pull.Tag, pull.Platform),
                WriteInput.Create create => new EngineOperation.Create(create.Name, selection!.Id, create.Options),
                WriteInput.RemoveImage => new EngineOperation.RemoveImage(selection!.Id),
                WriteInput.Container container => new EngineOperation.Container(container.Action, ReviewedContainer()),
                _ => throw new UnauthorizedAccessException()
            };
            var plan = ticket = await reader.PreviewWriteAsync(operation, token);
            CheckFingerprint();
            return new WritePreview(plan.Generation, plan.Action, plan.Target, plan.Preview, plan.ExpiresAt);
        }, token);

        public async Task<WriteResult> ConfirmAsync(Func<bool> current, CancellationToken token)
        {
            var plan = Interlocked.Exchange(ref ticket, null);
            if (plan == null) return new(WriteState.Rejected);
            try
            {
                await Task.Run(async () =>
                {
                    CheckFingerprint();
                    if (selection?.Container != null) await reader.RevalidateContainerAsync(ReviewedContainer(), token);
                }, token);
            }
            catch (Exception) { return new(WriteState.Rejected); }

            if (!current()) return new(WriteState.Rejected);
            return await Task.Run(() => reader.ConfirmAsync(plan, token), token);
        }

        public Task DiscardAsync() { Interlocked.Exchange(ref ticket, null); return Task.CompletedTask; }

        public Task VerifyReaderAsync() => Task.Run(async () =>
        {
            CheckFingerprint();
            if (await reader.EngineIdentityAsync(reader.Lease.Lifetime) != pin!.Identity)
                throw new UnauthorizedAccessException();
            CheckFingerprint();
        });
    }
}
#endif
