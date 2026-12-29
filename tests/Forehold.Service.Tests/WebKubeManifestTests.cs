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
        await using var f = new Fixture(file, context: Environment.GetEnvironmentVariable("FOREHOLD_ADMIN_CONTEXT")!);
        await using var limited = new Fixture(file);
        foreach (var client in new[] { f, limited })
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
        var draft = await Open(f);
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
        Assert.Equal("Conflict", (string?)(await limited.Call("save-yaml", denied))["state"]);
        Assert.Equal("Expired", (string?)(await limited.Call("save-yaml", denied))["state"]);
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
