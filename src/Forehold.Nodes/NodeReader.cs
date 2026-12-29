using System.Collections.Immutable;
using System.Net.Sockets;
using Grpc.Core;
using Grpc.Net.Client;
using Runtime.V1;
using C = Containerd.Services.Containers.V1.Containers;
using I = Containerd.Services.Images.V1.Images;
using N = Containerd.Services.Namespaces.V1.Namespaces;
using T = Containerd.Services.Tasks.V1.Tasks;

namespace Forehold.Nodes;

public enum NodeAuthorization { Denied, ReadDiagnostics }
public enum ReadState { Available, Unsupported, Denied, Missing, Unavailable, TimedOut, InvalidResponse, Failed }
public sealed record Read<T>(ReadState State, T? Value = null) where T : class;
public sealed record Engine(string Name, string Version, string ApiVersion);
public sealed record Condition(string Type, bool Ready, string Reason, string Message);
public sealed record Sandbox(string Id, string? PodUid, string? Namespace, string? Name, string State);
public sealed record Instance(string Id, string SandboxId, string? Name, string ImageRef, string State);
public sealed record Detail(string Id, string State, string Reason, string Message, int? ExitCode);
public sealed record NodeImage(string Id, ImmutableArray<string> Tags, ImmutableArray<string> Digests, ulong Bytes);
public sealed record Usage(string Id, long? CpuTimestampNs, ulong? CpuCoreNs, long? MemoryTimestampNs, ulong? WorkingSetBytes);
public sealed record StoredContainer(string Id, string Image, string? Runtime);
public sealed record TaskInfo(string ContainerId, string Id, uint Pid, string State);
public sealed record StoredImage(string Name, string? Digest);
public sealed record Inventory(string Namespace, Read<IReadOnlyList<StoredContainer>> Containers,
    Read<IReadOnlyList<TaskInfo>> Tasks, Read<IReadOnlyList<StoredImage>> Images);

public sealed class NodeReader : IDisposable
{
    private readonly GrpcChannel channel;
    private readonly RuntimeService.RuntimeServiceClient runtime;
    private readonly ImageService.ImageServiceClient images;
    public string SocketPath { get; }

    public NodeReader(string socketPath, NodeAuthorization authorization)
    {
        if (authorization != NodeAuthorization.ReadDiagnostics)
            throw new UnauthorizedAccessException("Node diagnostics require separate authorization.");
        if (!Path.IsPathFullyQualified(socketPath) || !socketPath.StartsWith('/'))
            throw new ArgumentException("Expected absolute Unix socket path.", nameof(socketPath));

        SocketPath = socketPath;
        var endpoint = new UnixDomainSocketEndPoint(socketPath);
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            ConnectCallback = async (_, token) =>
            {
                var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                try
                {
                    await socket.ConnectAsync(endpoint, token);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
        };
        channel = GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions
        {
            HttpHandler = handler, DisposeHttpClient = true, MaxReceiveMessageSize = 16 * 1024 * 1024
        });
        runtime = new(channel);
        images = new(channel);
    }

    public void Dispose() => channel.Dispose();

    private static async Task<Read<T>> Fetch<R,T>(Func<CallOptions, AsyncUnaryCall<R>> start,
        Func<R,T> project, CancellationToken token, Metadata? headers = null) where T : class
    {
        token.ThrowIfCancellationRequested();
        try
        {
            using var call = start(new(headers, DateTime.UtcNow.AddSeconds(15), token));
            var response = await call.ResponseAsync.ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return new(ReadState.Available, project(response));
        }
        catch (InvalidDataException) { return new(ReadState.InvalidResponse); }
        catch (RpcException ex)
        {
            token.ThrowIfCancellationRequested();
            return new(ex.StatusCode switch
            {
                StatusCode.Unimplemented => ReadState.Unsupported,
                StatusCode.PermissionDenied or StatusCode.Unauthenticated => ReadState.Denied,
                StatusCode.NotFound => ReadState.Missing,
                StatusCode.Unavailable => ReadState.Unavailable,
                StatusCode.DeadlineExceeded => ReadState.TimedOut,
                _ => ReadState.Failed
            });
        }
    }

    private static IReadOnlyList<T> Rows<T>(IEnumerable<T> rows) => rows.ToImmutableArray();

    public Task<Read<Engine>> VersionAsync(CancellationToken token = default) =>
        Fetch(o => runtime.VersionAsync(new() { Version = "0.1.0" }, o),
            r => new Engine(r.RuntimeName, r.RuntimeVersion, r.RuntimeApiVersion), token);

