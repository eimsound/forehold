using System.Text.Json.Nodes;
using Forehold.Application;
using Forehold.Connections;
using Forehold.Hosting;

namespace Forehold.Desktop.Cluster;

public sealed class ClusterWorkspace(TaskRegistry tasks) : IAsyncDisposable
{
    readonly WebChannel channel = WebChannel.For(tasks);
    readonly Session selection = new();
    readonly SemaphoreSlim gate = new(1);
    internal SessionIO? Connection { get; private set; }
    string? remote;
    bool disposed;
    public SessionLease? Current => selection.Current;

    internal static async Task<string[]> Catalog(CancellationToken token) =>
        [.. (await WebApi.Post("kube/catalog", new(), token))["paths"]!.AsArray().Select(n => (string)n!)];

    static ContextInfo Context(JsonNode? c) => new((string)c!["context"]!, (string)c["cluster"]!,
        (string)c["user"]!, (string)c["namespace"]!, (string)c["server"]!, (bool)c["embeddedCa"]!, (bool)c["supported"]!);

    public async Task<KubePreview> PreviewAsync(string file, CancellationToken token = default)
    {
        var response = await channel.Post("kube/preview", new() { ["path"] = file }, token);
        return new((string?)response["path"] ?? file, (string)response["fingerprint"]!, [.. response["contexts"]!.AsArray().Select(Context)],
            static (store, path, names) => store.ImportContexts(path, names), distinct: true);
    }

    public async Task<ClusterReview> ReviewAsync(Profile profile, string? approvedFingerprint = null,
        CancellationToken token = default)
    {
        await gate.WaitAsync(token);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (Current is { } previous && selection.Invalidate(previous)) await Close();
            if (profile.Target is not KubeconfigTarget) throw new UnauthorizedAccessException();
            var response = await channel.Post("kube/review", new()
            {
                ["key"] = profile.Id.ToString(), ["path"] = profile.LocalPath, ["context"] = profile.Context,
                ["fingerprint"] = approvedFingerprint
            }, token);
            remote = (string)response["lease"]!;
            var context = Context(response["identity"]);
            var fingerprint = (string)response["fingerprint"]!;
            if (context.Context != profile.Context || !context.Supported ||
                approvedFingerprint != null && fingerprint != approvedFingerprint) throw new UnauthorizedAccessException();
            var lease = selection.Activate(profile, context.Server, context.Context, fingerprint, false);
            var io = Connection = new SessionIO(lease, remote, tasks, selection);
            return ClusterReview.CreateDirect(io, context, fingerprint, io.Approve);
        }
        finally { gate.Release(); }
    }

    async Task Close()
    {
        var id = remote;
        Connection = null;
        remote = null;
        if (id == null) return;
        try { await channel.Post("kube/disconnect", new() { ["lease"] = id }); }
        catch (OperationCanceledException) when (channel.Lifetime.IsCancellationRequested) { }
    }

    public async Task DisconnectAsync(SessionLease expected)
    {
        await gate.WaitAsync();
        try { if (selection.Invalidate(expected)) await Close(); }
        finally { gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync();
        try
        {
            disposed = true;
            selection.Dispose();
            await Close();
        }
        finally { gate.Release(); }
    }
}
