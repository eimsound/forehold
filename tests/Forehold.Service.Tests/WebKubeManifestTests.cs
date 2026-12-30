using Microsoft.AspNetCore.Http;
using System.Text.Json.Nodes;
using Xunit;

namespace Forehold.Service.Tests;

public partial class WebKubeTests
{
    static JsonObject Current(Fixture f) => new() { ["path"] = f.Target.LocalPath, ["context"] = f.Target.Context };

    static async Task EnableYaml(Fixture f)
    {
        var review = await f.Call("review", Current(f));
        f.Lease = (string)review["lease"]!;
        Assert.True((bool)review["canReadYaml"]!);
        Assert.Equal("Ok", (string?)(await f.Call("approve"))["state"]);
    }

    [Fact]
    public async Task DisposableManifestRejectsUnpairedSurrogatesBeforeDispatch()
    {
        if (Environment.GetEnvironmentVariable("FOREHOLD_MANIFEST_ENVTEST") != "1") return;
        await using var f = new Fixture(Environment.GetEnvironmentVariable("FOREHOLD_KUBECONFIG")!,
            context: Environment.GetEnvironmentVariable("FOREHOLD_ADMIN_CONTEXT")!);
        // Fixture.Call reserializes strings, which replaces or throws on lone surrogates.
        await using var gateway = new KubeGateway(new ServerProfiles(new([f.Target])));
        var review = await gateway.Handle("review", Current(f), default);
        var request = List("apps", "deployments");
        request["lease"] = (string)review["lease"]!;
        Task<JsonObject> Call(string action) => gateway.Handle(action, request, default);
        Assert.Equal("Ok", (string?)(await Call("approve"))["state"]);
        var row = Rows(await Call("list")).Single(r => r.Name == "web");
        request["name"] = row.Name;
        request["kind"] = "Deployment";
        request["uid"] = row.Uid;
        request["revision"] = row.Revision;
        request["approved"] = true;
        var opened = await Call("read-yaml");
        Assert.Equal("Ok", (string?)opened["state"]);
        request["document"] = (string)opened["document"]!;
        foreach (var action in new[] { "dry-run-yaml", "save-yaml" })
        {
            foreach (var draft in new[] { JsonValue.Create("private: \ud800"), JsonNode.Parse("\"private: \\udc00\"") })
            {
                request["yaml"] = draft;
                var result = await Call(action);
                Assert.Equal("Invalid", (string?)result["state"]);
                Assert.Single(result);
            }
        }
        request["yaml"] = "# \U0001F680\n" + (string)opened["yaml"]!;
        Assert.Equal("Ok", (string?)(await Call("dry-run-yaml"))["state"]);
    }

