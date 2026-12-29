using System.Text.Json;
using System.Text.Json.Nodes;

namespace Forehold.Service;

internal interface IWebGateway : IAsyncDisposable
{
    Task<JsonObject> Handle(string action, JsonObject request, CancellationToken ct);
}

internal sealed partial class WebGateways
{
    readonly Dictionary<string, Func<IWebStreamIssuer, IWebGateway>> factories = new(StringComparer.Ordinal);

    public WebGateways(ServerProfiles profiles) => Register(profiles);

    private partial void Register(ServerProfiles profiles);

    internal void Add(string route, Func<IWebGateway> factory) => factories.Add(route, _ => factory());

    internal void SetStreaming<T>(string route, Func<IWebStreamIssuer, T> create,
        Func<T, string, JsonObject, CancellationToken, Task<JsonObject>> handle) where T : IAsyncDisposable
    {
        if (route is not ("engine" or "kube")) throw new ArgumentException(nameof(route));
        factories[route] = issuer => new Adapter<T>(create(issuer), handle);
    }

    internal void Add<T>(string route, Func<T> create, Func<T, string, JsonObject, CancellationToken, Task<JsonObject>> handle)
        where T : IAsyncDisposable => Add(route, () => new Adapter<T>(create(), handle));

    sealed class Adapter<T>(T owner, Func<T, string, JsonObject, CancellationToken, Task<JsonObject>> handle)
        : IWebGateway where T : IAsyncDisposable
    {
        public Task<JsonObject> Handle(string action, JsonObject request, CancellationToken ct) => handle(owner, action, request, ct);
        public ValueTask DisposeAsync() => owner.DisposeAsync();
    }

    public Func<IWebStreamIssuer, IWebGateway> Resolve(string route) => factories.TryGetValue(route, out var f) ? f : throw new Failure(404);
}

internal sealed partial class Workspaces(WebConfig config, TimeProvider clock, WebTickets tickets, WebGateways gateways) : BackgroundService
{
    readonly Lock gate = new();
    readonly Dictionary<(Guid Family, Guid Id), Tab> tabs = [];
    readonly TimeSpan idle = TimeSpan.FromSeconds(config.Options.IdleSeconds);
    bool stopping;

    sealed class Tab
    {
        public readonly CancellationTokenSource Lifetime = new();
        public readonly Dictionary<string, (IWebGateway Gateway, Issuer Issuer)> Owners = [];
        public readonly Dictionary<string, Forward> Forwards = [];
        public readonly Dictionary<Guid, Slot> Streams = [];
        public (Issuer Owner, CancellationToken Request)? Current;
        public Task Tail = Task.CompletedTask;
        public Task? Closing;
        public long Last;
        public int Pending;
    }

    internal async Task<MemoryStream> Handle(Guid family, Guid id, string route, JsonObject body, CancellationToken ct)
    {
        var key = (family, id);
        if (route == "profiles" || route.StartsWith("profiles/", StringComparison.Ordinal) || route == "close")
        {
            if (!tickets.Active(family)) throw new Failure(401);
            if (route != "close") return await Encode(config.Profiles.Handle(route, body), ct);
            if (body.Count != 0) throw new Failure(400);
            Task? closing;
            lock (gate) closing = tabs.TryGetValue(key, out var found) ? Close(key, found) : null;
            if (closing != null) await closing.WaitAsync(ct);
            return await Encode(new(), ct);
        }

        int slash = route.IndexOf('/');
        if (slash <= 0 || slash == route.Length - 1) throw new Failure(404);
        var prefix = route[..slash];
        var factory = gateways.Resolve(prefix);
        Tab tab;
        Task before;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (gate)
        {
            if (stopping || !tickets.Active(family)) throw new Failure(401);
            if (!tabs.TryGetValue(key, out tab!))
            {
                if (tabs.Count >= config.Options.Limit) throw new Failure(429);
                tabs.Add(key, tab = new());
            }
            else if (tab.Closing != null || IsIdle(tab))
            {
                _ = Close(key, tab);
                throw new Failure(409);
            }
            if (tab.Pending >= 8) throw new Failure(429);
            tab.Pending++;
            before = tab.Tail;
            tab.Tail = done.Task;
        }

        // The queue owns the slot until actual completion, including after a request timeout.
        var work = Run();
        try { return await work.WaitAsync(ct); }
        catch (OperationCanceledException)
        {
            _ = Observe(work);
            throw;
        }

        async Task<MemoryStream> Run()
        {
            try
            {
                await before;
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, tab.Lifetime.Token);
                var token = linked.Token;
                token.ThrowIfCancellationRequested();
                if (!tickets.Active(family)) throw new Failure(401);
                if (!tab.Owners.TryGetValue(prefix, out var owner))
                {
                    var issuer = new Issuer(this, family, id, tab, prefix);
                    tab.Owners.Add(prefix, owner = (factory(issuer), issuer));
                }
                lock (gate) tab.Current = (owner.Issuer, token);
                var result = await owner.Gateway.Handle(route[(slash + 1)..], body, token);
                token.ThrowIfCancellationRequested();
                return await Encode(result, token);
            }
            finally
            {
                lock (gate) { tab.Current = null; tab.Pending--; tab.Last = clock.GetTimestamp(); }
                done.TrySetResult();
            }
        }
    }

    static async Task Observe(Task<MemoryStream> work)
    {
        try { (await work).Dispose(); } catch { }
    }

    internal static async Task<MemoryStream> Encode(JsonObject value, CancellationToken token)
    {
        var stream = new LimitedStream();
        await JsonSerializer.SerializeAsync(stream, value, Json.Default.JsonObject, token);
        stream.Position = 0;
        return stream;
    }

    internal sealed class LimitedStream : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            if (Position + count > 48 * 1024 * 1024) throw new Failure(413);
            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (Position + buffer.Length > 48 * 1024 * 1024) throw new Failure(413);
            base.Write(buffer);
        }
    }

    bool IsIdle(Tab tab) => tab.Pending == 0 && clock.GetElapsedTime(tab.Last) >= idle;

    // Called under gate. Keep closing owners charged against the limit through final disposal.
    Task Close((Guid Family, Guid Id) key, Tab tab) => tab.Closing ??= DisposeTab(key, tab);

    async Task DisposeTab((Guid Family, Guid Id) key, Tab tab)
    {
        await Task.Yield();
        try
        {
            await tab.Lifetime.CancelAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await tab.Tail;
            Task streams;
            lock (gate) streams = Task.WhenAll(tab.Streams.Values.Select(s => s.Done));
            await streams;
            foreach (var owner in tab.Owners.Values)
                try { await owner.Gateway.DisposeAsync(); } catch { /* Continue closing independent owners. */ }
        }
        finally
        {
            tab.Lifetime.Dispose();
            lock (gate) tabs.Remove(key);
        }
    }

    internal Task Sweep(Guid? revoked = null, bool all = false)
    {
        lock (gate)
        {
            if (all) stopping = true;
            var expired = revoked == null && !all ? ExpirePending() : [];
            return Task.WhenAll(tabs.Where(p => all || (revoked != null
                ? p.Key.Family == revoked
                : IsIdle(p.Value) || !tickets.Active(p.Key.Family))).Select(p => Close(p.Key, p.Value)).Concat(expired));
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Min(config.Options.IdleSeconds, 10)), clock);
        try { while (await timer.WaitForNextTickAsync(stoppingToken)) await Sweep(); }
        finally { await Sweep(all: true); }
    }
}
