using System.Text.Json;
using System.Net;
using System.Text.Json.Nodes;
using Forehold.Connections;
using Forehold.Hosting;
using Forehold.Runtime;

namespace Forehold.Desktop;

// Browser leases drive UI expiry and task cancellation only. The server owns
// the socket, its verified identity and the single-use write plan.
internal sealed class DesktopSlot(TaskRegistry tasks) : IAsyncDisposable
{
    readonly Session selection = new();
    EngineSession? current;
    public SessionLease? Current => selection.Current;

    public async Task<EngineSession> SocketAsync(Profile profile, EngineKind kind, CancellationToken token,
        Func<HttpMessageHandler>? fixture)
    {
        var review = new Application.EngineReview(profile);
        if (fixture != null || review.Kind != kind) throw new UnauthorizedAccessException();
        var lease = selection.Activate(profile, review.Endpoint, kind.ToString(), kind.ToString(), false);
        var session = new EngineSession(tasks, lease, kind);
        try
        {
            await session.OpenAsync(token);
            token.ThrowIfCancellationRequested();
            lease.ThrowIfExpired();
            return current = session;
        }
        catch
        {
            selection.Invalidate(lease);
            // A canceled open can still receive a server session before publication.
            try { await session.CloseAsync(); }
            catch { /* Preserve the open error. Workspace disposal also retires the reader. */ }
            throw;
        }
    }

    public Task DisconnectAsync(SessionLease expected)
    {
        if (!selection.Invalidate(expected)) return Task.CompletedTask;
        var old = current;
        current = null;
        return old?.CloseAsync() ?? Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        try { if (Current is { } lease) await DisconnectAsync(lease); }
        finally { selection.Dispose(); }
    }
}

internal sealed record WebRuntimePlan(Guid Generation, RuntimeAction Action, string Target,
    string Preview, DateTimeOffset ExpiresAt, string Confirmation);

internal sealed record EngineReview(string Session, string Id, RuntimeAction Action, string Identity, string Fingerprint,
    string? Image = null, string? Execution = null);

internal sealed partial class EngineSession(TaskRegistry tasks, SessionLease lease, EngineKind kind, EngineReview? review = null)
{
    internal WebChannel Channel { get; } = WebChannel.For(tasks);
    public SessionLease Lease => lease;
    public EngineKind Kind => kind;
    public Version ApiVersion { get; private set; } = null!;
    string session = review?.Session ?? "";
    readonly HashSet<RuntimeAction> actions = [];
    public bool CanConfigureCreate { get; private set; }
    public bool CanWrite => actions.Count > 0;
    public bool Allows(RuntimeAction action) => actions.Contains(action);

