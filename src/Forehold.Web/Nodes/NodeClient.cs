using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Forehold.Application;
using Forehold.Connections;
using Forehold.Hosting;
using Forehold.Nodes;

namespace Forehold.Desktop;

internal enum Access { Cri, Containerd, Nerdctl, Apple }

internal sealed record NativeBinding(Profile Profile, string Key)
{
    internal Access Mode => Profile.Target switch
    {
        SocketTarget { Kind: SocketKind.Node } => Access.Cri,
        SocketTarget { Kind: SocketKind.Containerd } => Access.Containerd,
        _ => throw new UnauthorizedAccessException()
    };

    internal string Scope => Profile.PreferredNamespace ?? "";
}

// One local read lease per approval. Only the service opens the pinned socket.
internal sealed class NativeSession
{
    readonly TaskRegistry tasks;
    readonly WebChannel channel;
    readonly Session owner = new();
    readonly Dictionary<string, Instance?> observed = new(StringComparer.Ordinal);
    string? remote;
    bool opened;
    internal NativeBinding Binding { get; }
    internal SessionLease Lease { get; }

    internal NativeSession(NativeBinding binding, TaskRegistry tasks)
    {
        Binding = binding;
        this.tasks = tasks;
        channel = WebChannel.For(tasks);
        Lease = owner.Activate(binding.Profile, binding.Profile.LocalPath, binding.Key, binding.Mode.ToString());
    }

    internal void Check()
    {
        channel.Lifetime.ThrowIfCancellationRequested();
        WebApi.PageLifetime.ThrowIfCancellationRequested();
        Lease.ThrowIfExpired();
    }

    async Task<T> Run<T>(string action, JsonObject body, Func<JsonObject, T> decode,
        Func<T, Outcome> outcome, CancellationToken token)
    {
        Check();
        using var op = tasks.Start(Lease, "node/" + action);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(op.Token, token);
        stop.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            if (action != "open") body["session"] = remote ?? throw new InvalidOperationException();
            var response = await channel.Post("node/" + action, body, stop.Token);
            var result = decode(response);
            stop.Token.ThrowIfCancellationRequested();
            Check();
            op.Complete(outcome(result));
            return result;
        }
        catch (OperationCanceledException) { op.Complete(Outcome.Canceled); throw; }
        catch (HttpRequestException e) when (e.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized
            or HttpStatusCode.Conflict or HttpStatusCode.RequestEntityTooLarge)
        {
            op.Complete(Outcome.Rejected);
            owner.Dispose();
            throw e.StatusCode switch
            {
                HttpStatusCode.Conflict => new InvalidOperationException(),
                HttpStatusCode.RequestEntityTooLarge => new InventoryTooLargeException(),
                _ => new UnauthorizedAccessException()
            };
        }
    }

    internal async Task OpenAsync(CancellationToken token)
    {
        if (opened) throw new InvalidOperationException();
        opened = true;
        try
        {
            await Run("open", new()
            {
                ["key"] = Binding.Key, ["kind"] = Binding.Mode == Access.Cri ? "node" : "containerd",
                ["path"] = Lease.Endpoint, ["namespace"] = Binding.Scope, ["approved"] = true
            }, response =>
            {
                var id = (string?)response["session"];
                if (!Guid.TryParseExact(id, "D", out var generation) || generation == Guid.Empty)
                    throw new InvalidDataException();
                return remote = id;
            }, _ => Outcome.Confirmed, token);
        }
        catch
        {
            // A delayed open may return its generation after disconnect.
            await CloseAsync();
            throw;
        }
    }

    internal Task<NodeSnapshot> SnapshotAsync(CancellationToken token)
    {
        observed.Clear();
        return Run("snapshot", new(), response =>
        {
            var snapshot = response["data"].Deserialize(NodeJson.Default.NodeSnapshot);
            switch (snapshot)
            {
                case { Cri: { } cri, Namespaces: null, Inventory: null } when Binding.Mode == Access.Cri:
                    if (cri.Containers is { State: ReadState.Available, Value: { } rows })
                    {
                        if (rows.Count > 100_000) throw new InventoryTooLargeException();
                        foreach (var row in rows)
                            if (!observed.TryAdd(row.Id, row)) observed[row.Id] = null;
                    }
                    break;
                case { Cri: null, Namespaces: not null, Inventory: null }
                    when Binding is { Mode: Access.Containerd, Scope: "" }: break;
                case { Cri: null, Namespaces: null, Inventory: { } inventory }
                    when Binding.Mode == Access.Containerd && Binding.Scope.Length != 0 &&
                        inventory.Namespace == Binding.Scope: break;
                default: throw new InvalidDataException();
            }
            return snapshot;
        }, SnapshotOutcome, token);
    }

    static Outcome SnapshotOutcome(NodeSnapshot snapshot)
    {
        ReadState[] states = snapshot.Cri is { } c
            ? [c.Version.State, c.Conditions.State, c.Sandboxes.State, c.Containers.State, c.Images.State, c.Stats.State]
            : snapshot.Inventory is { } i ? [i.Containers.State, i.Tasks.State, i.Images.State]
            : [snapshot.Namespaces!.State];
        return states.All(s => s == ReadState.Available) ? Outcome.Confirmed :
            states.Contains(ReadState.Available) ? Outcome.Partial :
            states.All(Rejected) ? Outcome.Rejected : Outcome.Unknown;
    }

    static bool Rejected(ReadState state) => state is ReadState.Denied or ReadState.Unsupported or ReadState.Missing;

    internal bool CanInspect(Instance row) => !Lease.Lifetime.IsCancellationRequested &&
        !channel.Lifetime.IsCancellationRequested && !string.IsNullOrWhiteSpace(row.Id) &&
        ReferenceEquals(observed.GetValueOrDefault(row.Id), row);

    internal Task<Read<Nodes.Detail>> DetailAsync(Instance row, CancellationToken token)
    {
        Check();
        if (!CanInspect(row)) throw new UnauthorizedAccessException();
        return Run("status", new() { ["id"] = row.Id }, response =>
        {
            if (!CanInspect(row)) throw new OperationCanceledException();
            var result = response["data"].Deserialize(NodeJson.Default.ReadDetail);
            if (result == null || result.State == ReadState.Available && result.Value?.Id != row.Id)
                throw new InvalidDataException();
            return result;
        }, r => r.State == ReadState.Available ? Outcome.Confirmed :
            Rejected(r.State) ? Outcome.Rejected : Outcome.Unknown, token);
    }

    internal async Task CloseAsync()
    {
        owner.Dispose();
        if (Interlocked.Exchange(ref remote, null) is not { } id || channel.Lifetime.IsCancellationRequested) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        try { await channel.Post("node/close", new() { ["session"] = id }, timeout.Token); }
        catch (OperationCanceledException) when (channel.Lifetime.IsCancellationRequested || WebApi.PageLifetime.IsCancellationRequested) { }
        catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.Conflict) { }
    }
}
