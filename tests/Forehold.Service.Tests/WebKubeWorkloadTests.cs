using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Forehold.Service.Tests;

internal sealed class WorkloadEnvtestAttribute : FactAttribute
{
    public WorkloadEnvtestAttribute()
    {
        if (Environment.GetEnvironmentVariable("FOREHOLD_TEST_WORKLOAD") != "isolated-envtest")
            Skip = "Requires a disposable workload control plane.";
    }
}

public partial class WebKubeTests
{
    internal const string Draft = """
        apiVersion: apps/v1
        kind: Deployment
        metadata: {name: browser-example, namespace: forehold}
        spec:
          selector: {matchLabels: {app: browser-example}}
          template:
            metadata: {labels: {app: browser-example}}
            spec:
              containers:
              - {name: web, image: example.invalid/confidential}
        """;

    internal static Profile AdminTarget() => Profile.ForTarget(new KubeconfigTarget(),
        Environment.GetEnvironmentVariable("FOREHOLD_KUBECONFIG")!, Environment.GetEnvironmentVariable("FOREHOLD_ADMIN_CONTEXT")!);

    static async Task EnableWorkloads(Fixture f)
    {
        f.Lease = (string)(await f.Call("review", Current(f)))["lease"]!;
        Assert.Equal("Ok", (string?)(await f.Call("approve"))["state"]);
    }

    internal static JsonObject CreateBody(string draft) =>
        new() { ["action"] = "Create", ["approved"] = true, ["yaml"] = draft };

    internal static JsonObject Confirmation(JsonObject response)
    {
        Assert.Equal("Ok", (string?)response["state"]);
        Assert.True(Guid.TryParseExact((string?)response["review"], "N", out _));
        Assert.Null(response["token"]);
        Assert.InRange((long)response["expires"]!, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds());
        return new() { ["review"] = (string?)response["review"], ["confirmed"] = true,
            ["action"] = (string?)response["action"] };
    }

    [WorkloadEnvtest]
    public Task DisposableWorkloadRejectsDriftTamperingAndReplay() => ExerciseWorkload("workload-preview");

    [WorkloadEnvtest]
    public Task PreparedWorkloadRejectsDriftTamperingAndReplay() => ExerciseWorkload("workload-prepare");

