using System.Collections.Immutable;
using Forehold.Diagnostics;
using Forehold.Runtime;

namespace Forehold.Application;

// Legacy writers reselect the reader's full ID on a separate generation.
// Managed is navigation metadata. Execution optionally pins a specific start.
public sealed record StandaloneSelection(Instance Source, ImmutableArray<string> Names, string? State,
    bool Managed, string? Execution = null);

public abstract record EngineOperation
{
    private EngineOperation() { }

    public sealed record Container(RuntimeAction Action, StandaloneSelection Selection) : EngineOperation;
    public sealed record Pull(string Repository, string Tag, string? Platform = null) : EngineOperation;
    public sealed record Create(string Name, string ImageId, CreateOptions? Options) : EngineOperation;
    public sealed record RemoveImage(string ImageId) : EngineOperation;
}

public sealed partial class EngineSession
{
    public Task<EngineRow> RevalidateStandaloneAsync(StandaloneSelection original, CancellationToken token) =>
        RevalidateContainerAsync(original, token);

    public async Task<EngineRow> RevalidateContainerAsync(StandaloneSelection original, CancellationToken token = default)
    {
        var id = original.Source.WorkloadId;
        if ((connection.Writer == null && original.Source.Generation != Lease.Generation) ||
            original.Source.Profile != Lease.ProfileId.ToString() ||
            original.Source.ContainerInstanceId != id)
            throw new UnauthorizedAccessException();

        var expected = Source(id);
        var current = (await ListAsync(token)).SingleOrDefault(row => row.Source == expected);
        if (current == null || current.State != original.State ||
            !current.Names.SequenceEqual(original.Names)) throw new InvalidOperationException();

        if (original.Execution is { } execution)
        {
            var observed = await OverviewAsync(current.Source, token);
            if (observed.State != original.State || observed.Evidence.Source.ContainerInstanceId != execution)
                throw new InvalidOperationException();
        }
        return current;
    }

    public async Task<RuntimePlan> PreviewWriteAsync(EngineOperation operation, CancellationToken token) =>
        operation switch
        {
            EngineOperation.Container c when c.Action is RuntimeAction.Start or RuntimeAction.Stop or
                RuntimeAction.Restart or RuntimeAction.DeleteExited or RuntimeAction.DeleteForce =>
                await PreviewContainerAsync(c.Action, (await RevalidateContainerAsync(c.Selection, token)).Source, token),
            EngineOperation.Pull pull => await PreviewPullAsync(pull.Repository, pull.Tag, pull.Platform, token),
            EngineOperation.RemoveImage remove => await PreviewRemoveImageAsync(remove.ImageId, token),
            EngineOperation.Create create when create.Options is not { } options ||
                options.Name == create.Name && options.ImageId == create.ImageId =>
                await PreviewCreateAsync(create.Options ?? new(create.Name, create.ImageId, [],
                    new Dictionary<string, string>(), new Dictionary<int, int>(), new Dictionary<string, string>()), token),
            _ => throw new UnauthorizedAccessException()
        };
}
