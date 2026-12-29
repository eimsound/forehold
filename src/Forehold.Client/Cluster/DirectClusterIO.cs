using Forehold.Application;
using Forehold.Clusters;
using Forehold.Connections;

namespace Forehold.Desktop.Cluster;

/// <summary>Adapts a local session without taking ownership of its lease.</summary>
public sealed class DirectClusterIO(ClusterSession session) : IClusterIO, IResourceWatch, IPodStreamIO, IManifestIO, IWorkloadIO
{
    public SessionLease Lease => session.Lease;
    public Task<Reply> ReadAsync(Request request) => session.ReadAsync(request);
    public Task<Reply> RelatedAsync(Request collection, Reference parent) => session.RelatedAsync(collection, parent);
    public IAsyncEnumerable<WatchBatch> SubscribeAsync(Request query, CancellationToken token) =>
        session.SubscribeAsync(query, token);
    public Task<(State State, Diagnostics.LogEntry? Entry)> LogsAsync(PodSnapshot snapshot, bool previous) =>
        session.LogsAsync(snapshot, previous);
    public Task<IReadOnlyList<Clusters.PodLog>> AggregateLogsAsync(string ns, string container, LogOptions options,
        string labelSelector, string ownerUid) => session.AggregateLogsAsync(ns, container, options, labelSelector, ownerUid);
    public Task<Reply> PreviewAsync(Reference source, int replicas) => session.PreviewScaleAsync(source, replicas);
    public Task<Reply> PreviewScaleAsync(ManifestTarget target, int replicas) => session.PreviewScaleAsync(target, replicas);
    public Task<Reply> ConfirmAsync(string ticket, bool zero) => session.ConfirmScaleAsync(ticket, zero);
    public Task<Reply> ResolveAsync(Reference source, uint port) => session.ResolveAsync(source, port);
    public Task<Reply> StartAsync(Choice choice, uint local) => session.StartForwardAsync(choice, local);
    public Task<Reply> StartAsync(Choice choice, string address, uint local) => session.StartForwardAsync(choice, address, local);
    public Task<Reply> StopAsync(string ticket) => session.StopForwardAsync(ticket);
    public Task<Reply> EvictPodAsync(Reference pod) => session.EvictPodAsync(pod);
    public Task<Reply> RolloutAsync(ManifestTarget target, Rollout action, string? template) =>
        session.RolloutAsync(target, action, template);

    async Task<ManifestResult> IManifestIO.ReadManifestAsync(ManifestTarget target)
    {
        var (state, doc) = await session.ReadManifestAsync(target).ConfigureAwait(false);
        return new(state, Wrap(doc));
    }

    ManifestDocument? Wrap(ClusterManifest? doc) => doc == null ? null :
        new(doc.Target, doc.Yaml, doc.CanUpdate, async (draft, save) =>
        {
            if (!save)
            {
                var preview = await session.DryRunManifestAsync(doc, draft).ConfigureAwait(false);
                return new(preview.State, preview: preview.Yaml);
            }
            var result = await session.SaveManifestAsync(doc, draft).ConfigureAwait(false);
            return new(result.State, Wrap(result.Document));
        });

    Task<(State, WorkloadDiff?)> IWorkloadIO.PrepareWorkloadAsync(WorkloadAction action, ManifestTarget? target, string yaml) =>
        Review(action switch
        {
            WorkloadAction.Create => session.PrepareCreateAsync(yaml),
            WorkloadAction.Delete => session.PrepareDeleteAsync(target!),
            _ => throw new ArgumentException(nameof(action))
        });

    Task<(State, WorkloadDiff?)> IWorkloadIO.PreviewWorkloadAsync(WorkloadAction action, ManifestTarget? target, string yaml) =>
        Review(action switch
        {
            WorkloadAction.Create => session.PreviewCreateAsync(yaml),
            WorkloadAction.Apply => session.PreviewApplyAsync(target!, yaml),
            WorkloadAction.Delete => session.PreviewDeleteAsync(target!),
            _ => throw new ArgumentException(nameof(action))
        });

    async Task<(State, WorkloadDiff?)> Review(Task<(State, WorkloadReview?)> pending)
    {
        var (state, review) = await pending.ConfigureAwait(false);
        return (state, review == null ? null : new WorkloadDiff(review.Target, review.BeforeYaml, review.AfterYaml,
            review.Expires, () => session.ConfirmWorkloadAsync(review), review.Discard));
    }

    Task<(State, StartPod?)> IPodStreamIO.PreparePodAsync(PodSnapshot pod, string revision, PodShell? shell,
        int columns, int rows, Func<string, string>? redact, CancellationToken token) =>
        Prepare(shell == null ? session.PrepareFollow(pod) : session.PrepareTerminal(pod, shell.Value, columns, rows));

    Task<(State, StartPod?)> IPodStreamIO.PrepareCommandAsync(PodSnapshot pod, string revision, string[] command,
        bool terminal, int columns, int rows, CancellationToken token) =>
        Prepare(terminal ? session.PrepareTerminal(pod, command, columns, rows) : session.PrepareExec(pod, command));

    static Task<(State, StartPod?)> Prepare(PodStreamAttempt attempt)
    {
        return Task.FromResult<(State, StartPod?)>((State.Ok, Start));
        async Task<(State, PodConnection?)> Start(bool confirmed, CancellationToken lifetime)
        {
            var (state, stream) = await attempt.StartAsync(confirmed, lifetime).ConfigureAwait(false);
            return (state, stream == null ? null : new RawStream(stream, CancellationTokenSource.CreateLinkedTokenSource(lifetime)));
        }
    }

    sealed class RawStream(PodStream stream, CancellationTokenSource stop) : PodConnection(stream.Terminal, stop)
    {
        private protected override async ValueTask<(int, int?)> Receive(Memory<byte> buffer, CancellationToken token)
        {
            int count = await stream.ReadAsync(buffer, token).ConfigureAwait(false);
            if (count != 0) return (count, null);
            var result = await stream.Completion.WaitAsync(token).ConfigureAwait(false);
            if (result.State != State.Ok) throw new IOException(result.State.ToString());
            return (0, result.ExitCode);
        }

        private protected override ValueTask Send(ReadOnlyMemory<byte> data, int columns, int rows, CancellationToken token) =>
            columns == 0 ? stream.WriteAsync(data, token) : stream.ResizeAsync(columns, rows, token);
        private protected override ValueTask CloseAsync() => stream.DisposeAsync();
    }
}