    static async Task ExerciseWorkload(string route)
    {
        var t = AdminTarget();
        await using var f = new Fixture(t.LocalPath, context: t.Context!);
        await using var limited = new Fixture(t.LocalPath);
        await EnableWorkloads(f);
        await EnableWorkloads(limited);
        bool prepare = route == "workload-prepare";
        var name = prepare ? "prepare-example" : "gateway-example";
        var draft = Draft.Replace("browser-example", name);
        async Task<JsonObject> Review(Fixture client, JsonObject request)
        {
            var result = await client.Call(route, request);
            if (prepare && (string?)result["state"] == "Ok")
            {
                Assert.Equal(7, result.Count);
                Assert.Equal(8, result["target"]!.AsObject().Count);
                Assert.Equal(name, (string?)result["target"]!["name"]);
                Assert.Equal((string?)request["action"], (string?)result["action"]);
                Assert.Equal("", (string?)result["before"]);
                Assert.Equal("", (string?)result["after"]);
                Assert.DoesNotContain("confidential", result.ToJsonString());
            }
            return result;
        }
        Task<JsonObject> Create(string input) => Review(f, CreateBody(input));
        async Task<JsonObject> Plan() => Confirmation(await Create(draft));
        async Task<string?> Confirm(JsonObject ticket) => (string?)(await f.Call("workload-confirm", ticket))["state"];
        async Task CheckDenied(JsonObject request)
        {
            var result = await Review(limited, request);
            // Without a dry run, Kubernetes checks write RBAC only at submission.
            if (prepare)
            {
                var ticket = Confirmation(result);
                result = await limited.Call("workload-confirm", ticket);
                Assert.Equal("Expired", (string?)(await limited.Call("workload-confirm", ticket))["state"]);
            }
            Assert.Equal("Denied", (string?)result["state"]);
        }
        await CheckDenied(CreateBody(draft));
        Assert.Equal("Limit", (string?)(await Create(new string('界', 100000)))["state"]);
        var invalid = await Create("private: [");
        Assert.Single(invalid);
        Assert.Equal("Invalid", (string?)invalid["state"]);
        var extra = CreateBody(draft);
        extra["force"] = true;
        await f.Reject(400, route, extra);
        var unapproved = CreateBody(draft);
        unapproved["approved"] = false;
        await f.Reject(403, route, unapproved);
        if (prepare)
        {
            var previous = Confirmation(await f.Call("workload-preview", CreateBody(draft)));
            var prepared = await Plan();
            Assert.Equal("Expired", await Confirm(previous));
            await f.Reject(403, route, new() { ["action"] = "Apply", ["approved"] = true });
            Assert.Equal("Expired", await Confirm(prepared));
        }
        var first = await Plan();
        var next = await Plan();
        Assert.Equal("Expired", await Confirm(first));
        await f.Call("workload-close", new() { ["review"] = (string?)next["review"] });
        Assert.Equal("Expired", await Confirm(next));
        var changed = await Plan();
        changed["action"] = "Delete";
        Assert.Equal("Expired", await Confirm(changed));
        changed["action"] = "Create";
        Assert.Equal("Expired", await Confirm(changed));
        var unconfirmed = await Plan();
        unconfirmed["confirmed"] = false;
        await f.Reject(400, "workload-confirm", unconfirmed);
        unconfirmed["confirmed"] = true;
        Assert.Equal("Expired", await Confirm(unconfirmed));
        var tampered = await Plan();
        tampered["yaml"] = draft;
        await f.Reject(400, "workload-confirm", tampered);
        tampered.Remove("yaml");
        Assert.Equal("Expired", await Confirm(tampered));
        var stale = await Plan();
        await EnableWorkloads(f);
        Assert.Equal("Expired", await Confirm(stale));
        var create = await Plan();
        Assert.Equal("Submitted", await Confirm(create));
        Assert.Equal("Expired", await Confirm(create));
        async Task<JsonObject> Selection(Fixture client)
        {
            var row = Rows(await client.Call("list", List("apps", "deployments"))).Single(x => x.Name == name);
            return new() { ["namespace"] = row.Namespace, ["name"] = row.Name, ["group"] = "apps", ["version"] = "v1",
                ["resource"] = "deployments", ["kind"] = "Deployment", ["approved"] = true, ["action"] = "Delete",
                ["uid"] = row.Uid, ["revision"] = row.Revision };
        }
        await CheckDenied(await Selection(limited));
        var target = await Selection(f);
        var forged = target.DeepClone().AsObject();
        forged["uid"] = "forged";
        Assert.Equal("Expired", (string?)(await Review(f, forged))["state"]);
        var delete = Confirmation(await Review(f, target));
        await using var editor = new Fixture(t.LocalPath, context: t.Context!);
        await EnableWorkloads(editor);
        var apply = await Selection(editor);
        apply["action"] = "Apply";
        apply["yaml"] = draft.Replace("namespace: forehold", "namespace: forehold, labels: {source: review}");
        apply["document"] = "forged";
        Assert.Equal("Expired", (string?)(await editor.Call("workload-preview", apply))["state"]);
        var opened = await editor.Call("read-yaml", apply);
        Assert.True((bool)opened["editable"]!);
        apply["document"] = (string)opened["document"]!;
        await editor.Reject(403, "workload-prepare", apply);
        var preview = await editor.Call("workload-preview", apply);
        Assert.Contains("source: review", (string?)preview["after"]);
        var result = await editor.Call("workload-confirm", Confirmation(preview));
        Assert.Equal("Submitted", (string?)result["state"]);
        Assert.Null(result["after"]);
        // The preflight read detects revision drift before a DELETE reaches the server.
        Assert.Equal("Changed", await Confirm(delete));
        Assert.Equal("Expired", await Confirm(delete));
        Assert.Equal("Submitted", await Confirm(Confirmation(await Review(f, await Selection(f)))));
    }
}

