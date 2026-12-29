using System.Text.Json.Nodes;
using Forehold.Clusters;
using Forehold.Connections;
using Forehold.Hosting;
using Forehold.Service;
using Forehold.Service.Tests;
using Xunit;

namespace Forehold.Desktop.Cluster;

// Non-UI host for the linked Web cluster adapter.
internal static class WebApi
{
    public static CancellationToken PageLifetime => Desktop.WebApi.PageLifetime;
    public static Uri? LiveServer => null;
    public static Task<JsonObject> Post(string route, JsonObject request, CancellationToken token) =>
        Desktop.WebApi.Post(Guid.Empty, route, request, token);
}

[Collection(nameof(WebNodeBrowserTests))]
public class WebKubeBrowserTests : IDisposable
{
    public void Dispose()
    {
        Desktop.WebApi.Handler = null!;
        Desktop.WebApi.Registered.Clear();
    }

    [Fact]
    public async Task ReviewSelectsSavedProfileWhenTwoShareAContext()
    {
        var file = Path.GetTempFileName();
        try
        {
            await using var api = new WebAuthTests.PodApi();
            var first = await api.Start(file);
            var second = Profile.ForTarget(new KubeconfigTarget(), file, first.Context, preferredNamespace: "other");
            var profiles = new ServerProfiles(new([first, second]));
            await using var gateway = new KubeGateway(profiles);
            await using var workspace = new ClusterWorkspace(new());
            Desktop.WebApi.Handler = (_, route, body, token) =>
            {
                if (route == "kube/review") Assert.Equal(second, profiles.Resolve(body, "cluster"));
                return gateway.Handle(route["kube/".Length..], body, token);
            };
            var alias = Path.Combine(Path.GetDirectoryName(file)!, "sub", "..", Path.GetFileName(file));
            var preview = await workspace.PreviewAsync(alias);
            Assert.Equal(file, preview.File);
            var review = await workspace.ReviewAsync(second, preview.Fingerprint);
            Assert.Equal(second.Id, review.Lease.ProfileId);
            var query = new JsonObject { ["path"] = file, ["context"] = first.Context, ["key"] = "" };
            Assert.Equal(409, Assert.Throws<Failure>(() => profiles.Resolve(query, "cluster")).Status);
            Assert.Equal(first, new ServerProfiles(new([first])).Resolve(query, "cluster"));
            Assert.Equal(0, api.Requests);
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task WebAdapterUsesPortableBrowserAndRequiresServerApproval()
    {
        var client = typeof(ClusterBrowser).Assembly;
        Assert.Equal("Forehold.Client", client.GetName().Name);
        Assert.Same(client, typeof(ResourceItem).Assembly);
        Assert.Same(client, typeof(ResourceView).Assembly);
        Assert.Same(client, typeof(ClusterGrants).Assembly);
        Assert.Same(client, typeof(ClusterReview).Assembly);
        Assert.NotSame(client, typeof(ClusterWorkspace).Assembly);
        Assert.Same(typeof(ClusterWorkspace).Assembly, typeof(SessionIO).Assembly);
        foreach (var contract in new[] { typeof(IClusterIO), typeof(IManifestIO), typeof(IWorkloadIO),
            typeof(IPodStreamIO), typeof(IResourceWatch) })
        {
            Assert.Same(client, contract.Assembly);
            Assert.Contains(contract, typeof(SessionIO).GetInterfaces());
        }

        var profile = Profile.ForTarget(new KubeconfigTarget(), "/fixture", "lab");
        var state = State.Denied;
        Desktop.WebApi.Handler = (_, route, body, _) =>
        {
            if (route != "kube/review") Assert.Equal("remote", (string?)body["lease"]);
            return Task.FromResult<JsonObject>(route switch
            {
                "kube/review" => new()
                {
                    ["lease"] = "remote", ["fingerprint"] = "pin",
                    ["logs"] = false, ["canScale"] = true, ["canForward"] = false,
                    ["identity"] = new JsonObject
                    {
                        ["context"] = "lab", ["cluster"] = "demo", ["user"] = "reader",
                        ["namespace"] = "demo", ["server"] = "server", ["embeddedCa"] = true, ["supported"] = true
                    }
                },
                "kube/approve" => new() { ["state"] = state.ToString() },
                "kube/list" => new() { ["state"] = "Unauthorized" },
                "kube/disconnect" => new(),
                _ => throw new InvalidOperationException(route)
            });
        };

        await using var workspace = new ClusterWorkspace(new());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => workspace.ReviewAsync(profile, "wrong-pin"));
        var denied = await (await workspace.ReviewAsync(profile)).ApproveAsync();
        Assert.Equal(State.Denied, denied.State);
        Assert.Null(denied.Browser);
        state = State.Ok;
        var review = await workspace.ReviewAsync(profile);
        Assert.True(review.CanScale);
        var browser = Assert.IsType<ClusterBrowser>((await review.ApproveAsync()).Browser);
        Assert.Same(review.Lease, browser.Lease);
        Assert.True(browser.Direct);
        Assert.True(browser.CanReadLogs);
        var view = browser.Select(ResourceType.Pods, "demo");
        Assert.Equal(State.Unauthorized, (await view.RowsAsync()).State);
        Assert.True(browser.RequiresApproval);
        Assert.Throws<UnauthorizedAccessException>(() => browser.Select(ResourceType.Pods, "demo"));
    }

    [Fact]
    public async Task ForwardLinkUsesTheAuthenticatedWorkspaceTab()
    {
        using var selection = new Session();
        var profile = Profile.ForTarget(new KubeconfigTarget(), "/fixture", "lab");
        var lease = selection.Activate(profile, "server", "lab", "pin", false);
        var io = new SessionIO(lease, "remote", new(), selection);
        var pod = new Reference { Namespace = "ns", Kind = "Pod", Name = "web", Uid = "uid" };
        var expected = $"/workspace/forward/{io.Channel.Tab:D}/handle/";
        Desktop.WebApi.Handler = (tab, route, body, _) =>
        {
            Assert.Equal(io.Channel.Tab, tab);
            if (route == "kube/resolve")
            {
                var target = new JsonObject { ["kind"] = "Pod", ["namespace"] = "ns", ["name"] = "web", ["uid"] = "uid" };
                return Task.FromResult(new JsonObject { ["state"] = "Ok", ["review"] = "r",
                    ["choices"] = new JsonArray(new JsonObject { ["source"] = target, ["pod"] = target.DeepClone(),
                        ["port"] = 80u, ["remote"] = 80u }) });
            }
            Assert.Equal("kube/start", route);
            Assert.True((bool)body["serverLoopback"]!);
            return Task.FromResult(new JsonObject { ["state"] = "Ok", ["port"] = 30001u, ["handle"] = "handle", ["url"] = expected });
        };
        var target = Assert.Single((await io.ResolveAsync(pod, 80)).Choices);
        var reply = await io.StartAsync(target, 0);
        Assert.Equal(expected, io.ForwardUrl(reply.Token));
    }

    [Fact]
    public async Task DirectBrowserOperationsReachServerRoutes()
    {
        using var selection = new Session();
        var profile = Profile.ForTarget(new KubeconfigTarget(), "/fixture", "lab");
        var lease = selection.Activate(profile, "server", "lab", "pin", false);
        IClusterIO io = new SessionIO(lease, "remote", new(), selection);
        var pod = new Reference { Kind = "Pod", Namespace = "ns", Name = "example", Uid = "uid" };
        Desktop.WebApi.Handler = (_, route, body, _) =>
        {
            Assert.Equal("remote", (string?)body["lease"]);
            var reply = new JsonObject { ["state"] = "Submitted" };
            switch (route)
            {
                case "kube/evict":
                    Assert.Equal("uid", (string?)body["uid"]);
                    Assert.True((bool)body["approved"]!);
                    break;
                case "kube/rollout":
                    Assert.Equal("Pause", (string?)body["action"]);
                    break;
                case "kube/aggregate-logs":
                    Assert.Equal("app=web", (string?)body["selector"]);
                    reply["state"] = "Ok";
                    reply["logs"] = JsonNode.Parse("""
                        [{"state":"Ok","pod":{"kind":"Pod","namespace":"ns","name":"example","uid":"uid"},
                          "text":"password=raw","diagnostic":"note"}]
                        """);
                    break;
                case "kube/related":
                    Assert.Equal("uid", (string?)body["parent"]!["uid"]);
                    reply["state"] = "Ok";
                    reply["rows"] = new JsonArray();
                    break;
                default: throw new InvalidOperationException(route);
            }
            return Task.FromResult(reply);
        };
        Assert.Equal(State.Ok, (await io.RelatedAsync(new() { Resource = "events" }, pod)).State);
        Assert.Equal(State.Submitted, (await io.EvictPodAsync(pod)).State);
        Assert.Equal(State.Submitted, (await io.RolloutAsync(new(), Rollout.Pause, null)).State);
        var logs = Assert.Single(await io.AggregateLogsAsync("ns", "main", new(), "app=web", ""));
        Assert.Equal(pod, logs.Pod);
        Assert.Equal("password=raw", System.Text.Encoding.UTF8.GetString(logs.Result.Log.Span));
        Assert.Equal("note", logs.Result.Diagnostic);
    }

    [Fact]
    public async Task WorkloadPrepareRejectsLegacyAndMalformedRepliesAndConfirmsOnlyOnce()
    {
        using var selection = new Session();
        var profile = Profile.ForTarget(new KubeconfigTarget(), "/fixture", "lab");
        var lease = selection.Activate(profile, "server", "lab", "pin", false);
        var remote = Guid.NewGuid().ToString("N");
        var io = new SessionIO(lease, remote, new(), selection);
        var target = new ManifestTarget { Group = "apps", Version = "v1", Resource = "deployments",
            Kind = "Deployment", Namespace = "forehold", Name = "browser-example", Uid = "uid", Revision = "1" };
        var calls = new List<(string Route, JsonObject Body)>();
        JsonObject? reply = null;
        Desktop.WebApi.Handler = (_, route, body, _) =>
        {
            calls.Add((route, body));
            if (route == "kube/workload-close") return Task.FromResult(new JsonObject());
            if (route == "kube/workload-confirm") throw new IOException();
            return Task.FromResult(reply ?? throw new HttpRequestException(null, null, System.Net.HttpStatusCode.NotFound));
        };
        Task<(State State, WorkloadDiff? Diff)> Create() =>
            io.PrepareWorkloadAsync(WorkloadAction.Create, null, WebKubeTests.Draft);
        Assert.Equal(State.Invalid, (await io.PrepareWorkloadAsync(WorkloadAction.Apply, target, "draft")).State);
        Assert.Equal(State.Invalid, (await io.PrepareWorkloadAsync(WorkloadAction.Delete, target, "draft")).State);
        Assert.Empty(calls);
        Assert.Equal(State.Unsupported, (await Create()).State);
        var legacy = Assert.Single(calls);
        Assert.Equal("kube/workload-prepare", legacy.Route);
        var expected = WebKubeTests.CreateBody(WebKubeTests.Draft);
        expected["lease"] = remote;
        Assert.True(JsonNode.DeepEquals(expected, legacy.Body));
        var id = Guid.NewGuid().ToString("N");
        var identity = new JsonObject { ["group"] = "apps", ["version"] = "v1", ["resource"] = "deployments",
            ["kind"] = "Deployment", ["namespace"] = "forehold", ["name"] = "browser-example",
            ["uid"] = "", ["revision"] = "" };
        reply = new() { ["state"] = "Ok", ["action"] = "Create", ["review"] = id, ["target"] = identity,
            ["expires"] = DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds(), ["before"] = "", ["after"] = "" };
        foreach (var field in new[] { "before", "after" })
        {
            foreach (var invalid in new[] { null, "private" })
            {
                reply[field] = invalid;
                Assert.Equal(State.Invalid, (await Create()).State);
                Assert.Equal("kube/workload-close", calls.Last().Route);
            }
            reply[field] = "";
        }
        var create = Assert.IsType<WorkloadDiff>((await Create()).Diff);
        Assert.Empty(create.Before);
        Assert.Empty(create.After);
        create.Discard();
        Assert.Equal(State.Expired, (await create.ConfirmAsync()).State);
        reply["action"] = "Delete";
        identity["uid"] = target.Uid;
        identity["revision"] = target.Revision;
        var delete = Assert.IsType<WorkloadDiff>((await io.PrepareWorkloadAsync(WorkloadAction.Delete, target, "")).Diff);
        Assert.Equal(target, delete.Target);
        Assert.Equal("kube/workload-prepare", calls.Last().Route);
        Assert.Equal(11, calls.Last().Body.Count);
        Assert.False(calls.Last().Body.ContainsKey("yaml"));
        Assert.DoesNotContain(calls, c => c.Route is "kube/workload-preview" or "kube/workload-confirm");
        Assert.Equal(State.Uncertain, (await delete.ConfirmAsync()).State);
        Assert.Equal(State.Expired, (await delete.ConfirmAsync()).State);
        var confirm = Assert.Single(calls, c => c.Route == "kube/workload-confirm").Body;
        Assert.True(JsonNode.DeepEquals(new JsonObject { ["lease"] = remote, ["review"] = id,
            ["action"] = "Delete", ["confirmed"] = true }, confirm));
    }

    [WorkloadEnvtest]
    public async Task WorkloadBrowserUsesServerDiffAndNeverRetriesLostConfirmation()
    {
        var target = WebKubeTests.AdminTarget();
        var registry = new TaskRegistry();
        await using var gateway = new KubeGateway(new ServerProfiles(new([target])));
        await using var workspace = new ClusterWorkspace(registry);
        int confirmations = 0, closed = 0;
        bool lose = false;
        Desktop.WebApi.Handler = async (tab, route, request, ct) =>
        {
            Assert.Equal(WebChannel.For(registry).Tab, tab);
            var result = await gateway.Handle(route["kube/".Length..], JsonNode.Parse(request.ToJsonString())!.AsObject(), ct);
            if (route == "kube/workload-close") closed++;
            if (route == "kube/workload-confirm")
            {
                confirmations++;
                Assert.Equal(4, request.Count);
                Assert.Null(request["yaml"]);
                if (lose)
                {
                    var task = registry.Snapshot().Single(t => t.Target == route && t.State == Outcome.Running);
                    registry.Cancel(task.Id);
                    await Task.Delay(Timeout.Infinite, ct);
                }
            }
            return JsonNode.Parse(result.ToJsonString())!.AsObject();
        };

        var review = await workspace.ReviewAsync(target);
        Assert.True(review.CanCreateWorkload && review.CanApplyWorkload && review.CanDeleteWorkload);
        Assert.True(review.CanUpdateYaml);
        Assert.False(review.Lease.ReadOnly);
        var browser = (await review.ApproveAsync()).Browser!;
        var view = browser.Select(ResourceType.Deployments, "forehold");
        Assert.True(browser.Granted(WorkloadAction.Create, "other"));
        var draft = WebKubeTests.Draft;
        async Task<WorkloadDiff> Preview(WorkloadAction action, string yaml, ResourceItem? row = null,
            ManifestDocument? doc = null)
        {
            var result = await browser.PreviewWorkloadAsync(view, action, row, doc, yaml);
            Assert.Equal(State.Ok, result.State);
            return Assert.IsType<WorkloadDiff>(result.Diff);
        }
        Assert.Equal(State.Invalid, (await browser.PreviewWorkloadAsync(view, WorkloadAction.Create, null, null,
            "private: \ud800")).State);
        var abandoned = await Preview(WorkloadAction.Create, draft);
        browser.DiscardWorkload(view, abandoned);
        Assert.Equal(1, closed);
        Assert.Equal(State.Expired, (await abandoned.ConfirmAsync()).State);
        var retired = await Preview(WorkloadAction.Create, draft);
        view.ClearDetail();
        Assert.Equal(2, closed);
        Assert.Equal(State.Expired, (await retired.ConfirmAsync()).State);
        var create = await Preview(WorkloadAction.Create, draft);
        Assert.Empty(create.Before);
        Assert.Contains("confidential", create.After);
        var saved = await browser.ConfirmWorkloadAsync(view, create);
        Assert.Equal(State.Submitted, saved.State);
        Assert.Equal(State.Expired, (await create.ConfirmAsync()).State);
        async Task<ResourceItem> Current() => (await view.RowsAsync(true)).Value!.Items.Single(x => x.Name == create.Target.Name);
        var row = await Current();
        Assert.Equal(saved.Target, ClusterBrowser.TargetFor(row));
        var document = (await browser.OpenManifestAsync(row)).Document!;
        Assert.True(document.Editable);
        var apply = await Preview(WorkloadAction.Apply,
            draft.Replace("namespace: forehold", "namespace: forehold, labels: {source: browser}"), row, document);
        Assert.DoesNotContain("source: browser", apply.Before);
        Assert.Contains("source: browser", apply.After);
        Assert.Equal(State.Submitted, (await browser.ConfirmWorkloadAsync(view, apply)).State);
        browser.CloseManifest(document);
        var delete = await Preview(WorkloadAction.Delete, "", await Current());
        Assert.Empty(delete.After);
        lose = true;
        Assert.Equal(State.Uncertain, (await browser.ConfirmWorkloadAsync(view, delete)).State);
        Assert.Equal(State.Expired, (await delete.ConfirmAsync()).State);
        Assert.Equal(3, confirmations);
        Assert.Contains(registry.Snapshot(), x => x.State == Outcome.Unknown && x.Target == "kube/workload-confirm");
        Assert.DoesNotContain(registry.Snapshot(), x => x.Target.Contains("confidential"));
        Assert.DoesNotContain((await view.RowsAsync(true)).Value!.Items, r => r.Name == create.Target.Name);
    }
}
