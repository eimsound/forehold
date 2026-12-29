using System.Text.Json.Nodes;
using Xunit;

namespace Forehold.Service.Tests;

public partial class WebEngineTests
{
    sealed class ReviewClock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task RemoveImageRequiresListedId()
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var f = new Fixture();
        await f.Start();
        var opened = await f.Open();
        Assert.Contains("RemoveImage", (await f.Open()).ToString());
        await Denied(409, () => f.Preview("remove-image"));
        await f.Call("images");
        await Denied(409, () => f.Call("review", new() { ["operation"] = "remove-image", ["id"] = Image[..16] }));
        await Denied(409, () => f.Preview("remove-image")); // Unknown container image.
        f.State = "";
        var pending = await f.Preview("remove-image");
        Assert.Equal(0, f.Writes);
        pending["force"] = true;
        pending["id"] = Id;
        Assert.Equal("Succeeded", (string?)(await f.Call("confirm", pending))["state"]);
        Assert.Equal($"/v1.47/images/{Image}?force=false&noprune=true", f.Removed);
        await Denied(409, () => f.Call("confirm", pending));
        Assert.Equal(1, f.Writes);

        await using var native = new Fixture(true);
        await native.Start();
        opened = await native.Open();
        Assert.True((bool)opened["createOptions"]!);
        Assert.Contains("RemoveImage", opened.ToString());
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("new-tag")]
    [InlineData("used")]
    [InlineData("missing")]
    [InlineData("changed-session")]
    public async Task RemovalRevalidatesAndConsumesReview(string change)
    {
        if (!OperatingSystem.IsLinux()) return;
        var clock = new ReviewClock();
        await using var f = new Fixture(clock: clock);
        await f.Start();
        await f.Open();
        await f.Call("images");
        f.State = "";
        var pending = await f.Preview("remove-image");
        switch (change)
        {
            case "expired": clock.Now = DateTimeOffset.UtcNow.AddMinutes(2); break;
            case "new-tag": f.ImageBody = $$"""[{"Id":"{{Image}}","RepoTags":["demo:v2"]}]"""; break;
            case "missing": f.ImageBody = "[]"; break;
            case "used": f.ContainerBody = $$"""[{"Id":"{{Id}}","State":"exited","ImageID":"{{Image}}"}]"""; break;
            case "changed-session": await f.Open(); break;
        }
        if (change is "new-tag" or "used" or "missing")
            Assert.Equal("Rejected", (string?)(await f.Call("confirm", pending))["state"]);
        else await Denied(change == "revoked" ? 403 : 409, () => f.Call("confirm", pending));
        await Denied(409, () => f.Call("confirm", pending));
        Assert.Equal(0, f.Writes);
    }

    static async Task<JsonObject> Configure(Fixture f, string options)
    {
        var review = await f.Call("review", new() { ["operation"] = "create", ["id"] = Image });
        var id = (string?)review["review"];
        var plan = await f.Call("preview", new()
        {
            ["review"] = id, ["name"] = "test", ["options"] = JsonNode.Parse(options)
        });
        return new() { ["review"] = id, ["confirmation"] = (string?)plan["confirmation"] };
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FullCreateOptionsReachProvider(bool native)
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var f = new Fixture(native);
        await f.Start();
        await f.Open();
        var reference = "internal.test:5000/demo@sha256:" + new string('a', 64);
        f.ImageBody = $$"""[{"Id":"{{Image}}","RepoTags":["demo:v1"],"RepoDigests":["{{reference}}"]}]""";
        var pull = await f.Call("review", new() { ["operation"] = "pull" });
        var preview = await f.Call("preview", new() { ["review"] = (string?)pull["review"],
            ["name"] = reference, ["platform"] = "linux/arm64" });
        var result = await f.Call("confirm", new() { ["review"] = (string?)pull["review"],
            ["confirmation"] = (string?)preview["confirmation"] });
        Assert.Equal("Succeeded", (string?)result["state"]);
        Assert.Contains("internal.test:5000/demo", f.PullQuery);
        Assert.Contains(native ? "OS=linux&Arch=arm64" : "platform=linux/arm64", f.PullQuery);
        await f.Call("images");
        await Denied(400, () => Configure(f, """{"unknownOption":true}"""));
        var plan = await Configure(f, """
            {"start":true,"command":["run"],"environment":{"MODE":"raw"},"binds":[{"source":"/host","target":"/data"}],
             "ports":[{"host":9000,"container":90,"protocol":"udp","hostIp":"127.0.0.1"}],
             "networks":["custom"],"healthcheck":{"test":["CMD","check"]},"restart":"always",
             "nanoCpus":1000000000,"memoryBytes":134217728,"volumeTargets":{"cache":"/cache"}}
            """);
        await f.Call("confirm", plan);
        foreach (var value in new[] { native ? "\"MODE\":\"raw\"" : "MODE=raw", "/host", "udp", "127.0.0.1", "custom", "check", "always", "cache" })
            Assert.Contains(value, f.Body);
    }
}
