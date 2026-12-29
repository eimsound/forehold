using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Forehold.Service.Tests;

public partial class WebKubeTests
{
    [Fact]
    public async Task PodAttemptsMetricsAndForwardReview()
    {
        if (!OperatingSystem.IsLinux()) return;
        const string pod = """
            {"kind":"Pod","apiVersion":"v1","metadata":{"name":"web","namespace":"forehold","uid":"u","resourceVersion":"7"},
             "spec":{"containers":[{"name":"main","env":[{"name":"MODE","value":"private-value"}]}]},
             "status":{"phase":"Running","conditions":[{"type":"Ready","status":"True"}],"containerStatuses":[{"name":"main","ready":true,"restartCount":1,
              "containerID":"runtime://current","lastState":{"terminated":{"containerID":"runtime://last"}}}]}}
            """;
        using var key = ECDsa.Create();
        var csr = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        csr.CertificateExtensions.Add(names.Build());
        using var cert = csr.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0, l => l.UseHttps(cert)));
        await using var app = builder.Build();
        int discoveries = 0, tails = 0, lists = 0, podGets = 0;
        int changeAt = 0, revokeAt = 0;
        int watches = 0;
        app.Run(async http =>
        {
            http.Response.ContentType = "application/json";
            if (http.Request.Query["watch"] == "true")
            {
                Assert.Equal("/api/v1/namespaces/forehold/pods", http.Request.Path.Value);
                Assert.Equal("collection", http.Request.Query["resourceVersion"]);
                switch (Interlocked.Increment(ref watches))
                {
                    case 1: await http.Response.WriteAsync($$"""{"type":"MODIFIED","object":{{pod}}}"""); break;
                    case 2: http.Response.StatusCode = 410; break;
                    default: http.Response.StatusCode = 401; break;
                }
                return;
            }
            if (http.Request.Path == "/apis/expired/v1")
            {
                http.Response.StatusCode = 401;
                return;
            }
            if (http.Request.Path == "/apis/busy/v1")
            {
                http.Response.StatusCode = 429;
                return;
            }
            if (http.Request.Path == "/api/v1/namespaces/forehold/pods/web")
            {
                var get = Interlocked.Increment(ref podGets);
                var revoked = Volatile.Read(ref revokeAt);
                if (revoked > 0 && get >= revoked) http.Response.StatusCode = 401;
                else await http.Response.WriteAsync(get == Volatile.Read(ref changeAt)
                    ? pod.Replace("runtime://current", "runtime://replacement") : pod);
                return;
            }
            var body = http.Request.Path.Value switch
            {
                "/api/v1" when Interlocked.Increment(ref discoveries) > 0 =>
                    """{"groupVersion":"v1","resources":[{"name":"pods","kind":"Pod","namespaced":true}]}""",
                "/api/v1/namespaces/forehold/pods" when Interlocked.Increment(ref lists) > 0 =>
                    $$"""{"kind":"PodList","apiVersion":"v1","metadata":{"resourceVersion":"collection"},"items":[{{pod}}]}""",
                "/api/v1/namespaces/forehold/pods/web/log" when Interlocked.Increment(ref tails) > 0 =>
                    (http.Request.Query["previous"] == "true" ? "last" : "current") + "\ntoken=private-value",
                "/apis/metrics.k8s.io/v1beta1" =>
                    """{"groupVersion":"metrics.k8s.io/v1beta1","resources":[{"name":"pods","kind":"PodMetrics","namespaced":true}]}""",
                "/apis/metrics.k8s.io/v1beta1/namespaces/forehold/pods" =>
                    """
                    {"apiVersion":"metrics.k8s.io/v1beta1","kind":"PodMetricsList","items":[{"metadata":{"name":"web","namespace":"forehold"},
                     "containers":[{"name":"main","usage":{"cpu":"2m","memory":"32Mi"}}]}]}
                    """,
                _ => null
            };
            if (body == null) http.Response.StatusCode = 404;
            else await http.Response.WriteAsync(body);
        });
        await app.StartAsync();
        string path = Path.GetTempFileName();
        try
        {
            var ca = Convert.ToBase64String(System.Text.Encoding.ASCII.GetBytes(cert.ExportCertificatePem()));
            File.WriteAllText(path, $$"""
                apiVersion: v1
                kind: Config
                clusters:
                - name: local
                  cluster: {server: '{{app.Urls.Single()}}', certificate-authority-data: '{{ca}}'}
                users:
                - name: example
                  user: {token: synthetic-fixture}
                contexts:
                - name: Forehold-Limited
                  context: {cluster: local, user: example}
                """);
            await using var f = new Fixture(path);
            await f.Review();
            Assert.Equal("Ok", (string?)(await f.Call("approve"))["state"]);
            Assert.Equal(0, discoveries);
            var metrics = List("metrics.k8s.io", "pods");
            metrics["version"] = "v1beta1";
            var sample = Rows(await f.Call("metrics", metrics)).Single().Samples.Single();
            Assert.Equal(2_000_000, sample.CpuNanos);
            Assert.Equal(32 << 20, sample.MemoryBytes);
            var row = Rows(await f.Call("list", List("", "pods"))).Single();
            Assert.Equal("MODE", row.Containers.Single().Environment.Single());
            Assert.Equal("private-value", row.Containers.Single().EnvironmentValues["MODE"]);
            Assert.Contains("private-value", row.RawJson);
            var request = new JsonObject
            {
                ["namespace"] = "forehold", ["name"] = row.Name, ["uid"] = row.Uid, ["container"] = "main",
                ["init"] = false, ["runtime"] = "runtime://current", ["last"] = "runtime://other",
                ["restarts"] = 1, ["previous"] = true
            };
            async Task<JsonObject> Tail(int gets = 2, int logs = 1)
            {
                var before = (podGets, tails);
                var result = await f.Call("logs", request);
                Assert.Equal((gets, logs), (podGets - before.podGets, tails - before.tails));
                return result;
            }
            var stale = await Tail(1, 0);
            Assert.Equal("Changed", (string?)stale["state"]);
            Assert.Null(stale["text"]);
            request["last"] = "runtime://last";
            Assert.Equal("last\ntoken=private-value", (string?)(await Tail())["text"]);
            request["previous"] = false;
            Assert.Equal("current\ntoken=private-value", (string?)(await Tail())["text"]);
            Assert.Equal(2, tails);
            Volatile.Write(ref changeAt, podGets + 2);
            var changed = await Tail();
            Assert.Equal("Changed", (string?)changed["state"]);
            Assert.Null(changed["text"]);
            Assert.Null(changed["characters"]);
            Assert.Equal(1, lists);
            Assert.Equal(0, discoveries);
            var resolve = new JsonObject { ["namespace"] = "forehold", ["kind"] = "Pod", ["name"] = row.Name,
                ["uid"] = row.Uid, ["port"] = 8080 };
            var choices = await f.Call("resolve", resolve);
            Assert.Equal("Ok", (string?)choices["state"]);
            Assert.Equal("u", (string?)Assert.Single(choices["choices"]!.AsArray())!["pod"]!["uid"]);
            Assert.Empty((await f.Call("status"))["handles"]!.AsArray());
            Assert.Equal("Throttled", (string?)(await f.Call("discover", List("busy", "anything")))["state"]);
            Assert.Equal("Throttled", (string?)(await f.Call("list", List("", "pods")))["state"]);
            Assert.Equal(1, lists);

            await f.Review();
            Assert.Equal("Ok", (string?)(await f.Call("approve"))["state"]);
            Volatile.Write(ref revokeAt, podGets + 2);
            var revoked = await Tail(3);
            Assert.Equal("Unauthorized", (string?)revoked["state"]);
            Assert.Null(revoked["text"]);
            Assert.Null(revoked["characters"]);
            Volatile.Write(ref revokeAt, 0);
            await f.Reject(409, "status");

            await f.Review();
            Assert.Equal("Ok", (string?)(await f.Call("approve"))["state"]);
            Assert.Equal("Unauthorized", (string?)(await f.Call("discover", List("expired", "anything")))["state"]);
            await f.Reject(409, "status");
            Assert.Empty(await f.Call("disconnect"));

            // Delayed cleanup of the expired lease must leave its replacement usable.
            var expired = f.Lease;
            await f.Review();
            var replacement = f.Lease;
            f.Lease = expired;
            await f.Reject(409, "disconnect");
            f.Lease = replacement;
            Assert.Equal("Ok", (string?)(await f.Call("approve"))["state"]);
            Assert.Empty(await f.Call("disconnect"));
            Assert.Empty(await f.Call("disconnect"));
            await f.Reject(409, "status");

            await WatchChanges(path);
            Assert.Equal(4, watches);
            Assert.Equal(4, lists);
        }
        finally
        {
            File.Delete(path);
            await app.StopAsync();
        }
    }

    static async Task WatchChanges(string path)
    {
        await using var f = new Fixture(path);
        var query = List("", "pods");
        var check = List("", "pods");
        check["watchId"] = "invented";
        async Task Expect(string state)
        {
            var result = await f.Call("check-changes", check);
            Assert.Single(result);
            Assert.Equal(state, (string?)result["state"]);
        }
        foreach (var expected in new[] { "Changed", "Expired", "Unauthorized" })
        {
            await f.Review();
            await f.Reject(409, "check-changes", check);
            await f.Call("approve");
            await Expect("Expired");
            var list = await f.Call("list", query);
            Assert.DoesNotContain("collection", list.ToJsonString());
            check["watchId"] = (string)list["watchId"]!;
            check["namespace"] = "default";
            await Expect("Expired");
            check["namespace"] = "forehold";
            check["group"] = "metrics.k8s.io";
            await Expect("Unsupported");
            check["group"] = "other";
            await Expect("Expired");
            check["group"] = "";
            check["resourceVersion"] = "7";
            await f.Reject(400, "check-changes", check);
            check.Remove("resourceVersion");
            var target = new JsonObject { ["namespace"] = "forehold", ["kind"] = "Pod", ["name"] = "web",
                ["uid"] = "u", ["port"] = 8080 };
            var choice = await f.Call("resolve", target);
            Assert.Equal("Ok", (string?)choice["state"]);
            await Expect(expected);
            await f.Reject(409, "start", new() { ["review"] = (string)choice["review"]!, ["index"] = 0,
                ["serverLoopback"] = true });
            await f.Reject(409, "resolve", target);
            if (expected == "Unauthorized") await f.Reject(409, "check-changes", check);
            else await Expect("Expired");
        }
    }
}