public sealed partial class WebAuthTests
{
    [WorkloadEnvtest]
    public async Task WorkloadWatchAndCanceledResponseRetireReviewsInTabOrder()
    {
        var target = WebKubeTests.AdminTarget();
        var config = new ServiceConfig([target]);
        await Start(tls: true, config: config);
        var dispatched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var drain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Services.GetRequiredService<WebGateways>().SetStreaming("kube",
            issuer => new KubeGateway(new(config), issuer), async (gateway, action, request, ct) =>
            {
                var result = await gateway.Handle(action, request, ct);
                if (action == "workload-confirm" && (string?)result["state"] == "Submitted")
                {
                    dispatched.SetResult();
                    await drain.Task.WaitAsync(Bound);
                }
                return result;
            });
        var cookie = await SignIn();
        var other = Guid.NewGuid();
        var leases = new Dictionary<Guid, string>();
        async Task<JsonObject> Call(Guid page, string route, JsonObject body)
        {
            if (leases.TryGetValue(page, out var lease)) body["lease"] = lease;
            using var response = await Post("/workspace/kube/" + route, 200, cookie, body.ToJsonString(), page);
            return JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
        }
        foreach (var page in new[] { tab, other })
        {
            var session = await Call(page, "review", new()
            {
                ["path"] = target.LocalPath, ["context"] = target.Context,
                ["scale"] = false, ["forward"] = false, ["createWorkload"] = true, ["workloadNamespace"] = "forehold"
            });
            leases[page] = (string)session["lease"]!;
            Assert.Equal("Ok", (string?)(await Call(page, "approve", new()))["state"]);
        }
        var malformed = WebKubeTests.CreateBody("private-marker");
        malformed["lease"] = leases[tab];
        using (var response = await Post("/workspace/kube/workload-preview", 200, cookie,
            malformed.ToJsonString().Replace("private-marker", @"private-\ud800"), tab))
        {
            var result = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
            Assert.Single(result);
            Assert.Equal("Invalid", (string?)result["state"]);
        }
        var query = new JsonObject { ["group"] = "apps", ["version"] = "v1", ["resource"] = "deployments",
            ["scope"] = "Namespace", ["namespace"] = "forehold" };
        var watch = (string)(await Call(tab, "list", query))["watchId"]!;
        query["watchId"] = watch;
        query["cursor"] = "";
        var subscription = await Call(tab, "subscribe", query);
        using var socket = await Connect(cookie);
        await using var live = await Desktop.WebStream.AttachFixture(socket, subscription["grant"]!.AsObject(), tab);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        async Task<Clusters.WatchBatch> Next() =>
            (await Desktop.Cluster.WatchWire.ReadAsync(live, watch, deadline.Token))!;
        var pendingChange = Next();
        var draft = WebKubeTests.Draft.Replace("browser-example", "watch-example");
        var watching = WebKubeTests.Confirmation(await Call(tab, "workload-preview", WebKubeTests.CreateBody(draft)));
        var active = WebKubeTests.Confirmation(await Call(other, "workload-prepare", WebKubeTests.CreateBody(draft)));
        active["lease"] = leases[other];
        const string confirm = "kube/workload-confirm";
        await Post("/workspace/" + confirm, 409, cookie, active.ToJsonString(), tab);
        await Post("/workspace/" + confirm, 409, await SignIn(), active.ToJsonString(), other);
        var context = new DefaultHttpContext();
        context.Request.Headers.Cookie = cookie;
        var family = app.Services.GetRequiredService<WebTickets>().Authenticate(context, false);
        using var cancel = new CancellationTokenSource();
        var submit = Host.Handle(family, other, confirm, active, cancel.Token);
        await dispatched.Task.WaitAsync(Bound);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => submit);
        var replay = Host.Handle(family, other, confirm, active, default);
        Assert.False(replay.IsCompleted);
        drain.SetResult();
        using var rejected = await replay.WaitAsync(Bound);
        Assert.Equal("Expired", (string?)JsonNode.Parse(rejected)!["state"]);
        for (var batch = await pendingChange; ; batch = await Next())
        {
            Assert.Equal(Clusters.State.Ok, batch.State);
            if (batch.Changes.Any(c => c.Row.Name == "watch-example")) break;
        }
        Assert.Equal("Expired", (string?)(await Call(tab, "workload-confirm", watching))["state"]);
    }
}