    [Fact]
    public async Task DisposableManifestConditionalUpdate()
    {
        if (Environment.GetEnvironmentVariable("FOREHOLD_MANIFEST_ENVTEST") != "1") return;
        var file = Environment.GetEnvironmentVariable("FOREHOLD_KUBECONFIG")!;
        var admin = Environment.GetEnvironmentVariable("FOREHOLD_ADMIN_CONTEXT")!;
        await using var f = new Fixture(file, context: admin);
        await using var otherEditor = new Fixture(file, context: admin);
        await using var limited = new Fixture(file);
        foreach (var client in new[] { f, otherEditor, limited })
        {
            await EnableYaml(client);
        }
        var list = List("apps", "deployments");
        async Task<JsonObject> Open(Fixture client)
        {
            var rows = await client.Call("list", list);
            Assert.Null(rows["yaml"]);
            var row = Rows(rows).Single(r => r.Name == "web");
            var target = new JsonObject
            {
                ["group"] = "apps", ["version"] = "v1", ["resource"] = "deployments",
                ["kind"] = "Deployment", ["name"] = "web", ["namespace"] = "forehold",
                ["uid"] = row.Uid, ["revision"] = row.Revision, ["approved"] = true
            };
            foreach (var key in new[] { "uid", "revision", "resource" })
            {
                var forged = target.DeepClone().AsObject();
                forged[key] = "other";
                Assert.Equal("Expired", (string?)(await client.Call("read-yaml", forged))["state"]);
            }
            var result = await client.Call("read-yaml", target);
            Assert.Equal("Ok", (string?)result["state"]);
            target["document"] = (string)result["document"]!;
            target["yaml"] = ((string)result["yaml"]!).Replace("example.invalid/web:v1", "example.invalid/web:v2");
            return target;
        }

        var retired = await Open(f);
        await f.Call("close-yaml", new() { ["document"] = (string)retired["document"]! });
        Assert.Equal("Expired", (string?)(await f.Call("save-yaml", retired))["state"]);
        var denied = await Open(limited);
        Assert.Equal("Denied", (string?)(await limited.Call("dry-run-yaml", denied))["state"]);
        Assert.Equal("Denied", (string?)(await limited.Call("save-yaml", denied))["state"]);
        Assert.Equal("Expired", (string?)(await limited.Call("save-yaml", denied))["state"]);
        // The API server checks update permission before it compares resource versions.
        var stale = await Open(otherEditor);
        var draft = await Open(f);
        Assert.Equal((string?)draft["revision"], (string?)stale["revision"]);
        await f.Call("close-yaml", new() { ["document"] = (string)retired["document"]! });
        foreach (var key in new[] { "document", "uid", "revision", "kind", "name" })
        {
            var forged = draft.DeepClone().AsObject();
            forged[key] = "other";
            Assert.Equal("Expired", (string?)(await f.Call("save-yaml", forged))["state"]);
        }
        var invalid = draft.DeepClone().AsObject();
        invalid["yaml"] = new string('界', 100000);
        Assert.Equal("Limit", (string?)(await f.Call("save-yaml", invalid))["state"]);
        invalid["yaml"] = "private: [";
        var error = await f.Call("save-yaml", invalid);
        Assert.Equal("Invalid", (string?)error["state"]);
        Assert.Null(error["yaml"]);
        Assert.DoesNotContain("private", error.ToJsonString());
        Assert.Equal("Expired", (string?)(await f.Call("save-yaml", draft))["state"]);
        draft["document"] = (string)error["document"]!;
        var test = await f.Call("dry-run-yaml", draft);
        Assert.Equal("Ok", (string?)test["state"]);
        Assert.True(((string)test["yaml"]!).IndexOf("example.invalid/web:v2", StringComparison.Ordinal) >= 0);
        var saved = await f.Call("save-yaml", draft);
        Assert.Equal("Submitted", (string?)saved["state"]);
        Assert.NotEqual((string?)draft["revision"], (string?)saved["revision"]);
        Assert.NotEqual((string?)draft["document"], (string?)saved["document"]);
        Assert.Equal("Expired", (string?)(await f.Call("save-yaml", draft))["state"]);
        Assert.Equal("Conflict", (string?)(await otherEditor.Call("save-yaml", stale))["state"]);
        Assert.Equal("Expired", (string?)(await otherEditor.Call("save-yaml", stale))["state"]);
        var actual = Rows(await f.Call("list", list)).Single(r => r.Name == "web");
        Assert.Equal((string?)saved["revision"], actual.Revision);
        Assert.Equal((string?)draft["uid"], actual.Uid);

        await EnableYaml(f);
        var lookup = List("apps", "deployments");
        lookup["name"] = "web";
        var current = Rows(await f.Call("lookup", lookup)).Single();
        lookup["uid"] = current.Uid;
        lookup["revision"] = current.Revision;
        lookup["kind"] = "Deployment";
        lookup["approved"] = true;
        var reopened = await f.Call("read-yaml", lookup);
        Assert.Equal("Ok", (string?)reopened["state"]);
        Assert.True((bool)reopened["editable"]!);
        Assert.NotNull(reopened["document"]);
        Assert.Equal("Expired", (string?)(await f.Call("save-yaml", draft))["state"]);
        await f.Call("disconnect");
        await f.Reject(409, "read-yaml", lookup);
    }
}

