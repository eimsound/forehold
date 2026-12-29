using System.Text.Json.Nodes;
using Xunit;

namespace Forehold.Service.Tests;

public sealed partial class WebAuthTests
{
    [Fact]
    public async Task BrowserCookieDispatchesOnlyRegisteredWorkspacesAndConfiguredSockets()
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var engine = new WebEngineTests.Fixture();
        await engine.Start();
        var key = engine.Config.Profiles![0].Id.ToString();
        await Start(tls: true, config: engine.Config, useCookies: true);

        async Task<JsonNode> Call(string route, JsonObject? body = null)
        {
            using var response = await Post("/workspace/" + route, 200, body: body?.ToJsonString() ?? "{}");
            return JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        }

        const string open = "/workspace/engine/open", list = "/workspace/engine/containers";
        await Post(open, 401);
        await Post(Login, 401, body: """{"password":"wrong"}""");
        await Post(Profiles, 401);
        await Post(Login, 200, body: Credentials);
        await Post(Session, 200);
        var profile = Assert.Single((await Call("profiles"))["profiles"]!.AsArray())!;
        Assert.Equal(key, (string?)profile["key"]);
        Assert.Equal(engine.Path, (string?)profile["path"]);
        Assert.Equal("docker", (string?)profile["kind"]);
        await Post("/workspace/unregistered/open", 404);
        Assert.Empty((await Call("kube/catalog"))["paths"]!.AsArray());
        await Post("/workspace/compose/open", 409, body: """{"revision":"missing"}""");
        await Post(open, 409, body: new JsonObject { ["kind"] = "docker", ["path"] = engine.Path + ".other" }.ToJsonString());
        Assert.Equal(0, engine.Calls);

        var reader = await Call("engine/open", new()
        {
            ["kind"] = (string?)profile["kind"], ["path"] = (string?)profile["path"]
        });
        Assert.NotEmpty(reader["actions"]!.AsArray());
        var request = new JsonObject { ["session"] = (string?)reader["session"] };
        var row = Assert.Single((await Call("engine/containers", request))["data"]!.AsArray())!;
        Assert.Equal(engine.Name, (string?)row["Names"]![0]);
        await Post(list, 409, body: request.ToJsonString(), page: Guid.NewGuid());
        await Post(Logout, 200);
        await Post(Session, 401);
        await Post(list, 401, body: request.ToJsonString());
        Assert.Equal(1, engine.Lists);
        Assert.Equal(0, engine.Writes);
    }
}
