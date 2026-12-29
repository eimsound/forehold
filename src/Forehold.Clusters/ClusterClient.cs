using System.Runtime.CompilerServices;
using System.Text;

namespace Forehold.Clusters;

public sealed partial class ClusterClient : IDisposable
{
    public const int ManifestLimit = 256 * 1024;
    static readonly UTF8Encoding StrictUtf8 = new(false, true);
    readonly SemaphoreSlim activation = new(1);
    readonly CancellationTokenSource stop = new();
    readonly CancellationTokenRegistration registration;
    int closed;
    KubeSession? session;
    internal KubeSession Session => Volatile.Read(ref session) ?? throw new KubeError(State.Denied, "Activate a context first");

    ClusterClient(CancellationToken lifetime) => registration = lifetime.Register(Close);

    public static ClusterClient CreateInProcess(CancellationToken lifetime = default) => new(lifetime);

    public Task<Reply> ReadManifestAsync(ManifestTarget target, CancellationToken ct = default) =>
        CallAsync(new Request { Operation = Operation.ReadManifest, Manifest = target }, ct);

    public Task<Reply> DryRunManifestAsync(ManifestTarget target, string yaml, CancellationToken ct = default) =>
        CallAsync(new Request { Operation = Operation.DryRunManifest, Manifest = target, Yaml = yaml }, ct);

    public Task<Reply> SaveManifestAsync(ManifestTarget target, string yaml, CancellationToken ct = default) =>
        CallAsync(new Request { Operation = Operation.SaveManifest, Manifest = target, Yaml = yaml }, ct);

    public Task<Reply> PreviewScaleAsync(Reference deployment, int replicas, CancellationToken ct = default) =>
        CallAsync(new Request { Operation = Operation.PreviewScale, Source = deployment, Replicas = replicas }, ct);

    public Task<Reply> ConfirmScaleAsync(string token, bool confirmZero = false, CancellationToken ct = default) =>
        CallAsync(new Request { Operation = Operation.ConfirmScale, Token = token, ConfirmZero = confirmZero }, ct);

    public Task<Reply> ResolveAsync(Reference source, uint port, CancellationToken ct = default) =>
        CallAsync(new Request { Operation = Operation.Resolve, Source = source, Port = port }, ct);

    public Task<Reply> StartForwardAsync(Choice choice, string address = "127.0.0.1", uint localPort = 0,
        CancellationToken ct = default) =>
        CallAsync(new Request { Operation = Operation.StartForward, Choice = choice,
            Address = address, LocalPort = localPort }, ct);

    public Task<Reply> MonitorForwardAsync(string token, CancellationToken ct = default) =>
        CallAsync(new Request { Operation = Operation.MonitorForward, Token = token }, ct);

    public Task<Reply> StopForwardAsync(string token, CancellationToken ct = default) =>
        CallAsync(new Request { Operation = Operation.StopForward, Token = token }, ct);

    public async IAsyncEnumerable<WatchBatch> SubscribeAsync(Request query,
        [EnumeratorCancellation] CancellationToken token = default)
    {
        if (query.Operation != Operation.Subscribe || query.WatchId.Length == 0)
            throw new ArgumentException("A completed list is required.", nameof(query));
        var current = Session;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, current.Lifetime);
        await foreach (var batch in current.Sync.SubscribeAsync(query.Clone(), linked.Token)) yield return batch;
    }

    public async Task<Reply> CallAsync(Request request, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref closed) != 0, this);
        var q = request.Clone();
        if (q.Operation == Operation.PrepareWorkload && q.WorkloadAction is not (WorkloadAction.Create or WorkloadAction.Delete))
            return new() { State = State.Invalid };
        if (q.Yaml.Length > 0)
        {
            if (q.Operation is not (Operation.SaveManifest or Operation.DryRunManifest or Operation.PreviewWorkload or Operation.PrepareWorkload))
                return new() { State = State.Invalid };
            try
            {
                if (q.Yaml.Length > ManifestLimit || StrictUtf8.GetByteCount(q.Yaml) > ManifestLimit)
                    return new() { State = State.Limit };
            }
            catch (EncoderFallbackException) { return new() { State = State.Invalid }; }
        }
        if (q.Operation is not (Operation.Candidates or Operation.Activate))
            return await RunAsync((s, ct) => s.DispatchAsync(q, ct), cancellationToken);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stop.Token);
        var ct = linked.Token;
        await activation.WaitAsync(ct);
        try
        {
            var (reply, selected) = KubeConfig.Load(q);
            if (q.Operation == Operation.Candidates) return reply;
            if (!q.Fingerprint.IsEmpty && !q.Fingerprint.Span.SequenceEqual(reply.Fingerprint.Span)) return new() { State = State.Changed };
            if (selected == null) return new() { State = State.Unsupported, Diagnostic = $"Unknown or unsupported context '{q.Context}'" };
            var next = new KubeSession(selected);
            try
            {
                await next.Http.InitializeAsync(ct);
                ct.ThrowIfCancellationRequested();
            }
            catch { next.Dispose(); throw; }
            Interlocked.Exchange(ref session, next)?.Dispose();
            if (Volatile.Read(ref closed) != 0) Interlocked.Exchange(ref session, null)?.Dispose();
            return reply;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return KubeError.Failure(ex); }
        finally { activation.Release(); }
    }

    internal async Task<Reply> RunAsync(Func<KubeSession, CancellationToken, Task<Reply>> action, CancellationToken ct)
    {
        try
        {
            var current = Session;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, current.Lifetime);
            return await action(current, linked.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return KubeError.Failure(ex); }
    }

    void Close()
    {
        if (Interlocked.Exchange(ref closed, 1) != 0) return;
        stop.Cancel();
        Interlocked.Exchange(ref session, null)?.Dispose();
    }

    public void Dispose()
    {
        Close();
        registration.Dispose();
    }
}
