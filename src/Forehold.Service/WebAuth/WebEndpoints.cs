using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http.Features;

namespace Forehold.Service;

internal sealed class WebEndpoints(WebTickets tickets, Workspaces workspaces, TimeProvider clock, CancellationToken stopping)
{
    readonly SemaphoreSlim handshakes = new(16);
    readonly SemaphoreSlim requests = new(32);
    readonly SemaphoreSlim auth = new(8);
    readonly Queue<long> attempts = new();

    // One shared password. Bound guessing across all sources, including loopback proxies.
    void LimitLogin()
    {
        lock (attempts)
        {
            while (attempts.TryPeek(out var start) && clock.GetElapsedTime(start) >= TimeSpan.FromMinutes(1))
                attempts.Dequeue();
            if (attempts.Count >= 12) throw new Failure(429);
            attempts.Enqueue(clock.GetTimestamp());
        }
    }

    static bool SameOrigin(HttpRequest request)
    {
        var origin = request.Headers.Origin.ToString();
        var host = request.Host.Value;
        if (string.IsNullOrEmpty(host)) return false;
        // A trusted loopback gateway may terminate TLS. Never infer trust from forwarded headers.
        return (origin.Equals("https://" + host, StringComparison.OrdinalIgnoreCase) ||
            (!request.IsHttps && origin.Equals("http://" + host, StringComparison.OrdinalIgnoreCase))) &&
            (!request.Headers.ContainsKey("Sec-Fetch-Site") || request.Headers["Sec-Fetch-Site"] == "same-origin");
    }

    static async Task<JsonObject> Body(HttpContext http, int limit, CancellationToken ct)
    {
        if (http.Request.ContentLength > limit) throw new Failure(413);
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } feature)
            feature.MaxRequestBodySize = limit;
        return await JsonNode.ParseAsync(http.Request.Body, documentOptions: new() { AllowDuplicateProperties = false },
            cancellationToken: ct) as JsonObject ?? throw new Failure(400);
    }

    public async Task Handle(HttpContext http, bool secure)
    {
        var req = http.Request;
        var res = http.Response;
        res.Headers.CacheControl = "no-store";
        res.Headers.XContentTypeOptions = "nosniff";
        var path = req.Path.Value ?? "";
        bool workspace = path.StartsWith("/workspace/", StringComparison.Ordinal);
        var budget = workspace ? requests : auth;
        try
        {
            if (!secure) throw new Failure(403);
            if (path.StartsWith("/workspace/forward/", StringComparison.Ordinal))
            {
                var family = tickets.Authenticate(http, logout: false, renew: false);
                var navigation = HttpMethods.IsGet(req.Method) && !http.WebSockets.IsWebSocketRequest &&
                    !req.Headers.ContainsKey("Origin") && req.Headers["Sec-Fetch-Mode"] == "navigate" &&
                    req.Headers["Sec-Fetch-Dest"] == "document" &&
                    req.Headers["Sec-Fetch-Site"].ToString() is "same-origin" or "none";
                if (!navigation && !SameOrigin(req)) throw new Failure(403);
                await workspaces.Proxy(http, family);
                return;
            }
            if (path == "/workspace/stream")
            {
                await Stream(http);
                return;
            }
            if (!workspace && path is not ("/auth/login" or "/auth/session" or "/auth/logout")) throw new Failure(404);
            if (!HttpMethods.IsPost(req.Method)) throw new Failure(405);
            if (req.Headers["X-Forehold-Web"] != "1" || !SameOrigin(req)) throw new Failure(403);
            if (req.Headers.ContainsKey("Authorization")) throw new Failure(401);
            if (req.QueryString.HasValue) throw new Failure(400);
            if (!req.HasJsonContentType() || req.Headers.ContainsKey("Content-Encoding")) throw new Failure(415);
            if (!budget.Wait(0)) throw new Failure(429);
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
                deadline.CancelAfter(TimeSpan.FromSeconds(60));
                var ct = deadline.Token;
                using var result = await Dispatch(http, path, workspace, ct);
                res.ContentType = "application/json";
                res.ContentLength = result.Length;
                await result.CopyToAsync(res.Body, ct);
            }
            finally { budget.Release(); }
        }
        catch (Exception e) when (!res.HasStarted)
        {
            res.ContentLength = 0;
            res.StatusCode = e switch
            {
                Failure f => f.Status,
                BadHttpRequestException bad => bad.StatusCode,
                JsonException => 400,
                UnauthorizedAccessException => 403,
                OperationCanceledException => 408,
                _ => 502
            };
        }
    }

    async Task Stream(HttpContext http)
    {
        var req = http.Request;
        if (!req.IsHttps || http.Features.Get<ITlsConnectionFeature>() == null || !SameOrigin(req))
            throw new Failure(403);
        if (req.Headers.ContainsKey("Authorization")) throw new Failure(401);
        if (req.QueryString.HasValue || req.Headers.ContainsKey("Sec-WebSocket-Protocol") ||
            !http.WebSockets.IsWebSocketRequest) throw new Failure(400);
        var family = tickets.Authenticate(http, logout: false, renew: false);
        if (!workspaces.CanAttach(family)) throw new Failure(403);
        if (!handshakes.Wait(0)) throw new Failure(429);
        using var aborted = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted, stopping);
        WebSocket? socket = null;
        try
        {
            Task session;
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(aborted.Token);
                deadline.CancelAfter(TimeSpan.FromSeconds(5));
                using var timeout = deadline.Token.Register(http.Abort);
                socket = await http.WebSockets.AcceptWebSocketAsync();
                var hello = new byte[67];
                var count = await WebStreamPump.Receive(socket, hello, deadline.Token);
                session = workspaces.Attach(family, hello.AsSpan(0, count), socket, aborted.Token);
                Array.Clear(hello);
            }
            finally { handshakes.Release(); }
            await session;
        }
        catch when (http.Response.HasStarted) { socket?.Abort(); }
        finally { socket?.Dispose(); }
    }

    async Task<MemoryStream> Dispatch(HttpContext http, string path, bool workspace, CancellationToken ct)
    {
        if (workspace)
        {
            var family = tickets.Authenticate(http, logout: false);
            var tab = http.Request.Headers["X-Forehold-Tab"].ToString();
            if (tab.Length != 36 || !Guid.TryParseExact(tab, "D", out var id) || id == Guid.Empty) throw new Failure(400);
            var request = await Body(http, 2 * 1024 * 1024, ct);
            return await workspaces.Handle(family, id, path["/workspace/".Length..], request, ct);
        }

        if (path == "/auth/login") LimitLogin();
        var body = await Body(http, 32 * 1024, ct);
        if (path == "/auth/login")
        {
            if (body.Count != 1 || body["password"] is not JsonValue value || !value.TryGetValue<string>(out var password))
                throw new Failure(400);
            if (tickets.Login(http, password) is { } replaced) await workspaces.Sweep(replaced).WaitAsync(ct);
        }
        else
        {
            if (body.Count != 0) throw new Failure(400);
            bool logout = path == "/auth/logout";
            var family = tickets.Authenticate(http, logout);
            if (logout) await workspaces.Sweep(family).WaitAsync(ct);
        }
        return await Workspaces.Encode(new(), ct);
    }
}