    public Task<Read<IReadOnlyList<Condition>>> StatusAsync(CancellationToken token = default) =>
        Fetch(o => runtime.StatusAsync(new(), o), r => Rows((r.Status?.Conditions ?? throw new InvalidDataException())
            .Select(c => new Condition(c.Type, c.Status, c.Reason, c.Message))), token);

    private static Sandbox Pod(string id, PodSandboxMetadata? m, PodSandboxState state) =>
        new(id, string.IsNullOrWhiteSpace(m?.Uid) ? null : m.Uid, m?.Namespace, m?.Name, state.ToString());

    public Task<Read<IReadOnlyList<Sandbox>>> SandboxesAsync(CancellationToken token = default) =>
        Fetch(o => runtime.ListPodSandboxAsync(new(), o),
            r => Rows(r.Items.Select(s => Pod(s.Id, s.Metadata, s.State))), token);

    public Task<Read<Sandbox>> SandboxStatusAsync(string id, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        return Fetch(o => runtime.PodSandboxStatusAsync(new() { PodSandboxId = id }, o),
            r => r.Status?.Id == id ? Pod(id, r.Status.Metadata, r.Status.State) : throw new InvalidDataException(), token);
    }

    public Task<Read<IReadOnlyList<Instance>>> ContainersAsync(CancellationToken token = default) =>
        Fetch(o => runtime.ListContainersAsync(new(), o), r => Rows(r.Containers.Select(c =>
            new Instance(c.Id, c.PodSandboxId, c.Metadata?.Name, c.ImageRef, c.State.ToString()))), token);

    public Task<Read<Detail>> ContainerStatusAsync(string id, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        return Fetch(o => runtime.ContainerStatusAsync(new() { ContainerId = id }, o), r =>
        {
            var s = r.Status;
            if (s?.Id != id) throw new InvalidDataException();
            return new Detail(id, s.State.ToString(), s.Reason, s.Message,
                s.State == ContainerState.ContainerExited ? s.ExitCode : null);
        }, token);
    }

    public Task<Read<IReadOnlyList<NodeImage>>> ImagesAsync(CancellationToken token = default) =>
        Fetch(o => images.ListImagesAsync(new(), o), r => Rows(r.Images.Select(i =>
            new NodeImage(i.Id, [..i.RepoTags], [..i.RepoDigests], i.Size))), token);

    private static Usage Sample(string? id, CpuUsage? cpu, MemoryUsage? memory) =>
        new(id ?? throw new InvalidDataException(), cpu?.Timestamp, cpu?.UsageCoreNanoSeconds?.Value,
            memory?.Timestamp, memory?.WorkingSetBytes?.Value);

    public Task<Read<IReadOnlyList<Usage>>> ContainerStatsAsync(CancellationToken token = default) =>
        Fetch(o => runtime.ListContainerStatsAsync(new(), o),
            r => Rows(r.Stats.Select(s => Sample(s.Attributes?.Id, s.Cpu, s.Memory))), token);

    public Task<Read<IReadOnlyList<Usage>>> SandboxStatsAsync(CancellationToken token = default) =>
        Fetch(o => runtime.ListPodSandboxStatsAsync(new(), o),
            r => Rows(r.Stats.Select(s => Sample(s.Attributes?.Id, s.Linux?.Cpu, s.Linux?.Memory))), token);

    public Task<Read<IReadOnlyList<string>>> NamespacesAsync(CancellationToken token = default) =>
        Fetch(o => new N.NamespacesClient(channel).ListAsync(new(), o),
            r => Rows(r.Namespaces.Select(n => n.Name)), token);

    public async Task<Inventory> InventoryAsync(string ns, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ns);
        if (ns.Any(c => c < '!' || c > '~')) throw new ArgumentException("Invalid namespace.", nameof(ns));
        Metadata headers = new() { { "containerd-namespace", ns } };
        var containers = await Fetch(o => new C.ContainersClient(channel).ListAsync(new(), o),
            r => Rows(r.Containers.Select(c => new StoredContainer(c.Id, c.Image, c.Runtime?.Name))), token, headers);
        var tasks = await Fetch(o => new T.TasksClient(channel).ListAsync(new(), o),
            r => Rows(r.Tasks.Select(t => new TaskInfo(t.ContainerId, t.Id, t.Pid, t.Status.ToString()))), token, headers);
        var stored = await Fetch(o => new I.ImagesClient(channel).ListAsync(new(), o),
            r => Rows(r.Images.Select(i => new StoredImage(i.Name, i.Target?.Digest))), token, headers);
        return new(ns, containers, tasks, stored);
    }
}
