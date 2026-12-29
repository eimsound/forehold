using System.Text.Json.Nodes;
using Forehold.Runtime;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Forehold.Service.Tests;

public partial class WebEngineTests
{
    static readonly string Id = new('a', 64), Image = "sha256:" + new string('b', 64);
    const string Key = "arbitrary profile";

    internal sealed class Fixture : IAsyncDisposable
    {
        readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("web-engine-");
        readonly WebApplication app;
        public readonly ServiceConfig Config;
        public readonly EngineGateway Gateway;
        public string Path => directory.FullName + "/fixture.sock";
        public string Identity = "fixture", Name = "demo", State = "exited", Started = "time1", Labels = "{}";
        public int Lists, Calls, Writes, Connections;
        public string? PullQuery, Body, Session, ContainerBody, InspectBody, ImageBody, Removed;

        public Fixture(bool podman = false, TimeProvider? clock = null)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(o => o.ListenUnixSocket(Path));
            app = builder.Build();
            app.Run(Respond);
            Config = new([Profile.ForTarget(new SocketTarget(podman ? SocketKind.Podman : SocketKind.Docker), Path)]);
            Gateway = new(new(Config), clock);
        }

        public Task Start() => app.StartAsync();

        public async Task<JsonObject> Open()
        {
            var result = await Gateway.Handle("open", new() { ["kind"] = ServerProfiles.Kind(Config.Profiles![0]), ["path"] = Path }, default);
            Session = result["session"]!.ToString();
            return result;
        }

        public Task<JsonObject> Call(string action, JsonObject? request = null)
        {
            request ??= new();
            request["session"] = Session;
            return Gateway.Handle(action, request, default);
        }

        public async Task<JsonObject> Preview(string operation, string name = "demo")
        {
            var pin = await Call("review", new() { ["operation"] = operation, ["id"] = operation is "create" or "remove-image" ? Image : Id });
            Assert.Equal(RuntimeClient.SocketFingerprint(Path), pin["fingerprint"]!.ToString());
            var review = pin["review"]!.ToString();
            var preview = await Call("preview", new() { ["review"] = review, ["name"] = name, ["tag"] = "v1" });
            Assert.NotEmpty(preview["preview"]!.ToString());
            return new() { ["review"] = review, ["confirmation"] = preview["confirmation"]!.ToString() };
        }

        async Task Respond(HttpContext http)
        {
            Calls++;
            var path = http.Request.Path.Value!;
            if (path == "/_ping") Connections++;
            string body;
            if (http.Request.Method is "POST" or "DELETE")
            {
                Writes++;
                if (http.Request.Method == "DELETE" && path.Contains("/images/"))
                {
                    Removed = path + http.Request.QueryString;
                    ImageBody = "[]";
                    await http.Response.WriteAsync("[]");
                }
                else if (path.EndsWith("/containers/create"))
                {
                    Body = await new StreamReader(http.Request.Body).ReadToEndAsync();
                    State = "created";
                    http.Response.StatusCode = 201;
                    await http.Response.WriteAsync($$"""{"Id":"{{Id}}"}""");
                }
                else if (path.EndsWith("/images/pull") || http.Request.Query["tag"].ToString().StartsWith("sha256:"))
                {
                    PullQuery = Uri.UnescapeDataString(http.Request.QueryString.Value!);
                    var reference = http.Request.Query["fromImage"] + "@" + http.Request.Query["tag"];
                    await http.Response.WriteAsync(path.EndsWith("/images/pull") ? $$"""{"id":"{{Image}}"}"""
                        : $$"""{"status":"Status: Downloaded newer image for {{reference}}"}""");
                }
                else if (path.EndsWith("/images/create"))
                    await http.Response.WriteAsync("""{"status":"Status: Image is up to date for demo:v1"}""");
                else
                {
                    http.Response.StatusCode = 204;
                    State = http.Request.Method == "DELETE" ? "" : path.EndsWith("/stop") ? "exited" : "running";
                }
                return;
            }

            body = path.Replace("/v1.47/", "/").Replace("/v5.0.0/libpod/", "/") switch
            {
                "/_ping" => "",
                "/version" => """{"ApiVersion":"1.47"}""",
                "/info" when path.Contains("libpod") => """
                    {"version":{"APIVersion":"5.4.2"},"host":{"hostname":"host","security":{"rootless":true}},"store":{"graphRoot":"/private/root"}}
                    """,
                "/info" => $$"""{"ID":"{{Identity}}"}""",
                "/containers/json" => ContainerBody ?? Containers(),
                "/images/json" => ImageBody ?? $$"""[{"Id":"{{Image}}","RepoTags":["demo:v1","one:two"],"Size":123}]""",
                "/volumes" => """{"Volumes":[{"Name":"data","Driver":"local","Mountpoint":"hidden","Labels":{"hidden":"hidden","com.docker.compose.project":"shop"}}]}""",
                "/networks" => """[{"Id":"net","Name":"bridge","Labels":{"hidden":"hidden","com.docker.compose.project":"shop"}}]""",
                "/pods/json" => $$"""[{"Id":"{{Id}}","Name":"pod","Status":"Running"}]""",
                var p when p == $"/containers/{Id}/json" => InspectBody ?? $$$"""
                    {"Id":"{{{Id}}}","Config":{"Tty":true,"Env":["KEY=hidden"]},"State":{"StartedAt":"{{{Started}}}","Status":"{{{State}}}"},
                     "Mounts":[{"Type":"bind","Source":"/hidden","Destination":"/target","RW":true}]}
                    """,
                var p when p == $"/containers/{Id}/stats" => """{"memory_stats":{"usage":123}}""",
                var p when p == $"/containers/{Id}/logs" =>
                    "normal\npassword=private-value\n-----BEGIN PRIVATE KEY-----\nprivate-value\n-----END PRIVATE KEY-----\n" + new string('a', 70000),
                _ => throw new InvalidOperationException()
            };
            if (body.Length > 0) await http.Response.WriteAsync(body);
        }

