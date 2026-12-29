using System.Text.Json;
using System.Text.Json.Nodes;
using Forehold.Application;
using Forehold.Clusters;
using Xunit;

namespace Forehold.Service.Tests;

public partial class WebKubeTests
{
    sealed class Fixture(string path, string? ns = "forehold", string context = "Forehold-Limited") : IAsyncDisposable
    {
        public readonly Profile Target = Profile.ForTarget(new KubeconfigTarget(), path, context, preferredNamespace: ns);
        KubeGateway? gateway;
        public string? Lease;

        public async Task<JsonObject> Call(string action, JsonObject? request = null)
        {
            gateway ??= new(new ServerProfiles(new([Target])));
            request ??= new();
            request["lease"] = Lease;
            return await gateway.Handle(action, JsonNode.Parse(request.ToJsonString())!.AsObject(), default);
        }

        public async Task<JsonObject> Review()
        {
            var result = await Call("review", new() { ["path"] = Target.LocalPath, ["context"] = Target.Context });
            Lease = (string)result["lease"]!;
            return result;
        }

        public async Task Reject(int status, string action, JsonObject? request = null) =>
            Assert.Equal(status, (await Assert.ThrowsAsync<Failure>(() => Call(action, request))).Status);

        public async ValueTask DisposeAsync()
        {
            if (gateway != null) await gateway.DisposeAsync();
        }
    }

    [Fact]
    public void ImportDeduplicatesEquivalentKubeconfigPaths()
    {
        var path = Path.GetFullPath("config");
        var existing = Profile.ForTarget(new KubeconfigTarget(), Path.Combine(Environment.CurrentDirectory, "sub/../config"), "dev");
        var profiles = new ServerProfiles(new([existing]));
        profiles.Import("./sub//../config", ["dev", "prod", "prod"]);
        profiles.Import(path, ["dev", "prod"]);
        Assert.Equal(2, profiles.All.Count);
        Assert.Equal(existing, profiles.All[0]);
        Assert.Equal("prod", profiles.All[1].Context);
        Assert.Equal(path, profiles.All[1].LocalPath);
    }

    [Fact]
    public async Task DisconnectRequiresLeaseEvenAfterCleanup()
    {
        await using var gateway = new KubeGateway(new ServerProfiles(new([])));
        Task<JsonObject> Disconnect(string? lease) =>
            gateway.Handle("disconnect", new() { ["lease"] = lease }, default);

        foreach (var invalid in new[] { null, "", "short", new string('x', 32), Guid.NewGuid().ToString() })
            Assert.Equal(400, (await Assert.ThrowsAsync<Failure>(() => Disconnect(invalid))).Status);
        var valid = Guid.NewGuid().ToString("N");
        Assert.Empty(await Disconnect(valid));
        await gateway.DisposeAsync();
        Assert.Equal(409, (await Assert.ThrowsAsync<Failure>(() => Disconnect(valid))).Status);
    }

    static JsonObject List(string group, string resource, string scope = "Namespace", string ns = "forehold") =>
        new() { ["group"] = group, ["version"] = "v1", ["resource"] = resource, ["scope"] = scope, ["namespace"] = ns };

    static IEnumerable<Row> Rows(JsonObject result)
    {
        Assert.Equal("Ok", (string?)result["state"]);
        return result["rows"].Deserialize(KubeWire.Rows)!;
    }
}
