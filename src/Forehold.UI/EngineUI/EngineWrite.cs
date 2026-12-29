using Forehold.Connections;
using Forehold.Runtime;

namespace Forehold.Desktop;

// A binding describes one read session. Checking capabilities never contacts the engine.
internal sealed record EngineWriteHost(SessionLease Reader, EngineKind Kind, WriteVerification Verification,
    int ProfileNameLimit, bool RequiresStableDetail, bool ConfigureCreate,
    Func<RuntimeAction, bool> Granted, Func<RuntimeAction, ResourceRow?, IEngineWrite> Begin)
{
    internal bool Allows(RuntimeAction action) => !Reader.Lifetime.IsCancellationRequested &&
        action switch
        {
            RuntimeAction.Start or RuntimeAction.Stop or RuntimeAction.Restart or RuntimeAction.DeleteExited or RuntimeAction.DeleteForce => Granted(action),
            RuntimeAction.Create or RuntimeAction.RemoveImage or RuntimeAction.Pull => Granted(action),
            _ => false
        };

    // Bind the preview to the exact name, repository or inventory ID reviewed here.
    internal string AuthorizedTarget(RuntimeAction action, ResourceRow? selection, WriteInput input)
    {
        if (!Allows(action)) throw new UnauthorizedAccessException();
        return input switch
        {
            WriteInput.Container container when container.Action == action && selection?.Container != null &&
                action is RuntimeAction.Start or RuntimeAction.Stop or RuntimeAction.Restart or RuntimeAction.DeleteExited or RuntimeAction.DeleteForce
                => selection.Id,
            WriteInput.Pull pull when action == RuntimeAction.Pull => pull.Repository,
            WriteInput.RemoveImage when action == RuntimeAction.RemoveImage && selection?.Tags != null => selection.Id,
            WriteInput.Create create when action == RuntimeAction.Create && selection?.Tags != null &&
                (create.Options is not { } options || ConfigureCreate &&
                    options.Name == create.Name && options.ImageId == selection.Id) => create.Name,
            _ => throw new UnauthorizedAccessException()
        };
    }
}

internal enum WriteVerification { SocketFields, SocketHost, RemotePeer }

internal abstract record WriteInput
{
    internal sealed record Container(RuntimeAction Action) : WriteInput;
    internal sealed record Pull(string Repository, string Tag, string? Platform = null) : WriteInput;
    internal sealed record Create(string Name, CreateOptions? Options) : WriteInput;
    internal sealed record RemoveImage : WriteInput;
}

internal sealed record WritePin(string Identity, string Fingerprint, string? Execution = null, string? PeerEvidence = null);
internal sealed record WritePreview(Guid Generation, RuntimeAction Action, string Target, string Preview, DateTimeOffset ExpiresAt);

// Each review owns one plan on the active lease.
internal interface IEngineWrite
{
    Task<WritePin> ReviewAsync(CancellationToken token);
    Task<WritePreview> PreviewAsync(WriteInput input, CancellationToken token);
    SessionLease? CurrentWriter { get; }
    // Return to the UI context and check current after any asynchronous preflight.
    Task<WriteResult> ConfirmAsync(Func<bool> current, CancellationToken token);
    Task DiscardAsync();
    Task VerifyReaderAsync();
}
