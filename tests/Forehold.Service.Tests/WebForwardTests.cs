using System.Net;
using System.Net.WebSockets;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Forehold.Service.Tests;

public sealed partial class WebAuthTests
{
    [Fact]
    public async Task ForwardProxiesHttpAndWebSocketsOnlyForTheOwningTab()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        await using var backend = builder.Build();
        backend.UseWebSockets();
        backend.Run(async context =>
        {
            Assert.Empty(context.Request.Headers.Cookie.ToString());
            Assert.Equal("/path/to", context.Request.Path.Value);
            Assert.Equal("?a=1", context.Request.QueryString.Value);
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.Headers.SetCookie = "bad=1";
                await context.Response.WriteAsync("forwarded");
                return;
            }
            Assert.Equal(["echo.v1", "echo.v2"], context.WebSockets.WebSocketRequestedProtocols);
            using var socket = await context.WebSockets.AcceptWebSocketAsync("echo.v2");
            var buffer = new byte[128];
            var read = await socket.ReceiveAsync(buffer.AsMemory(), context.RequestAborted);
            await socket.SendAsync(buffer.AsMemory(0, read.Count), read.MessageType, true, context.RequestAborted);
            await socket.ReceiveAsync(buffer.AsMemory(), context.RequestAborted);
        });
        backend.Urls.Add("http://127.0.0.1:0");
        await backend.StartAsync();
        await using var api = new PodApi { BackendPort = new Uri(backend.Urls.Single()).Port };
        var profile = await api.Start(Path.Combine(root, "kube"));
        await Start(tls: true, config: new([profile]));
        var cookie = await SignIn();
        string? lease = null;
        async Task<JsonObject> Call(string action, JsonObject body)
        {
            if (lease != null) body["lease"] = lease;
            var result = await Post("/workspace/kube/" + action, 200, cookie, body.ToJsonString());
            return JsonNode.Parse(await result.Content.ReadAsStringAsync())!.AsObject();
        }

        lease = (string)(await Call("review", StreamReview(profile)))["lease"]!;
        await Call("approve", new());
        await Call("list", new() { ["namespace"] = "test", ["group"] = "", ["version"] = "v1",
            ["resource"] = "pods", ["scope"] = "Namespace" });
        var choices = await Call("resolve", new() { ["namespace"] = "test", ["kind"] = "Pod",
            ["name"] = "web", ["uid"] = "uid", ["port"] = 8080 });
        var started = await Call("start", new() { ["review"] = (string?)choices["review"], ["index"] = 0 });
        Assert.Equal("Ok", (string?)started["state"]);
        var handle = (string)started["handle"]!;
        Assert.Equal($"/workspace/forward/{tab}/{handle}/", (string?)started["url"]);
        var path = (string)started["url"]! + "path/to?a=1";
        async Task<HttpResponseMessage> Get(string? token, string? origin = null, string? url = null)
        {
            var req = new HttpRequestMessage(HttpMethod.Get, url ?? path);
            if (token != null) req.Headers.Add("Cookie", token);
            if (origin != null) req.Headers.Add("Origin", origin);
            else
            {
                req.Headers.Add("Sec-Fetch-Site", "same-origin");
                req.Headers.Add("Sec-Fetch-Mode", "navigate");
                req.Headers.Add("Sec-Fetch-Dest", "document");
            }
            return await http.SendAsync(req);
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await Get(null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Get(cookie, "https://other.invalid")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Get(await SignIn())).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Get(cookie, url: path.Replace(tab.ToString(), Guid.NewGuid().ToString()))).StatusCode);
        var page = await Get(cookie);
        Assert.Equal("forwarded", await page.Content.ReadAsStringAsync());
        Assert.False(page.Headers.Contains("Set-Cookie"));
        await Assert.ThrowsAsync<WebSocketException>(() => Connect(cookie, path, "https://other.invalid"));
        foreach (var protocol in new[] { "bad token", "bad/token", "echo, echo", "echo,,other" })
        {
            using var upgrade = new HttpRequestMessage(HttpMethod.Get, path);
            upgrade.Headers.Add("Cookie", cookie);
            upgrade.Headers.Add("Origin", http.BaseAddress!.GetLeftPart(UriPartial.Authority));
            upgrade.Headers.Add("Connection", "Upgrade");
            upgrade.Headers.Add("Upgrade", "websocket");
            upgrade.Headers.Add("Sec-WebSocket-Version", "13");
            upgrade.Headers.Add("Sec-WebSocket-Key", Convert.ToBase64String(Guid.NewGuid().ToByteArray()));
            upgrade.Headers.TryAddWithoutValidation("Sec-WebSocket-Protocol", protocol);
            using var response = await http.SendAsync(upgrade);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
        using var ws = await Connect(cookie, path, edit: options =>
        {
            options.AddSubProtocol("echo.v1");
            options.AddSubProtocol("echo.v2");
        });
        Assert.Equal("echo.v2", ws.SubProtocol);
        using var timeout = new CancellationTokenSource(Bound);
        await ws.SendAsync("echo"u8.ToArray(), WebSocketMessageType.Text, true, timeout.Token);
        var buffer = new byte[64];
        var frame = await ws.ReceiveAsync(buffer.AsMemory(), timeout.Token);
        Assert.Equal("echo"u8.ToArray(), buffer[..frame.Count]);
        var stopped = await Call("stop", new() { ["handle"] = handle });
        Assert.Equal("Stopped", (string?)stopped["state"]);
        Assert.Equal(HttpStatusCode.NotFound, (await Get(cookie)).StatusCode);
        await Assert.ThrowsAnyAsync<WebSocketException>(() => ws.ReceiveAsync(buffer.AsMemory(), timeout.Token).AsTask());
        await backend.StopAsync();
    }
}
