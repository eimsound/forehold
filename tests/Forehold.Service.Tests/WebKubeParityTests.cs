using System.Text.Json;
using System.Text.Json.Nodes;
using Forehold.Application;
using Forehold.Clusters;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Forehold.Service.Tests;

public sealed partial class WebAuthTests
{
    [Fact]
    public void ListsAndWatchChangesPreserveNestedFieldsAndOptionalDefaults()
    {
        var row = new Row
        {
            Name = "pod", Message = "token=raw", RawJson = "{}", Columns = { ["Mode"] = "blue", ["Empty"] = "" },
            Desired = 0, Generation = long.MaxValue, Ports = { 80, 443 },
            Conditions = { new Condition { Type = "Ready", Status = "False" } },
            Job = new() { Suspend = false, Failed = 0 },
            Network = new() { Ports = { new NetworkPort { NodePort = 0 } } },
            Samples = { new Sample { MemoryBytes = 0 } },
            Containers = { new Container
            {
                Name = "app", Restarts = 0, Environment = { "KEY", "EMPTY" },
                EnvironmentValues = { ["KEY"] = "secret", ["EMPTY"] = "" },
                Mounts = { new VolumeMount { Name = "data", Target = "/data", ReadOnly = true } }
            } }
        };

        void Check(Row copy)
        {
            Assert.Equivalent(row, copy, strict: true);
            Assert.Equal(row.Message, copy.Message);
            Assert.Equal(row.RawJson, copy.RawJson);
            Assert.Equal(row.Columns, copy.Columns);
            Assert.True(copy.HasDesired);
            Assert.False(copy.HasReady);
            Assert.True(copy.Job!.HasSuspend);
            Assert.False(copy.Job.HasActive);
            Assert.True(copy.Job.HasFailed);
            var port = Assert.Single(copy.Network!.Ports);
            Assert.True(port.HasNodePort);
            Assert.False(port.HasPort);
            var sample = Assert.Single(copy.Samples);
            Assert.True(sample.HasMemoryBytes);
            Assert.False(sample.HasCpuNanos);
            var container = Assert.Single(copy.Containers);
            Assert.Equal(row.Containers[0].EnvironmentValues, container.EnvironmentValues);
            Assert.True(container.HasRestarts);
            Assert.False(container.HasReady);
        }

        var list = JsonSerializer.SerializeToNode([row], KubeWire.Rows)!;
        Assert.False(list[0]!.AsObject().ContainsKey("Ready"));
        Assert.False(list[0]!.AsObject().ContainsKey("HasDesired"));
        Check(Assert.Single(list.Deserialize(KubeWire.Rows)!));

        var batch = new WatchBatch
        {
            WatchId = "list", Cursor = "next", State = Clusters.State.Ok, Reset = true, Diagnostic = "resync",
            Changes = { new ResourceChange { Row = row }, new ResourceChange { Row = new() { Name = "old" }, Deleted = true } }
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(batch, KubeWire.Batch);
        var result = JsonSerializer.Deserialize(bytes, KubeWire.Batch)!;
        Assert.Equivalent(batch, result, strict: true);
        Assert.True(result.Reset);
        Assert.Equal("resync", result.Diagnostic);
        Check(result.Changes[0].Row);
        Assert.True(result.Changes[1].Deleted);
        Assert.Empty(result.Changes[1].Row.Containers);
    }

    [Fact]
    public async Task ClusterOperationsUseSelectedResourceAndNamespace()
    {
        const string widget = """
            {"kind":"Widget","apiVersion":"demo.io/v1","metadata":{"name":"web","namespace":"one","uid":"u","resourceVersion":"7"},
             "spec":{"replicas":2,"mode":"blue"}}
            """;
        const string deployment = """
            {"kind":"Deployment","apiVersion":"apps/v1","metadata":{"name":"web","namespace":"two","uid":"u","resourceVersion":"7"},
             "spec":{"template":{"spec":{"containers":[{"name":"app","image":"test"}]}}}}
            """;
        const string pod = """
            {"kind":"Pod","apiVersion":"v1","metadata":{"name":"web","namespace":"two","uid":"u","resourceVersion":"7"},
             "spec":{"containers":[{"name":"app"}]},"status":{"containerStatuses":[{"name":"app","containerID":"cri://id"}]}}
            """;
        static string List(string obj) => $$"""{"metadata":{"resourceVersion":"7"},"items":[{{obj}}]}""";
        var changes = new System.Collections.Concurrent.ConcurrentQueue<string>();
        await using var api = new PodApi();
        api.Custom = async http =>
        {
            var req = http.Request;
            string path = req.Path.Value!;
            string response;
            if (req.Method != "GET")
            {
                var body = await new StreamReader(req.Body).ReadToEndAsync();
                changes.Enqueue($"{req.Method} {path}{req.QueryString} {body}");
                response = req.Method == "DELETE" || path.EndsWith("/eviction") ? "{}" :
                    req.Method == "POST" ? deployment : body;
            }
            else response = path switch
            {
                "/apis/demo.io/v1/widgets" => $$"""
                    {"kind":"Table","metadata":{"resourceVersion":"7"},"columnDefinitions":[{"name":"Mode"}],
                     "rows":[{"cells":["blue"],"object":{{widget}}},{"cells":["green"],"object":{{widget.Replace("one", "two")}}}]}
                    """,
                "/apis/demo.io/v1/namespaces/one/widgets/web" or "/apis/demo.io/v1/namespaces/one/widgets/web/scale" => widget,
                "/apis/apps/v1" => """{"groupVersion":"apps/v1","resources":[{"name":"deployments","kind":"Deployment","namespaced":true,"verbs":["create","get","patch","delete"]}]}""",
                "/apis/apps/v1/namespaces/two/deployments" => List(deployment),
                "/apis/apps/v1/namespaces/two/deployments/web" => deployment,
                "/api/v1/nodes" => List("""{"apiVersion":"v1","kind":"Node","metadata":{"name":"worker","uid":"n","resourceVersion":"7"}}"""),
                "/api/v1/namespaces/two/pods" => List(pod),
                "/api/v1/namespaces/two/pods/web" => pod,
                "/api/v1/namespaces/two/pods/web/log" => "password=raw",
                _ => throw new InvalidOperationException(path)
            };
            await http.Response.WriteAsync(response);
        };
        var profile = await api.Start(Path.Combine(root, "cluster"));
        await using var gateway = new KubeGateway(new ServerProfiles(new([])));
        string? lease = null;
        async Task<JsonObject> Call(string route, JsonObject input, string? state = "Ok")
        {
            var copy = JsonNode.Parse(input.ToJsonString())!.AsObject();
            if (lease != null) copy["lease"] = lease;
            var reply = await gateway.Handle(route, copy, default);
            if (state != null) Assert.Equal(state, (string?)reply["state"]);
            return reply;
        }
        var source = StreamReview(profile);
        var candidates = await Call("preview", source, null);
        source["fingerprint"] = (string?)candidates["fingerprint"];
        source["contexts"] = new JsonArray("dev");
        await Call("import", source, null);
        Assert.Equal(0, api.Requests);
        lease = (string?)(await Call("review", source, null))["lease"];
        await Call("approve", new());
        async Task<Row[]> Rows(string group, string resource, string scope, string ns)
        {
            var list = await Call("list", new() { ["group"] = group, ["version"] = "v1", ["resource"] = resource,
                ["scope"] = scope, ["namespace"] = ns });
            return list["rows"].Deserialize(KubeWire.Rows)!;
        }
        static JsonObject Target(string group, string resource, string kind, string ns) => new()
        {
            ["group"] = group, ["version"] = "v1", ["resource"] = resource, ["kind"] = kind, ["namespace"] = ns,
            ["name"] = "web", ["uid"] = "u", ["revision"] = "7", ["approved"] = true
        };
        Assert.Equal("worker", Assert.Single(await Rows("", "nodes", "Cluster", "")).Name);
        var rows = await Rows("demo.io", "widgets", "All", "");
        Assert.Equal(["one", "two"], rows.Select(r => r.Namespace));
        Assert.Equal("blue", rows[0].Columns["Mode"]);
        Assert.Contains("replicas", rows[0].RawJson);
        var cr = Target("demo.io", "widgets", "Widget", "one");
        cr["replicas"] = 4;
        var scale = await Call("scale", cr);
        await Call("confirm", new() { ["review"] = (string?)scale["review"], ["zero"] = false }, "Submitted");
        await Rows("demo.io", "widgets", "All", "");
        async Task Edit(JsonObject target)
        {
            var doc = await Call("read-yaml", target);
            target["document"] = (string?)doc["document"];
            target["yaml"] = doc["yaml"]!.ToString().Replace("blue", "green");
        }
        await Edit(cr);
        await Call("dry-run-yaml", cr);
        await Call("save-yaml", cr, "Submitted");
        Assert.Contains(changes, line => line.Contains("widgets/web/scale?") && line.Contains("\"replicas\":4"));
        Assert.Contains(changes, line => line.Contains("widgets/web {") && line.Contains("green"));

        async Task Workload(JsonObject body)
        {
            var plan = await Call("workload-preview", body);
            await Call("workload-confirm", WebKubeTests.Confirmation(plan), "Submitted");
        }
        await Workload(WebKubeTests.CreateBody(deployment));
        var app = Target("apps", "deployments", "Deployment", "two");
        foreach (var action in new[] { "Restart", "Apply", "Delete" })
        {
            await Rows("apps", "deployments", "Namespace", "two");
            var target = app.DeepClone().AsObject();
            target["action"] = action;
            if (action == "Restart") await Call("rollout", target, "Submitted");
            else
            {
                if (action == "Apply") await Edit(target);
                await Workload(target);
            }
        }
        Assert.Contains(changes, line => line.Contains("kubectl.kubernetes.io/restartedAt"));
        foreach (var method in new[] { "POST", "PATCH", "DELETE" })
            Assert.Contains(changes, line => line.StartsWith(method + " /apis/apps/v1/namespaces/two/deployments") && !line.Contains("dryRun"));
        await Rows("", "pods", "Namespace", "two");
        var logs = await Call("aggregate-logs", new() { ["namespace"] = "two", ["container"] = "app" });
        Assert.Equal("password=raw", (string?)logs["logs"]![0]!["text"]);
        await Call("evict", Target("", "pods", "Pod", "two"), "Submitted");
        Assert.Contains(changes, line => line.StartsWith("POST /api/v1/namespaces/two/pods/web/eviction"));
    }
}