public sealed partial class WebAuthTests
{
    [Theory]
    [InlineData("Changed")]
    [InlineData("Missing")]
    [InlineData("Conflict")]
    [InlineData("Submitted")]
    [InlineData("Watch")]
    [InlineData("Reset")]
    public async Task NamespaceManifestRequiresNewEvidenceAfterInvalidation(string outcome)
    {
        const string ns = """
            {"apiVersion":"v1","kind":"Namespace","metadata":{"name":"test","uid":"original","resourceVersion":"7"}}
            """;
        var updated = ns.Replace("\"7\"", "\"8\"");
        await using var api = new PodApi();
        api.Custom = async http =>
        {
            var req = http.Request;
            if (req.Query["watch"] == "true")
            {
                if (outcome == "Reset") http.Response.StatusCode = 410;
                else await http.Response.WriteAsync($$"""{"type":"MODIFIED","object":{{updated}}}""");
                return;
            }
            if (req.Path == "/api/v1/namespaces/test" && outcome == "Missing")
                http.Response.StatusCode = 404;
            await http.Response.WriteAsync(req.Path.Value switch
            {
                "/api/v1/namespaces" => $$"""{"metadata":{"resourceVersion":"7"},"items":[{{ns}}]}""",
                "/api/v1/namespaces/test/pods" => """{"metadata":{"resourceVersion":"7"},"items":[]}""",
                "/api/v1/namespaces/test" when outcome == "Changed" => ns.Replace("original", "other"),
                "/api/v1/namespaces/test" when outcome == "Conflict" || req.Method == "PUT" => updated,
                "/api/v1/namespaces/test" => ns,
                _ => throw new InvalidOperationException()
            });
        };
        var profile = await api.Start(Path.Combine(root, "config"));
        var issuer = new CaptureIssuer();
        await using var gateway = new KubeGateway(new ServerProfiles(new([profile])), issuer);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var review = await gateway.Handle("review", StreamReview(profile), deadline.Token);
        async Task<JsonObject> Call(string action, JsonObject request, string expected = "Ok")
        {
            request["lease"] = (string)review["lease"]!;
            var result = await gateway.Handle(action, request, deadline.Token);
            Assert.Equal(expected, (string?)result["state"]);
            return result;
        }
        await Call("approve", new());
        var list = new JsonObject { ["group"] = "", ["version"] = "v1", ["resource"] = "namespaces",
            ["scope"] = "Cluster", ["namespace"] = "" };
        var page = await Call("list", list);
        // Switching resources must leave the picker's evidence intact.
        await Call("list", new() { ["group"] = "", ["version"] = "v1", ["resource"] = "pods",
            ["scope"] = "Namespace", ["namespace"] = "test" });
        var target = new JsonObject { ["group"] = "", ["version"] = "v1", ["resource"] = "namespaces",
            ["kind"] = "Namespace", ["namespace"] = "", ["name"] = "test", ["uid"] = "original",
            ["revision"] = "7", ["approved"] = true };
        if (outcome is "Watch" or "Reset")
        {
            list["watchId"] = (string)page["watchId"]!;
            list["cursor"] = "";
            await Call("subscribe", list);
            await using var source = issuer.Source;
            Assert.True((await source.ReadAsync(new byte[8192], deadline.Token)).Count > 0);
        }
        else if (outcome == "Submitted")
        {
            var doc = await Call("read-yaml", target);
            target["document"] = (string)doc["document"]!;
            target["yaml"] = (string)doc["yaml"]!;
            await Call("save-yaml", target, outcome);
        }
        else await Call("read-yaml", target, outcome);
        var requests = api.Requests;
        await Call("read-yaml", target, "Expired");
        Assert.Equal(requests, api.Requests);
    }
}
