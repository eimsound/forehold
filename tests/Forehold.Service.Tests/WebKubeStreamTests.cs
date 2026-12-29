using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Hosting;
using Xunit;
using Browser = Forehold.Desktop.WebStream;

namespace Forehold.Service.Tests;

public sealed partial class WebAuthTests
{
    internal sealed class PodApi : IAsyncDisposable
    {
        const string Pod = """
            {"kind":"Pod","apiVersion":"v1","metadata":{"name":"web","namespace":"test","uid":"uid","resourceVersion":"7"},
             "spec":{"containers":[{"name":"app"}]},"status":{"phase":"Running","conditions":[{"type":"Ready","status":"True"}],"containerStatuses":[
             {"name":"app","containerID":"cri://one","restartCount":1,"state":{"running":{}}}]}}
            """;
        readonly X509Certificate2 ca;
        readonly WebApplication host;
        internal RequestDelegate? Custom;
        internal int Requests;
        internal bool Changed, IdleExec;
        internal int BackendPort;
        internal int WatchStatus = 200;
        internal readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public PodApi()
        {
            using var key = ECDsa.Create();
            var csr = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
            var names = new SubjectAlternativeNameBuilder();
            names.AddIpAddress(IPAddress.Loopback);
            csr.CertificateExtensions.Add(names.Build());
            ca = csr.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0, l => l.UseHttps(ca)));
            host = builder.Build();
            host.UseWebSockets();
            host.Run(Serve);
        }

        async Task Serve(HttpContext http)
        {
            Interlocked.Increment(ref Requests);
            if (Custom != null) { await Custom(http); return; }
            var req = http.Request;
            var ct = http.RequestAborted;
            const string pods = "/api/v1/namespaces/test/pods";
            if (req.Path == pods + "/web/portforward")
            {
                using var ws = await http.WebSockets.AcceptWebSocketAsync("v4.channel.k8s.io");
                using var backend = new System.Net.Sockets.TcpClient();
                await backend.ConnectAsync(IPAddress.Loopback, BackendPort, ct);
                using var stream = backend.GetStream();
                async Task Send()
                {
                    var buf = new byte[8192];
                    while (await stream.ReadAsync(buf.AsMemory(1), ct) is int n && n > 0)
                        await ws.SendAsync(buf.AsMemory(0, n + 1), WebSocketMessageType.Binary, true, ct);
                }
                async Task Receive()
                {
                    var buf = new byte[65536];
                    while (true)
                    {
                        var read = await ws.ReceiveAsync(buf.AsMemory(), ct);
                        if (read.MessageType == WebSocketMessageType.Close) break;
                        await stream.WriteAsync(buf.AsMemory(1, read.Count - 1), ct);
                    }
                }
                var pumps = new[] { Send(), Receive() };
                await Task.WhenAny(pumps);
                ws.Abort();
                backend.Close();
                await Task.WhenAll(pumps).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                return;
            }
            if (req.Path == pods && req.Query["watch"] == "true")
            {
                Assert.Equal("7", req.Query["resourceVersion"]);
                http.Response.ContentType = "application/json";
                if (WatchStatus == 410 && req.Query["timeoutSeconds"] == "300")
                {
                    WatchStatus = 200;
                    http.Response.StatusCode = 410;
                    return;
                }
                http.Response.StatusCode = WatchStatus;
                if (WatchStatus == 200)
                {
                    var replacement = Pod.Replace("\"uid\":\"uid\"", "\"uid\":\"new\"").Replace("cri://one", "cri://two");
                    if (req.Query["timeoutSeconds"] == "300")
                    {
                        try
                        {
                            await http.Response.StartAsync(ct);
                            await http.Response.Body.FlushAsync(ct);
                            await Release.Task.WaitAsync(ct);
                            replacement = replacement.Replace("\"resourceVersion\":\"7\"", "\"resourceVersion\":\"8\"");
                            await http.Response.WriteAsync($$"""{"type":"ADDED","object":{{replacement}}}""", ct);
                            await http.Response.Body.FlushAsync(ct);
                            await Task.Delay(Timeout.Infinite, ct);
                        }
                        finally { Stopped.TrySetResult(); }
                        return;
                    }
                    await http.Response.WriteAsync($$"""{"type":"ADDED","object":{{replacement}}}""", ct);
                }
                return;
            }
            if (req.Path == pods + "/web/log" && req.Query["follow"] == "true")
            {
                try
                {
                    await http.Response.WriteAsync("hello\npassword=tiny\njwt:\nsmall\n-----END KEY----- -----BEGIN OTHER-----\nshort\n", ct);
                    await http.Response.Body.FlushAsync(ct);
                    await Release.Task.WaitAsync(ct);
                    await http.Response.WriteAsync("later\n", ct);
                    await Task.Delay(Timeout.Infinite, ct);
                }
                finally { Stopped.TrySetResult(); }
                return;
            }
            if (req.Path == pods + "/web/exec" &&
                req.Query["command"].SequenceEqual(new[] { "/bin/bash", "-l" }))
            {
                using var ws = await http.WebSockets.AcceptWebSocketAsync("v5.channel.k8s.io");
                var buf = new byte[256];
                async Task<string> Next() => Encoding.ASCII.GetString(buf, 0, (await ws.ReceiveAsync(buf.AsMemory(), ct)).Count);
                Assert.Equal("\u0004{\"Width\":80,\"Height\":24}", await Next());
                if (IdleExec)
                {
                    Ready.SetResult();
                    try { await Next(); }
                    finally { Stopped.TrySetResult(); }
                    return;
                }
                Assert.Equal("\u0004{\"Width\":100,\"Height\":42}", await Next());
                Assert.Equal("\0abc", await Next());
                await ws.SendAsync("\u0001abc"u8.ToArray(), WebSocketMessageType.Binary, true, ct);
                await ws.SendAsync("\u0003{\"status\":\"Failure\",\"reason\":\"NonZeroExitCode\",\"details\":{\"causes\":[{\"reason\":\"ExitCode\",\"message\":\"7\"}]}}"u8.ToArray(),
                    WebSocketMessageType.Binary, true, ct);
                await ExecWebSocket.CloseAsync(ws, ct);
                return;
            }
            http.Response.ContentType = "application/json";
            await http.Response.WriteAsync(req.Path.Value switch
            {
                "/api/v1" => """{"groupVersion":"v1","resources":[{"name":"pods","kind":"Pod","namespaced":true}]}""",
                pods => $$"""{"kind":"PodList","apiVersion":"v1","metadata":{"resourceVersion":"7"},"items":[{{Pod}}]}""",
                pods + "/web" => Changed ? Pod.Replace("cri://one", "cri://two") : Pod,
                "/apis/authorization.k8s.io/v1/selfsubjectaccessreviews" => """{"status":{"allowed":true}}""",
                _ => throw new InvalidOperationException()
            }, ct);
        }

        public async Task<Profile> Start(string file)
        {
            await host.StartAsync();
            var cert = Convert.ToBase64String(Encoding.ASCII.GetBytes(ca.ExportCertificatePem()));
            string config = $$"""
                apiVersion: v1
                kind: Config
                clusters:
                - name: fixture
                  cluster: {server: '{{host.Urls.Single()}}', certificate-authority-data: '{{cert}}'}
                users:
                - name: example
                  user: {token: synthetic-fixture}
                contexts:
                - name: dev
                  context: {cluster: fixture, user: example}
                """;
            File.WriteAllText(file, config);
            return Profile.ForTarget(new KubeconfigTarget(), file, "dev", preferredNamespace: "test");
        }

        public async ValueTask DisposeAsync()
        {
            await host.StopAsync(TimeSpan.FromSeconds(1));
            await host.DisposeAsync();
            ca.Dispose();
        }
    }

    static JsonObject StreamReview(Profile target) => new() { ["path"] = target.LocalPath, ["context"] = target.Context };

    static JsonObject StreamPreview(bool terminal)
    {
        JsonObject body = new()
        {
            ["namespace"] = "test", ["name"] = "web", ["uid"] = "uid", ["revision"] = "7",
            ["container"] = "app", ["runtime"] = "cri://one", ["restarts"] = 1L, ["mode"] = terminal ? "exec" : "follow"
        };
        if (terminal) { body["argv"] = new JsonArray("/bin/bash", "-l"); body["columns"] = 80; body["rows"] = 24; }
        return body;
    }

    [Theory]
    [InlineData("subscribe")]
    [InlineData("watch-follow")]
    [InlineData("watch-exec")]
    [InlineData("watch-expired")]
    [InlineData("watch-denied")]
    [InlineData("exec")]
    [InlineData("follow")]
    [InlineData("changed")]
    [InlineData("replace")]
    [InlineData("logout")]
    [InlineData("tab")]
    [InlineData("pending")]
    [InlineData("idle-exec")]
    [InlineData("expire")]
    public async Task PodStreamEndpoint(string scenario)
    {
        if (!OperatingSystem.IsLinux()) return;
        bool exec = scenario is "exec" or "idle-exec" or "watch-exec";
        await using var api = new PodApi();
        var target = await api.Start(Path.Combine(root, "fixture"));
        var config = Fixture() with { Profiles = [target] };
        await Start(tls: true, config: config);
        var cookie = await SignIn();
        string? lease = null;
        async Task<JsonObject> Call(string action, JsonObject body, int expected = 200)
        {
            if (lease != null) body["lease"] = lease;
            using var result = await Post("/workspace/kube/" + action, expected, cookie, body.ToJsonString());
            return expected == 200 ? JsonNode.Parse(await result.Content.ReadAsStringAsync())!.AsObject() : new();
        }
        var review = StreamReview(target);
        var opened = await Call("review", review);
        lease = (string)opened["lease"]!;
        Assert.Equal("Ok", (string?)(await Call("approve", new()))["state"]);
        await Call("status", new());
        Assert.Equal("Expired", (string?)(await Call("stream-preview", StreamPreview(exec)))["state"]);
        JsonObject scope = new()
        {
            ["namespace"] = "test", ["group"] = "", ["version"] = "v1", ["resource"] = "pods", ["scope"] = "Namespace"
        };
        var list = await Call("list", scope);
        Assert.Equal("Ok", (string?)list["state"]);
        var watch = scope.DeepClone().AsObject();
        watch["watchId"] = (string)list["watchId"]!;
        if (scenario == "exec")
        {
            foreach (var argv in new[] { new JsonArray("sh", null), new JsonArray("sh", 1) })
            {
                var invalid = StreamPreview(true);
                invalid["argv"] = argv;
                await Call("stream-preview", invalid, 400);
            }
        }
        var wrong = StreamPreview(exec);
        wrong["uid"] = "replacement";
        Assert.Equal("Expired", (string?)(await Call("stream-preview", wrong))["state"]);
        wrong = StreamPreview(exec);
        wrong["restarts"] = 2;
        Assert.Equal("Changed", (string?)(await Call("stream-preview", wrong))["state"]);
        wrong = StreamPreview(exec);
        wrong["runtime"] = "cri://other";
        Assert.Equal("Changed", (string?)(await Call("stream-preview", wrong))["state"]);
        wrong = StreamPreview(exec);
        wrong["namespace"] = "other";
        Assert.Equal("Expired", (string?)(await Call("stream-preview", wrong))["state"]);
        async Task<JsonObject> Plan() => new()
        {
            ["review"] = (string)(await Call("stream-preview", StreamPreview(exec)))["review"]!, ["confirmed"] = true
        };
        var declined = await Plan();
        declined["confirmed"] = false;
        Assert.Equal("Denied", (string?)(await Call("stream-confirm", declined))["state"]);
        declined["confirmed"] = true;
        await Call("stream-confirm", declined, 409);
        var tamper = await Plan();
        tamper["command"] = "other";
        await Call("stream-confirm", tamper, 400);
        tamper.Remove("command");
        await Call("stream-confirm", tamper, 409);
        if (scenario == "subscribe")
        {
            api.WatchStatus = 410;
            watch["cursor"] = "";
            watch["namespace"] = "other";
            Assert.Equal("Expired", (string?)(await Call("subscribe", watch))["state"]);
            watch["namespace"] = "test";
            watch["resource"] = "services";
            Assert.Equal("Expired", (string?)(await Call("subscribe", watch))["state"]);
            watch["resource"] = "pods";
            watch["resourceVersion"] = "7";
            await Call("subscribe", watch, 400);
            watch.Remove("resourceVersion");
            var subscription = await Call("subscribe", watch);
            using var transport = await Connect(cookie);
            await using var live = await Browser.AttachFixture(transport, subscription["grant"]!.AsObject(), tab);
            Assert.False(live.Duplex);
            using var deadline = new CancellationTokenSource(Bound);
            async Task<Clusters.WatchBatch> Next() =>
                (await Desktop.Cluster.WatchWire.ReadAsync(live, (string)watch["watchId"]!, deadline.Token))!;
            var ready = await Next();
            Assert.Equal(Clusters.State.Ok, ready.State);
            Assert.True(ready.Reset);
            Assert.Contains("cri://one", Assert.Single(ready.Changes).Row.RawJson);
            // Prove a listening socket doesn't own the tab request queue.
            await Call("status", new());
            api.Release.TrySetResult();
            var delta = await Next();
            var row = Assert.Single(delta.Changes, c => !c.Deleted).Row;
            Assert.Equal("new", row.Uid);
            Assert.Equal("8", row.Revision);
            Assert.NotEmpty(delta.Cursor);
            Assert.NotEqual(row.Revision, delta.Cursor);
            Assert.Contains("cri://two", row.RawJson);
            await Call("disconnect", new());
            await api.Stopped.Task.WaitAsync(Bound);
            return;
        }
        if (scenario.StartsWith("watch-", StringComparison.Ordinal))
        {
            if (exec)
            {
                scope["name"] = "web";
                scope["uid"] = "uid";
                Assert.Equal("Ok", (string?)(await Call("detail", scope))["state"]);
            }
            var ticket = await Plan();
            api.WatchStatus = scenario switch { "watch-expired" => 410, "watch-denied" => 403, _ => 200 };
            var result = await Call("check-changes", watch);
            Assert.Single(result);
            if (scenario == "watch-denied")
            {
                Assert.Equal("Denied", (string?)result["state"]);
                ticket["confirmed"] = false;
                Assert.Equal("Denied", (string?)(await Call("stream-confirm", ticket))["state"]);
            }
            else
            {
                Assert.Equal(scenario == "watch-expired" ? "Expired" : "Changed", (string?)result["state"]);
                await Call("stream-confirm", ticket, 409);
                Assert.Equal("Expired", (string?)(await Call("stream-preview", StreamPreview(exec)))["state"]);
                var replacement = StreamPreview(exec);
                replacement["uid"] = "new";
                replacement["runtime"] = "cri://two";
                Assert.Equal("Expired", (string?)(await Call("stream-preview", replacement))["state"]);
                Assert.Equal("Expired", (string?)(await Call("check-changes", watch))["state"]);
            }
            return;
        }
        var confirm = await Plan();
        api.IdleExec = scenario == "idle-exec";
        api.Changed = scenario == "changed";
        var reply = await Call("stream-confirm", confirm);
        await Call("stream-confirm", confirm, 409);
        if (api.Changed)
        {
            Assert.Equal("Changed", (string?)reply["state"]);
            Assert.Null(reply["grant"]);
            return;
        }
        Assert.Equal("Ok", (string?)reply["state"]);
        if (scenario == "pending")
        {
            await Call("disconnect", new());
            await api.Stopped.Task.WaitAsync(Bound);
            return;
        }
        using var socket = await Connect(cookie);
        await using var stream = await Browser.AttachFixture(socket, reply["grant"]!.AsObject(), tab);
        Assert.Equal(exec, stream.Duplex);
        var bytes = new byte[128];
        async Task<int> Read() => (await stream.ReadAsync(bytes).AsTask().WaitAsync(Bound)).Count;
        if (scenario == "idle-exec")
        {
            await api.Ready.Task.WaitAsync(Bound);
            await Call("disconnect", new());
            await api.Stopped.Task.WaitAsync(Bound);
            await Assert.ThrowsAnyAsync<WebSocketException>(() => Read());
            return;
        }
        if (exec)
        {
            await stream.ResizeAsync(100, 42);
            await stream.WriteAsync("abc"u8.ToArray());
            Assert.Equal("abc", Encoding.UTF8.GetString(bytes, 0, await Read()));
            var end = await stream.ReadAsync(bytes).AsTask().WaitAsync(Bound);
            Assert.Equal(0, end.Count);
            Assert.Equal(7, end.ExitCode);
            return;
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => stream.WriteAsync(new byte[1]).AsTask());
        var text = "";
        while (text.Count(c => c == '\n') < 6)
        {
            int n = await Read();
            Assert.True(n > 0);
            text += Encoding.UTF8.GetString(bytes, 0, n);
        }
        Assert.Equal("hello\npassword=tiny\njwt:\nsmall\n-----END KEY----- -----BEGIN OTHER-----\nshort\n", text);
        if (scenario == "follow")
        {
            Assert.Equal("Changed", (string?)(await Call("check-changes", watch))["state"]);
            api.Release.SetResult();
            Assert.Equal("later\n", Encoding.UTF8.GetString(bytes, 0, await Read()));
        }
        var wait = Read();
        if (scenario == "tab") await Post("/workspace/close", 200, cookie);
        else if (scenario == "logout") await Post(Logout, 200, cookie);
        else if (scenario == "replace") await Call("review", review);
        else if (scenario == "expire")
        {
            clock.Advance(TimeSpan.FromSeconds(31));
            await Host.Sweep().WaitAsync(Bound);
        }
        else await Call("disconnect", new());
        await Assert.ThrowsAnyAsync<WebSocketException>(() => wait);
        await api.Stopped.Task.WaitAsync(Bound);
    }
}