    async Task<T> Run<T>(string label, Func<CancellationToken, Task<T>> work, CancellationToken token)
    {
        using var op = tasks.Start(lease, label);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, op.Token);
        stop.CancelAfter(TimeSpan.FromSeconds(60));
        var interrupted = Outcome.Canceled;
        try
        {
            Channel.Lifetime.ThrowIfCancellationRequested();
            stop.Token.ThrowIfCancellationRequested();
            // Once confirmation starts, cancellation cannot prove the write was prevented.
            if (typeof(T) == typeof(WriteResult)) interrupted = Outcome.Unknown;
            var result = await work(stop.Token);
            if (result is not WriteResult)
            {
                stop.Token.ThrowIfCancellationRequested();
                lease.ThrowIfExpired();
            }
            op.Complete(result switch
            {
                WriteResult { State: WriteState.Partial } => Outcome.Partial,
                WriteResult { State: WriteState.Unknown } => Outcome.Unknown,
                WriteResult { State: not WriteState.Succeeded } => Outcome.Rejected,
                _ => Outcome.Confirmed
            });
            return result;
        }
        catch (HttpRequestException e) when (e.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            op.Complete(Outcome.Rejected);
            throw new UnauthorizedAccessException();
        }
        catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.BadRequest)
        {
            op.Complete(Outcome.Rejected);
            throw new ArgumentException();
        }
        catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.Conflict)
        {
            op.Complete(Outcome.Rejected);
            throw new InvalidOperationException();
        }
        catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.RequestEntityTooLarge)
        {
            op.Complete(Outcome.Rejected);
            throw new InventoryTooLargeException();
        }
        catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.NotImplemented)
        {
            op.Complete(Outcome.Rejected);
            throw new NotSupportedException();
        }
        catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.RequestTimeout)
        {
            op.Complete(interrupted);
            throw new TimeoutException();
        }
        catch (UnauthorizedAccessException) { op.Complete(Outcome.Rejected); throw; }
        catch (OperationCanceledException) { op.Complete(interrupted); throw; }
    }

    Task<JsonObject> Post(string route, JsonObject request, CancellationToken ct)
    {
        request["session"] = session;
        if (review != null) request["review"] = review.Id;
        return Channel.Post("engine/" + route, request, ct);
    }

    internal Task OpenAsync(CancellationToken token) => Run("open " + kind, async ct =>
    {
        var response = await Channel.Post("engine/open", new()
        {
            ["kind"] = kind == EngineKind.Docker ? "docker" : "podman", ["path"] = lease.Profile.LocalPath, ["key"] = lease.Profile.Id.ToString()
        }, ct);
        session = response["session"]!.GetValue<string>();
        ReadScopes(response["scopes"]);
        CanConfigureCreate = response["createOptions"]?.GetValue<bool>() == true;
        ApiVersion = Version.Parse(response["api"]!.GetValue<string>());
        foreach (var item in response["actions"]!.AsArray()) actions.Add(Enum.Parse<RuntimeAction>(item!.GetValue<string>()));
        return true;
    }, token);

    internal async Task CloseAsync()
    {
        if (session.Length == 0) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        try { await Post(review == null ? "close" : "discard", new(), timeout.Token); }
        catch (OperationCanceledException) when (Channel.Lifetime.IsCancellationRequested || WebApi.PageLifetime.IsCancellationRequested) { }
        catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.Conflict)
        {
            // A subsequent open already retired this generation on the server.
        }
    }

    public Task<string> EngineIdentityAsync(CancellationToken token) => Run("identity", async ct =>
        (await Post("identity", new(), ct))["identity"]!.GetValue<string>(), token);

    internal async Task<(EngineSession Operation, EngineReview Proof)> BindWriteAsync(TaskRegistry owner,
        RuntimeAction action, ResourceRow? row, CancellationToken token)
    {
        if (Channel != WebChannel.For(owner) || review != null) throw new UnauthorizedAccessException();
        var proof = await ReviewAsync(action, row, token);
        return (new EngineSession(tasks, lease, kind, proof), proof);
    }

    Task<EngineReview> ReviewAsync(RuntimeAction action, ResourceRow? row, CancellationToken token) =>
        Run("identity", async ct =>
        {
            if (!Allows(action)) throw new UnauthorizedAccessException();
            var imageAction = action is RuntimeAction.Create or RuntimeAction.RemoveImage;
            var lifecycle = !imageAction && action != RuntimeAction.Pull;
            if (lifecycle && (row?.Container is not { } item || item.Source != Source(row.Id)))
                throw new InvalidOperationException();
            ReplaceReview();
            var response = await Post("review", new()
            {
                ["operation"] = action switch
                {
                    RuntimeAction.DeleteForce => "delete-force",
                    RuntimeAction.DeleteExited => "delete-exited",
                    RuntimeAction.RemoveImage => "remove-image",
                    _ => action.ToString().ToLowerInvariant()
                },
                ["id"] = action == RuntimeAction.Pull ? null : row?.Id
            }, ct);
            if (lifecycle && row?.Container is { } original &&
                (original.State != response["state"]?.GetValue<string>() ||
                 !original.Names.SequenceEqual(response["names"]!.AsArray().Select(n => n!.GetValue<string>()))))
                throw new InvalidOperationException();
            return new EngineReview(session, response["review"]!.GetValue<string>(), action,
                response["identity"]!.GetValue<string>(), response["fingerprint"]!.GetValue<string>(), imageAction ? row?.Id : null,
                response["execution"]?.GetValue<string>());
        }, token);

    internal Task<WebRuntimePlan> PreviewAsync(string name, string tag, CancellationToken token, CreateOptions? options = null, string? platform = null) =>
        Run("preview " + review!.Action, async ct =>
        {
            var request = new JsonObject { ["name"] = name, ["tag"] = tag };
            if (platform != null) request["platform"] = platform;
            if (options != null)
            {
                if (review.Action != RuntimeAction.Create ||
                    options.Name != name || options.ImageId != review.Image) throw new ArgumentException();
                request["options"] = JsonSerializer.SerializeToNode(options, Application.OptionsJson.Default.CreateOptions);
            }
            var response = await Post("preview", request, ct);
            return new WebRuntimePlan(lease.Generation, review.Action, response["target"]!.GetValue<string>(),
                response["preview"]!.GetValue<string>(), DateTimeOffset.FromUnixTimeMilliseconds(response["expires"]!.GetValue<long>()),
                response["confirmation"]!.GetValue<string>());
        }, token);

    public Task<WriteResult> ConfirmAsync(WebRuntimePlan plan, CancellationToken token) =>
        Run("confirm " + plan.Action, async ct =>
        {
            if (plan.Generation != lease.Generation || plan.Action != review?.Action) throw new UnauthorizedAccessException();
            JsonObject response;
            try { response = await Post("confirm", new() { ["confirmation"] = plan.Confirmation }, ct); }
            catch (HttpRequestException e) when (e.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized
                or HttpStatusCode.Forbidden or HttpStatusCode.Conflict)
            {
                // Gateway refusals precede dispatch. Engine responses carry their own state in JSON.
                return new WriteResult(WriteState.Rejected, HttpStatus: (int)e.StatusCode.Value);
            }
            var id = response["id"]?.GetValue<string>();
            var observed = response["observed"]?.GetValue<string>();
            return new WriteResult(Enum.Parse<WriteState>(response["state"]!.GetValue<string>()), id,
                observed == null || id == null ? null : new(id, [], null, null, observed, null, null, null, null, null, []),
                response["status"]?.GetValue<int>()) { Warning = response["warning"]?.GetValue<string>() };
        }, token);
}
