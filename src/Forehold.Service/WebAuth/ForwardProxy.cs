using System.Net.WebSockets;
using Microsoft.AspNetCore.Http.Features;

namespace Forehold.Service;

internal interface IForwardRegistry
{
    string Register(string handle, int port, CancellationToken lifetime, Func<bool> active);
}

internal sealed partial class Workspaces
{
    sealed record Forward(int Port, CancellationToken Lifetime, Func<bool> Active);

    // Never pool across listener generations. The same ephemeral port can be reused.
    static readonly HttpClient Backend = new(new SocketsHttpHandler
    {
        UseProxy = false, UseCookies = false, AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.Zero
    }) { Timeout = Timeout.InfiniteTimeSpan };

    internal async Task Proxy(HttpContext http, Guid family)
    {
        var req = http.Request;
        var parts = req.Path.ToUriComponent().Split('/', 6);
        if (parts.Length < 5 || !Guid.TryParseExact(parts[3], "D", out var id) ||
            !Guid.TryParseExact(parts[4], "N", out _)) throw new Failure(404);
        int port;
        CancellationTokenSource stop;
        lock (gate)
        {
            if (!tabs.TryGetValue((family, id), out var tab) || tab.Closing != null || IsIdle(tab) ||
                !tab.Forwards.TryGetValue(parts[4], out var forward) || forward.Lifetime.IsCancellationRequested ||
                !forward.Active()) throw new Failure(404);
            stop = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted, tab.Lifetime.Token, forward.Lifetime);
            port = forward.Port;
            tab.Last = Now;
        }
        using (stop)
        {
            var target = $"127.0.0.1:{port}/" + (parts.Length == 6 ? parts[5] : "") + req.QueryString;
            if (http.WebSockets.IsWebSocketRequest)
            {
                using var backend = new ClientWebSocket();
                backend.Options.Proxy = null;
                if (req.Headers.TryGetValue("Sec-WebSocket-Protocol", out var protocols))
                {
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var value in protocols.ToString().Split(','))
                    {
                        var protocol = value.Trim(' ', '\t');
                        if (protocol.Length == 0 || !seen.Add(protocol) ||
                            !protocol.All(c => char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-.^_`|~".Contains(c)))
                            throw new Failure(400);
                        backend.Options.AddSubProtocol(protocol);
                    }
                }
                await backend.ConnectAsync(new Uri("ws://" + target), stop.Token);
                using var browser = await http.WebSockets.AcceptWebSocketAsync(backend.SubProtocol);
                var incoming = Pump(browser, backend, stop.Token);
                var outgoing = Pump(backend, browser, stop.Token);
                await Task.WhenAny(incoming, outgoing);
                stop.CancelAfter(TimeSpan.FromSeconds(2));
                await Task.WhenAll(incoming, outgoing).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                return;
            }

            using var message = new HttpRequestMessage(new HttpMethod(req.Method), "http://" + target);
            if (http.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true)
                message.Content = new StreamContent(req.Body);
            // Never expose host authentication, forwarding metadata or hop-by-hop headers.
            foreach (var name in new[] { "Accept", "Accept-Language", "Range", "If-None-Match", "If-Modified-Since", "Content-Type", "Content-Encoding" })
                if (req.Headers.TryGetValue(name, out var values) && !message.Headers.TryAddWithoutValidation(name, values.ToArray()))
                    message.Content?.Headers.TryAddWithoutValidation(name, values.ToArray());
            using var response = await Backend.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, stop.Token);
            var res = http.Response;
            res.StatusCode = (int)response.StatusCode;
            // An upstream document must never acquire the workspace origin's scripting privileges.
            res.Headers.ContentSecurityPolicy = "sandbox; default-src 'none'; style-src 'unsafe-inline'; img-src data:; frame-ancestors 'none'";
            res.Headers["Referrer-Policy"] = "no-referrer";
            res.Headers.ContentType = response.Content.Headers.ContentType?.ToString();
            foreach (var name in new[] { "Content-Encoding", "Content-Range", "Content-Disposition", "Content-Language" })
                if (response.Content.Headers.TryGetValues(name, out var values)) res.Headers[name] = values.ToArray();
            if (!HttpMethods.IsHead(req.Method)) await response.Content.CopyToAsync(res.Body, stop.Token);
        }
    }

    static async Task Pump(WebSocket from, WebSocket to, CancellationToken ct)
    {
        var bytes = new byte[16384];
        while (true)
        {
            var frame = await from.ReceiveAsync(bytes.AsMemory(), ct);
            if (frame.MessageType == WebSocketMessageType.Close)
            {
                await to.CloseOutputAsync(from.CloseStatus ?? WebSocketCloseStatus.NormalClosure, from.CloseStatusDescription, ct);
                return;
            }
            await to.SendAsync(bytes.AsMemory(0, frame.Count), frame.MessageType, frame.EndOfMessage, ct);
        }
    }
}