        string Containers()
        {
            Lists++;
            return State == "" ? "[]" : $$"""
                [{"Id":"{{Id}}","Names":["{{Name}}"],"State":"{{State}}","Labels":{{Labels}},"IsInfra":false,
                  "Ports":[{"IP":"127.0.0.1","PublicPort":9010,"PrivatePort":90,"Type":"tcp"}]}]
                """;
        }

        public async ValueTask DisposeAsync()
        {
            await Gateway.DisposeAsync();
            await app.StopAsync();
            await app.DisposeAsync();
            directory.Delete(true);
        }
    }

    static async Task Denied(int status, Func<Task> call) =>
        Assert.Equal(status, (await Assert.ThrowsAsync<Failure>(call)).Status);

    [Fact]
    public async Task CurrentGenerationAndLimits()
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var f = new Fixture();
        await f.Start();
        var capabilities = await f.Open();
        Assert.True((bool)capabilities["createOptions"]!);
        Assert.Contains("DeleteForce", capabilities.ToString());
        var old = f.Session;
        await f.Open();
        await Denied(409, () => f.Gateway.Handle("close", new() { ["session"] = old }, default));
        await f.Call("containers");
        f.Name = new string('n', 8193);
        await Denied(413, () => f.Call("containers"));
        await f.Call("close");
        await Denied(409, () => f.Call("containers"));
    }

    [Theory]
    [InlineData("created", "delete-exited")]
    [InlineData("running", "delete-force")]
    public async Task DeleteLabeledContainer(string state, string action)
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var f = new Fixture { State = state, Labels = """{"com.docker.compose.project":"demo","com.docker.compose.service":"web"}""" };
        await f.Start();
        await f.Open();
        await f.Call("containers");
        var pending = await f.Preview(action);
        Assert.Equal("Succeeded", (string?)(await f.Call("confirm", pending))["state"]);
    }

    [Fact]
    public async Task RestartBetweenPreviewAndConfirmationInvalidatesWrite()
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var fixture = new Fixture { State = "running" };
        await fixture.Start();
        await fixture.Open();
        await fixture.Call("containers");
        var pending = await fixture.Preview("stop");
        fixture.Started = "time2";
        await Denied(409, () => fixture.Call("confirm", pending));
        Assert.Equal(0, fixture.Writes);
    }

    [Fact]
    public async Task ProjectionAndExecutionChecks()
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var f = new Fixture();
        await f.Start();
        f.Labels = """{"com.docker.compose.project":"project","com.docker.compose.service":"web","other":"hidden"}""";
        await f.Open();
        await Denied(409, () => f.Call("overview", new() { ["id"] = Id }));
        var items = await f.Call("containers");
        Assert.Contains("project", items.ToString());
        Assert.Contains("9010", items.ToString());
        Assert.Contains("hidden", items.ToString());
        Assert.Contains("one:two", (await f.Call("images")).ToString());
        Assert.Contains("hidden", (await f.Call("volumes")).ToString());
        Assert.Contains("hidden", (await f.Call("networks")).ToString());
        var overview = await f.Call("overview", new() { ["id"] = Id });
        Assert.Contains("KEY", overview.ToString());
        Assert.Contains("hidden", overview.ToString());
        JsonObject Attempt() => new() { ["attempt"] = Id + "/time1" };
        Assert.Contains("123", (await f.Call("metrics", Attempt())).ToString());
        var logs = (await f.Call("logs", Attempt())).ToString();
        Assert.Contains("password=private-value", logs);
        Assert.Contains("normal", logs);
        f.Started = "time2";
        await Denied(409, () => f.Call("metrics", Attempt()));
        Assert.Equal(1, f.Lists);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LifecycleIsSingleUse(bool podman)
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var f = new Fixture(podman);
        await f.Start();
        var opened = await f.Open();
        if (podman)
        {
            Assert.Contains("Create", opened.ToString());
            Assert.Contains("Running", (await f.Call("pods")).ToString());
            Assert.Contains("private", (await f.Call("identity")).ToString());
        }
        foreach (var operation in new[] { "start", "restart", "stop", "delete-exited" })
        {
            await f.Call("containers");
            var request = await f.Preview(operation);
            var wrong = request.DeepClone().AsObject();
            wrong["confirmation"] = "wrong";
            await Denied(409, () => f.Call("confirm", wrong));
            Assert.Equal("Succeeded", (await f.Call("confirm", request))["state"]!.ToString());
            await Denied(409, () => f.Call("confirm", request));
        }
        Assert.Equal(4, f.Writes);
    }

    [Theory]
    [InlineData("expired", 409)]
    [InlineData("replaced", 409)]
    public async Task LifecycleRefusalConsumesConfirmationBeforeDispatch(string change, int status)
    {
        if (!OperatingSystem.IsLinux()) return;
        var clock = new ReviewClock();
        await using var f = new Fixture(clock: clock);
        await f.Start();
        await f.Open();
        await f.Call("containers");
        var pending = await f.Preview("start");
        Assert.Equal(3, f.Lists); // Inventory, writer revalidation and runtime preview.
        var calls = f.Calls;
        switch (change)
        {
            case "expired": clock.Now = DateTimeOffset.UtcNow.AddMinutes(2); break;
            case "replaced":
                f.ContainerBody = $$$"""[{"Id":"{{{new string('c', 64)}}}","Names":["demo"],"State":"exited","Labels":{}}]""";
                break;
        }
        await Denied(status, () => f.Call("confirm", pending));
        await Denied(409, () => f.Call("confirm", pending));
        Assert.Equal(calls + (change == "replaced" ? 2 : 0), f.Calls);
        Assert.Equal(0, f.Writes);
    }

    [Fact]
    public async Task ConfirmationRechecksBeforeDispatch()
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var f = new Fixture();
        await f.Start();
        await f.Open();
        await f.Call("containers");
        var first = await f.Preview("start");
        var next = await f.Preview("start");
        await Denied(409, () => f.Call("confirm", first));
        f.Name = "renamed";
        await Denied(409, () => f.Call("confirm", next));
        f.Name = "demo";
        var changed = await f.Preview("start");
        f.Identity = "replacement";
        await Denied(403, () => f.Call("confirm", changed));
        f.Identity = "fixture";
        await Denied(409, () => f.Call("confirm", changed));
        Assert.Equal(0, f.Writes);
    }

    [Fact]
    public async Task CreateRefusalsPrecedeDispatch()
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var f = new Fixture();
        await f.Start();
        await f.Open();
        await f.Call("images");
        var create = await f.Preview("create");
        await Denied(400, () => f.Call("confirm", new() { ["review"] = create["review"]!.ToString() }));
        await Denied(409, () => f.Call("confirm", new() { ["review"] = create["review"]!.ToString(), ["confirmation"] = "wrong" }));
        Assert.Equal(0, f.Writes);
    }

    [Fact]
    public async Task SocketReplacementInvalidatesConfirmation()
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var f = new Fixture();
        await f.Start();
        await f.Open();
        await f.Call("containers");
        var pending = await f.Preview("start");
        // A different socket with the same logical engine ID must not be accepted.
        await using var replacement = new Fixture();
        await replacement.Start();
        File.Move(f.Path, f.Path + ".old");
        File.CreateSymbolicLink(f.Path, replacement.Path);
        await Denied(403, () => f.Call("confirm", pending));
        Assert.Equal(0, replacement.Calls);
        Assert.Equal(0, f.Writes);
    }

    [Fact]
    public async Task DiscardAndWorkspaceIsolation()
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var f = new Fixture();
        await f.Start();
        await f.Open();
        await f.Call("containers");
        var pending = await f.Preview("start");
        await using var other = new EngineGateway(new(f.Config));
        var opened = await other.Handle("open", new() { ["path"] = f.Path, ["kind"] = "docker" }, default);
        pending["session"] = opened["session"]!.ToString();
        await Denied(409, () => other.Handle("confirm", pending, default));
        await f.Call("discard", pending);
        await Denied(409, () => f.Call("confirm", pending));
        Assert.Equal(0, f.Writes);
    }

    [Fact]
    public async Task CreateUsesOnlySelectedImageAndPullSupportsPrivateRegistry()
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var f = new Fixture();
        await f.Start();
        await f.Open();
        await Denied(409, () => f.Preview("create"));
        await f.Call("images");
        await f.Preview("pull", "internal.test:5000/image");
        await f.Preview("pull", "localhost/image");
        var pull = await f.Preview("pull");
        Assert.Equal("Succeeded", (await f.Call("confirm", pull))["state"]!.ToString());
        var create = await f.Preview("create");
        create["command"] = "ignored";
        Assert.Equal("Succeeded", (await f.Call("confirm", create))["state"]!.ToString());
        Assert.Contains(Image, f.Body);
        Assert.DoesNotContain("ignored", f.Body);
        Assert.Equal(2, f.Writes);
    }
}
