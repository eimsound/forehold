using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using System.Net;
using System.Text.Json.Nodes;
using Xunit;

namespace Forehold.Clusters.Tests;

public class NativeTests
{
    const string Empty = """{"metadata":{"resourceVersion":"collection"},"items":[]}""";
    internal const string Pod = """
        {"kind":"Pod","metadata":{"name":"p","namespace":"n","uid":"u","resourceVersion":"999","labels":{"app":"x"},"ownerReferences":[{"uid":"parent"}]},
        "spec":{"initContainers":[{"name":"init"}],"containers":[{"name":"app","env":[{"name":"PASSWORD","value":"original"}],"volumeMounts":[{"name":"x","mountPath":"/x"}],"ports":[{"hostPort":3000,"containerPort":80}]}]},
        "status":{"phase":"Running","conditions":[{"type":"Ready","status":"True"}],"containerStatuses":[{"name":"app","restartCount":2,"lastState":{"terminated":{"reason":"OOMKilled","exitCode":137}}}]}}
        """;
    internal static Request List(string resource = "pods", string group = "") =>
        new() { Operation = Operation.List, Version = "v1", Group = group, Resource = resource, Namespace = "n", Scope = Scope.Namespace };
    static Task<string> Text(string body) => Task.FromResult(body);
    static Task<string> Fail(HttpListenerContext c, int status)
    {
        c.Response.StatusCode = status;
        return Text("diagnostic");
    }

    [Fact]
    public async Task MergeIsOrdinalPassiveAndPathBound()
    {
        await using var api = new MockApi();
        var other = api.Dir.CreateSubdirectory("sub");
        var second = Path.Combine(other.FullName, "config");
        File.WriteAllText(api.FileName, MockApi.Config(api.Url, "{tokenFile: absent}", "certificate-authority: missing"));
        File.WriteAllText(second, MockApi.Config("http://wrong", "{token: duplicate}").Replace("name: Dev", "name: dev"));
        var q = new Request { Operation = Operation.Candidates, File = api.FileName + Path.PathSeparator + second };
        var data = await api.Client.CallAsync(q);
        Assert.Equal(["Dev", "dev"], data.Candidates.Select(c => c.Context));
        Assert.All(data.Candidates, c => { Assert.True(c.Supported); Assert.Equal(api.Url, c.Server); Assert.Equal("Space", c.Namespace); });
        Assert.Equal(data.Fingerprint, (await api.Client.CallAsync(q)).Fingerprint);
        q.Fingerprint = data.Fingerprint;
        q.Operation = Operation.Activate;
        q.Context = "DEV";
        Assert.Equal(State.Unsupported, (await api.Client.CallAsync(q)).State);
        q.Context = "Dev";
        Assert.Equal(State.Missing, (await api.Client.CallAsync(q)).State);
        File.AppendAllText(second, "\n");
        Assert.Equal(State.Changed, (await api.Client.CallAsync(q)).State);
        Assert.Equal(0, api.Calls);
        q.Operation = Operation.Candidates;
        File.WriteAllText(second, MockApi.Config(api.Url) + "\n---\nkind: Config");
        Assert.Equal(State.Invalid, (await api.Client.CallAsync(q)).State);
        File.WriteAllText(second, new string('x', 1048577));
        Assert.Equal(State.Limit, (await api.Client.CallAsync(q)).State);
    }

    [Fact]
    public async Task PluginArgvAndConcurrentUnauthorizedRefresh()
    {
        if (OperatingSystem.IsWindows()) return;
        await using var api = new MockApi();
        string script = Path.Combine(api.Dir.FullName, "host plugin");
        string count = Path.Combine(api.Dir.FullName, "counter");
        File.WriteAllText(script, """
            #!/bin/sh
            [ "$1" = "two words" ] && [ "$2" = 'three' ] && [ -n "$HOME" ] && [ -n "$KUBERNETES_EXEC_INFO" ] || exit 9
            echo run >> "$COUNT"
            n=$(wc -l < "$COUNT")
            echo '{"apiVersion":"client.authentication.k8s.io/v1","kind":"ExecCredential","status":{"token":"token-'$n'"}}'
            """);
        File.SetUnixFileMode(script, UnixFileMode.UserExecute | UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var user = "{exec: {apiVersion: client.authentication.k8s.io/v1, command: './host plugin', " +
            "args: ['two words', three], env: [{name: COUNT, value: '" + count + "'}]}}";
        File.WriteAllText(api.FileName, MockApi.Config(api.Url, user));
        var request = new Request { File = api.FileName, Context = "Dev", Operation = Operation.Candidates };
        Assert.True(Assert.Single((await api.Client.CallAsync(request)).Candidates).Supported);
        Assert.False(File.Exists(count));
        request.Operation = Operation.Activate;
        Assert.Equal(State.Ok, (await api.Client.CallAsync(request)).State);
        api.Respond = c => c.Request.Headers["Authorization"] == "Bearer token-2" ? Text(Empty) : Fail(c, 401);
        var replies = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => api.Client.CallAsync(List())));
        Assert.All(replies, r => Assert.True(r.State == State.Ok, r.Diagnostic));
        Assert.Equal(2, File.ReadAllLines(count).Length);
        api.Respond = c => Fail(c, 401);
        Assert.Equal(State.Unauthorized, (await api.Client.CallAsync(List())).State);
        Assert.Equal(3, File.ReadAllLines(count).Length);
        File.WriteAllText(script, "#!/bin/sh\necho 'full error text' >&2\nexit 7\n");
        var failure = await api.Client.CallAsync(request);
        Assert.Contains("full error text", failure.Diagnostic);
        Assert.Contains("7", failure.Diagnostic);
        File.Delete(script);
        Assert.Contains("host plugin", (await api.Client.CallAsync(request)).Diagnostic);
    }

    [Fact]
    public async Task TokenFileReload()
    {
        await using var api = new MockApi();
        var file = Path.Combine(api.Dir.FullName, "access");
        File.WriteAllText(file, "first");
        await api.ActivateAsync("{tokenFile: access}");
        api.Respond = c =>
        {
            if (c.Request.Headers["Authorization"] == "Bearer second") return Text(Empty);
            File.WriteAllText(file, "second\n");
            return Fail(c, 401);
        };
        Assert.Equal(State.Ok, (await api.Client.CallAsync(List())).State);
        Assert.Equal(2, api.Calls);
    }

    [Fact]
    public async Task PartialDiscoveryAndCustomTableFallback()
    {
        await using var api = new MockApi();
        await api.ActivateAsync();
        api.Respond = c => c.Request.Url!.AbsolutePath switch
        {
            "/api" => Text("""{"versions":["v1"]}"""),
            "/apis" => Text("""{"groups":[{"name":"example","versions":[{"version":"v1"}]},{"name":"bad","versions":[{"version":"v1"}]}]}"""),
            "/api/v1" => Text("""{"resources":[{"name":"pods","kind":"Pod","namespaced":true,"verbs":["list"]},{"name":"pods/exec"}]}"""),
            "/apis/example/v1" => Text("""{"resources":[{"name":"foos","kind":"Foo"},{"name":"foos/scale"}]}"""),
            _ => Fail(c, 503)
        };
        var reply = await api.Client.CallAsync(new Request { Operation = Operation.Discover });
        Assert.Equal(State.Ok, reply.State);
        Assert.True(reply.ApiGroups[0].Resources[0].Exec);
        Assert.True(reply.ApiGroups[1].Resources[0].Scale);
        Assert.Equal(State.Unavailable, reply.ApiGroups[2].State);
        api.Respond = c =>
        {
            Assert.Equal("application/json;as=Table;g=meta.k8s.io;v=v1", c.Request.Headers["Accept"]);
            Assert.Equal("Metadata", c.Request.QueryString["includeObject"]);
            return Text("""{"kind":"Table","metadata":{"resourceVersion":"r"},"columnDefinitions":[{"name":"Health"}],"rows":[{"cells":["Online"],"object":{"metadata":{"name":"foo","uid":"f"}}}]}""");
        };
        var q = List("foos", "example");
        Assert.Equal("Online", Assert.Single((await api.Client.CallAsync(q)).Rows).Columns["Health"]);
        api.Respond = c => c.Request.Headers["Accept"]!.Contains("Table") ? Fail(c, 406) : Text(Empty);
        Assert.Equal(State.Ok, (await api.Client.CallAsync(q)).State);
    }

    [Fact]
    public async Task PaginationBookmarksExpiredAndUidReplacement()
    {
        await using var api = new MockApi();
        await api.ActivateAsync();
        var list = List();
        int step = 0;
        api.Respond = c =>
        {
            var query = c.Request.QueryString;
            switch (++step)
            {
                case 1: case 3: return Text("""{"metadata":{"continue":"next+x","resourceVersion":"base"},"items":[]}""");
                case 2: Assert.Equal("next+x", query["continue"]); return Fail(c, 410);
                case 4: return Text("""{"metadata":{"resourceVersion":"base"},"items":[""" + Pod + "]}");
                case 5:
                    Assert.Equal("base", query["resourceVersion"]);
                    Assert.Equal("true", query["allowWatchBookmarks"]);
                    return Text("""{"type":"BOOKMARK","object":{"metadata":{"resourceVersion":"opaque"}}}""" + "\n");
                case 6:
                    Assert.Equal("opaque", query["resourceVersion"]);
                    return Text("""
                        {"type":"MODIFIED","object":{"metadata":{"name":"p","namespace":"n","uid":"new","resourceVersion":"b"}}}
                        {"type":"DELETED","object":{"metadata":{"name":"p","namespace":"n","uid":"u","resourceVersion":"c"}}}
                        {"type":"ERROR","object":{"code":410}}
                        """);
                default: return Text(Empty);
            }
        };
        var initial = await api.Client.CallAsync(list);
        Assert.True(initial.Relisted);
        var row = Assert.Single(initial.Rows);
        Assert.True(row.Containers[0].Init);
        Assert.Equal(137, row.Containers[1].LastExitCode);
        Assert.Equal("original", row.Containers[1].EnvironmentValues["PASSWORD"]);
        Assert.Equal(3000, row.Containers[1].HostPorts[0].Published);
        list.Operation = Operation.Subscribe;
        list.WatchId = initial.WatchId;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await using var sub = api.Client.SubscribeAsync(list, stop.Token).GetAsyncEnumerator();
        Assert.True(await sub.MoveNextAsync());
        Assert.InRange(sub.Current.Cursor.Length, 1, 64);
        Assert.True(await sub.MoveNextAsync());
        Assert.True(sub.Current.Changes[0].Deleted);
        Assert.Equal("u", sub.Current.Changes[0].Row.Uid);
        Assert.Equal("new", sub.Current.Changes[1].Row.Uid);
        Assert.True(await sub.MoveNextAsync());
        Assert.Empty(sub.Current.Changes);
        Assert.True(await sub.MoveNextAsync());
        Assert.Equal(State.Expired, sub.Current.State);
        Assert.True(await sub.MoveNextAsync());
        Assert.True(sub.Current.Reset);
        Assert.Empty(sub.Current.Changes);
    }

    [Fact]
    public async Task EventsConfigMapsSecretsAndMetrics()
    {
        await using var api = new MockApi();
        await api.ActivateAsync();
        api.Respond = _ => Text("""{"items":[{"metadata":{"name":"x"},"message":"password=abc\nfull body","data":{"x":"raw"}}]}""");
        Assert.Equal("password=abc\nfull body", (await api.Client.CallAsync(List("events"))).Rows[0].Message);
        Assert.Contains("raw", (await api.Client.CallAsync(List("configmaps"))).Rows[0].RawJson);
        Assert.Empty((await api.Client.CallAsync(List("secrets"))).Rows[0].RawJson);
        var q = List();
        q.Operation = Operation.Metrics;
        api.Respond = _ => Text("""{"items":[{"metadata":{"name":"p"},"containers":[{"name":"app","usage":{"cpu":"250m","memory":"1.5Gi"}}]}]}""");
        var sample = (await api.Client.CallAsync(q)).Rows[0].Samples[0];
        Assert.Equal(250000000, sample.CpuNanos);
        Assert.Equal(1610612736, sample.MemoryBytes);
        foreach (var (code, state) in new[] { (403, State.Denied), (412, State.Conflict), (404, State.Missing), (503, State.Unavailable), (429, State.Throttled) })
        {
            api.Respond = c => Fail(c, code);
            Assert.Equal(state, (await api.Client.CallAsync(q)).State);
        }
    }

    [Fact]
    public async Task ManifestCrudScaleEvictAndConflict()
    {
        await using var api = new MockApi();
        await api.ActivateAsync();
        var client = api.Client;
        var target = new ManifestTarget { Version = "v1", Resource = "secrets", Kind = "Secret", Namespace = "n", Name = "x", Uid = "u", Revision = "r" };
        const string raw = """{"apiVersion":"v1","kind":"Secret","metadata":{"name":"x","namespace":"n","uid":"u","resourceVersion":"r"},"data":{"test":"YQ=="},"unknown":{"nested":42}}""";
        api.Respond = async c =>
        {
            var req = c.Request;
            if (req.Url!.AbsolutePath == "/api/v1") return """{"resources":[{"name":"secrets","kind":"Secret","namespaced":true}]}""";
            if (req.HttpMethod == "GET") return raw;
            var node = JsonNode.Parse(await new StreamReader(req.InputStream).ReadToEndAsync())!;
            switch (req.HttpMethod)
            {
                case "PUT": Assert.Equal("r", node["metadata"]!.S("resourceVersion")); Assert.Equal(42, node["unknown"].Number("nested")); break;
                case "DELETE":
                    Assert.Equal("u", node["preconditions"].S("uid"));
                    Assert.Equal("r", node["preconditions"].S("resourceVersion"));
                    Assert.Equal("Orphan", node.S("propagationPolicy"));
                    break;
                case "PATCH":
                    Assert.StartsWith("application/apply-patch+yaml", req.ContentType);
                    Assert.Equal("forehold", req.QueryString["fieldManager"]);
                    Assert.Equal("false", req.QueryString["force"]);
                    Assert.Equal("All", req.QueryString["dryRun"]);
                    break;
                case "POST" when req.Url.AbsolutePath.EndsWith("eviction"):
                    Assert.Equal("policy/v1", node.S("apiVersion"));
                    Assert.Equal("u", node["deleteOptions"]!["preconditions"].S("uid"));
                    break;
            }
            return raw;
        };
        var read = await client.ReadManifestAsync(target);
        Assert.Contains("YQ==", read.Yaml);
        Assert.Equal(State.Ok, (await client.DryRunManifestAsync(target, read.Yaml)).State);
        Assert.Equal(State.Submitted, (await client.UpdateManifestAsync(target, read.Yaml)).State);
        var yaml = "apiVersion: v1\nkind: Secret\nmetadata: {name: x, namespace: n}\ndata: {test: YQ==}";
        Assert.Equal(State.Submitted, (await client.CreateAsync(yaml)).State);
        Assert.Equal(State.Ok, (await client.ApplyAsync(yaml, true)).State);
        Assert.Equal(State.Submitted, (await client.DeleteAsync(target, Propagation.Orphan)).State);
        Assert.Equal(State.Submitted, (await client.EvictAsync(new Reference { Name = "p", Namespace = "n", Uid = "u" })).State);
        api.Respond = c => Fail(c, 409);
        Assert.Equal(State.Conflict, (await client.UpdateManifestAsync(target, raw)).State);
        string rv = "a";
        api.Respond = async c =>
        {
            Assert.EndsWith("/scale", c.Request.Url!.AbsolutePath);
            if (c.Request.HttpMethod == "PUT") return await new StreamReader(c.Request.InputStream).ReadToEndAsync();
            return $$$"""
                {"metadata":{"uid":"id","resourceVersion":"{{{rv}}}","labels":{"managed-by":"argo","app":"influxdb"},"ownerReferences":[{"kind":"HorizontalPodAutoscaler"}]},"spec":{"replicas":1}}
                """;
        };
        var source = new Reference { Name = "cargo-api", Kind = "Deployment", Namespace = "n", Uid = "id" };
        var plan = (await client.PreviewScaleAsync(source, 4)).Plan;
        Assert.Equal(4, plan!.Server);
        Assert.Equal(State.Submitted, (await client.ConfirmScaleAsync(plan.Token)).State);
        Assert.Equal(State.Expired, (await client.ConfirmScaleAsync(plan.Token)).State);
        source.Kind = "StatefulSet";
        plan = (await client.PreviewScaleAsync(source, 2)).Plan;
        rv = "b";
        Assert.Equal(State.Conflict, (await client.ConfirmScaleAsync(plan!.Token)).State);
    }

    [Fact]
    public async Task WatchFramesAdjacentMultilineObjectsBeforeNewlineOrEof()
    {
        await using var api = new MockApi();
        await api.ActivateAsync();
        api.Respond = _ => Text(Empty);
        var q = List();
        q.WatchId = (await api.Client.CallAsync(q)).WatchId;
        q.Operation = Operation.Subscribe;
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.Respond = async c =>
        {
            c.Response.SendChunked = true;
            var output = c.Response.OutputStream;
            await output.WriteAsync("""

                {"type":"BOOKMARK","object":{"metadata":{"resourceVersion":"1"}}}{"type":"ADDED",
                "note":"escaped \" } and slash \\",
                "object":
                """u8.ToArray());
            await output.WriteAsync(System.Text.Encoding.UTF8.GetBytes(Pod + "}"));
            await output.FlushAsync();
            await finish.Task;
            return """{"type":"ERROR","object":{"code":403}}""";
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var watch = api.Client.SubscribeAsync(q, timeout.Token).GetAsyncEnumerator();
        try
        {
            Assert.True(await watch.MoveNextAsync());
            Assert.Equal(State.Ok, watch.Current.State);
            Assert.Empty(watch.Current.Changes);
            Assert.True(await watch.MoveNextAsync());
            Assert.Equal("u", Assert.Single(watch.Current.Changes).Row.Uid);
            Assert.Equal(2, api.Calls);
        }
        finally { finish.SetResult(); }
        Assert.True(await watch.MoveNextAsync());
        Assert.Equal(State.Denied, watch.Current.State);
    }

    [Fact]
    public async Task OversizedUnterminatedWatchObjectReportsLimit()
    {
        await using var api = new MockApi();
        await api.ActivateAsync();
        api.Respond = _ => Text(Empty);
        var q = List();
        q.WatchId = (await api.Client.CallAsync(q)).WatchId;
        q.Operation = Operation.Subscribe;
        api.Respond = _ => Text("{" + new string(' ', 8 << 20));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var watch = api.Client.SubscribeAsync(q, timeout.Token).GetAsyncEnumerator();
        Assert.True(await watch.MoveNextAsync());
        Assert.Equal(State.Limit, watch.Current.State);
        Assert.False(await watch.MoveNextAsync());
    }

    [Theory]
    [InlineData(401, State.Unauthorized)]
    [InlineData(403, State.Denied)]
    [InlineData(429, State.Throttled)]
    [InlineData(410, State.Expired)]
    public async Task WatchErrorsAreExplicit(int status, State expected)
    {
        await using var api = new MockApi();
        await api.ActivateAsync();
        api.Respond = _ => Text(Empty);
        var q = List();
        q.WatchId = (await api.Client.CallAsync(q)).WatchId;
        q.Operation = Operation.Subscribe;
        api.Respond = c =>
        {
            if (status == 429) c.Response.Headers["Retry-After"] = "3";
            return Fail(c, status);
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var watch = api.Client.SubscribeAsync(q, timeout.Token).GetAsyncEnumerator();
        Assert.True(await watch.MoveNextAsync());
        Assert.Equal(expected, watch.Current.State);
        Assert.Contains("diagnostic", watch.Current.Diagnostic);
        Assert.Equal(status == 401 ? 3 : 2, api.Calls);
        if (status == 429) Assert.Equal(3u, watch.Current.RetrySeconds);
        if (status == 410)
        {
            api.Respond = _ => Text(Empty);
            Assert.True(await watch.MoveNextAsync());
            Assert.True(watch.Current.Reset);
        }
    }

    [Fact]
    public async Task ResolveReadyServiceAndControllerPods()
    {
        await using var api = new MockApi();
        await api.ActivateAsync();
        bool omitPort = false;
        api.Respond = c => c.Request.Url!.AbsolutePath switch
        {
            "/api/v1/namespaces/n/services/s" => Text("""{"metadata":{"uid":"svc"},"spec":{"ports":[{"name":"http","port":443,"targetPort":"web"}]}}"""),
            "/apis/discovery.k8s.io/v1/namespaces/n/endpointslices" => Text("""
                {"items":[{"metadata":{"name":"slice","uid":"e"},"ports":[{"name":"http","port":8080}],
                 "endpoints":[{"conditions":{"ready":false},"targetRef":{"kind":"Pod","name":"ignore","uid":"down"}},
                 {"conditions":{"ready":true},"targetRef":{"kind":"Pod","name":"p","uid":"u"}}]}]}
                """.Replace("8080", omitPort ? "null" : "8080")),
            "/api/v1/namespaces/n/pods/p" => Text(Pod.Replace("\"hostPort\":3000", "\"name\":\"web\"")),
            "/apis/apps/v1/namespaces/n/deployments/deploy" => Text("""{"metadata":{"uid":"d"}}"""),
            "/apis/apps/v1/namespaces/n/replicasets" => Text("""{"items":[{"metadata":{"uid":"parent","ownerReferences":[{"uid":"d"}]}}]}"""),
            "/api/v1/namespaces/n/pods" => Text("{\"items\":[" + Pod + "]}"),
            _ => Fail(c, 404)
        };
        var service = new Reference { Kind = "Service", Name = "s", Namespace = "n", Uid = "svc" };
        var target = Assert.Single((await api.Client.ResolveAsync(service, 443)).Choices);
        Assert.Equal(8080u, target.Remote);
        Assert.Equal("u", target.Pod.Uid);
        Assert.Equal("e", target.Evidence!.Uid);
        omitPort = true;
        Assert.Equal(80u, Assert.Single((await api.Client.ResolveAsync(service, 443)).Choices).Remote);
        var deployment = new Reference { Kind = "Deployment", Name = "deploy", Namespace = "n", Uid = "d" };
        Assert.Equal("u", Assert.Single((await api.Client.ResolveAsync(deployment, 80)).Choices).Pod.Uid);
        deployment.Uid = "replaced";
        Assert.Equal(State.Changed, (await api.Client.ResolveAsync(deployment, 80)).State);
    }

    [Fact]
    public async Task ClusterScopedCustomManifestAndWorkloadConfirmation()
    {
        await using var api = new MockApi();
        await api.ActivateAsync();
        const string obj = """{"kind":"Widget","apiVersion":"a/v1","metadata":{"name":"global","uid":"x","resourceVersion":"z"},"spec":{"extra":[true,3,"v"]}}""";
        api.Respond = async c =>
        {
            var r = c.Request;
            if (r.Url!.AbsolutePath == "/apis/a/v1")
                return """{"resources":[{"name":"widgets","kind":"Widget","namespaced":false}]}""";
            Assert.StartsWith("/apis/a/v1/widgets", r.Url.AbsolutePath);
            if (r.HttpMethod != "GET")
            {
                var body = JsonNode.Parse(await new StreamReader(r.InputStream).ReadToEndAsync())!;
                Assert.Null(body["metadata"]!["namespace"]);
                Assert.True(body["spec"]!["extra"]![0]!.GetValue<bool>());
            }
            return obj;
        };
        var target = new ManifestTarget { Group = "a", Version = "v1", Kind = "Widget", Resource = "widgets", Name = "global", Uid = "x", Revision = "z" };
        var result = await api.Client.ReadManifestAsync(target);
        Assert.Equal(State.Ok, result.State);
        Assert.Equal(State.Submitted, (await api.Client.SaveManifestAsync(target, result.Yaml)).State);
        var q = new Request { Operation = Operation.PreviewWorkload, WorkloadAction = WorkloadAction.Create,
            Yaml = "apiVersion: a/v1\nkind: Widget\nmetadata: {name: global}\nspec: {extra: [true, 3, v]}" };
        var plan = (await api.Client.CallAsync(q)).WorkloadPreview;
        Assert.NotEmpty(plan!.AfterYaml);
        var confirm = new Request { Operation = Operation.ConfirmWorkload, Token = plan.Token };
        Assert.Equal("x", (await api.Client.CallAsync(confirm)).SubmittedTarget!.Uid);
        Assert.Equal(State.Expired, (await api.Client.CallAsync(confirm)).State);
    }

    [Fact]
    public async Task EditableBlockYamlRoundTripsWithoutServerFields()
    {
        await using var api = new MockApi();
        await api.ActivateAsync();
        const string raw = """
            {"apiVersion":"apps/v1","kind":"Deployment",
             "metadata":{"name":"demo","namespace":"n","uid":"u","resourceVersion":"12345","managedFields":[{}]},
             "spec":{"values":["yes","no","true","false","null","8080",""," hold ","#test","~","on","2020-01-01",true,null,8080,1e100,1e-50],
                     "literal":"first\nsecond\n","folded":"one two","nested":{"status":"keep"}},
             "status":{"readyReplicas":1}}
            """;
        var expected = JsonNode.Parse(raw)!.AsObject();
        expected.Remove("status");
        expected["metadata"]!.AsObject().Remove("managedFields");
        var target = new ManifestTarget { Group = "apps", Version = "v1", Resource = "deployments", Kind = "Deployment",
            Namespace = "n", Name = "demo", Uid = "u", Revision = "12345" };
        api.Respond = async c =>
        {
            if (c.Request.HttpMethod != "GET")
            {
                var actual = await JsonNode.ParseAsync(c.Request.InputStream);
                Assert.True(JsonNode.DeepEquals(expected, actual), actual?.ToJsonString());
            }
            return raw;
        };
        var detail = List("deployments", "apps");
        detail.Name = target.Name;
        detail.Operation = Operation.Detail;
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(raw), JsonNode.Parse((await api.Client.CallAsync(detail)).Rows[0].RawJson)));

        void Check(string yaml)
        {
            var parser = new Parser(new StringReader(yaml));
            parser.Consume<StreamStart>();
            parser.Consume<DocumentStart>();
            Assert.Equal(MappingStyle.Block, parser.Consume<MappingStart>().Style);
            Assert.Contains("metadata:\n", yaml);
            while (parser.TryConsume<Scalar>(out var key))
            {
                if (key.Value == "metadata")
                {
                    Assert.Equal(MappingStyle.Block, parser.Consume<MappingStart>().Style);
                    break;
                }
                parser.SkipThisAndNestedEvents();
            }
            Assert.Contains("literal: |", yaml);
            Assert.True(JsonNode.DeepEquals(expected, KubeYaml.Parse(yaml)), yaml);
        }

        var read = await api.Client.ReadManifestAsync(target);
        Check(read.Yaml);
        Check((await api.Client.DryRunManifestAsync(target, read.Yaml)).Yaml);
        Assert.Contains("folded: \"one two\"", read.Yaml);
        Check((await api.Client.SaveManifestAsync(target, read.Yaml.Replace("folded: \"one two\"", "folded: >-\n    one\n    two"))).Yaml);
        var preview = (await api.Client.CallAsync(new() { Operation = Operation.PreviewWorkload,
            WorkloadAction = WorkloadAction.Apply, Manifest = target, Yaml = raw })).WorkloadPreview;
        Check(preview!.BeforeYaml);
        Check(preview.AfterYaml);
    }

    [Fact]
    public async Task ZeroScaleRequiresConfirmationAndHandlesOmittedFields()
    {
        await using var api = new MockApi();
        await api.ActivateAsync();
        const string zero = """{"metadata":{"uid":"u","resourceVersion":"1"}}""";
        const string two = """{"metadata":{"uid":"u","resourceVersion":"2"},"spec":{"replicas":2}}""";
        var current = zero;
        api.Respond = async c =>
        {
            if (c.Request.HttpMethod == "GET") return current;
            var body = await JsonNode.ParseAsync(c.Request.InputStream);
            Assert.Equal(current == zero ? 2 : 0, body!["spec"].Number("replicas"));
            return current == zero ? two : """{"metadata":{"uid":"u","resourceVersion":"3"},"spec":{}}""";
        };
        var source = new Reference { Name = "demo", Kind = "Deployment", Namespace = "n", Uid = "u" };
        var up = (await api.Client.PreviewScaleAsync(source, 2)).Plan;
        Assert.Equal(0, up!.Before);
        Assert.Equal(State.Submitted, (await api.Client.ConfirmScaleAsync(up.Token)).State);
        current = two;
        var down = (await api.Client.PreviewScaleAsync(source, 0)).Plan;
        Assert.Equal(0, down!.Server);
        var calls = api.Calls;
        Assert.Equal(State.ZeroConfirmationRequired, (await api.Client.ConfirmScaleAsync(down.Token)).State);
        Assert.Equal(calls, api.Calls);
        var confirmed = await api.Client.ConfirmScaleAsync(down.Token, true);
        Assert.Equal(State.Submitted, confirmed.State);
        Assert.Equal(0, confirmed.Replicas);
        Assert.Equal(State.Expired, (await api.Client.ConfirmScaleAsync(down.Token, true)).State);
    }

    [Fact]
    public async Task FinalizingDeleteReturnsReviewedIdentity()
    {
        await using var api = new MockApi();
        await api.ActivateAsync();
        var target = new ManifestTarget { Group = "apps", Version = "v1", Resource = "deployments", Kind = "Deployment",
            Namespace = "n", Name = "demo", Uid = "u", Revision = "1" };
        api.Respond = async c =>
        {
            Assert.Equal("DELETE", c.Request.HttpMethod);
            var options = (await JsonNode.ParseAsync(c.Request.InputStream))!.AsObject();
            Assert.False(options.ContainsKey("propagationPolicy"));
            Assert.Equal("u", options["preconditions"].S("uid"));
            Assert.Equal("1", options["preconditions"].S("resourceVersion"));
            return """{"metadata":{"name":"demo","uid":"u","resourceVersion":"2"}}""";
        };
        var plan = await api.Client.CallAsync(new() { Operation = Operation.PrepareWorkload,
            Manifest = target, WorkloadAction = WorkloadAction.Delete });
        var result = await api.Client.CallAsync(new() { Operation = Operation.ConfirmWorkload, Token = plan.WorkloadPreview!.Token });
        Assert.Equal(State.Submitted, result.State);
        Assert.Equal(target, result.SubmittedTarget);
    }

    [Fact]
    public async Task DeleteWithoutRevisionSendsOnlyUidPrecondition()
    {
        await using var api = new MockApi();
        await api.ActivateAsync();
        api.Respond = async c =>
        {
            Assert.Equal("DELETE", c.Request.HttpMethod);
            var options = (await JsonNode.ParseAsync(c.Request.InputStream))!.AsObject();
            Assert.False(options.ContainsKey("propagationPolicy"));
            var condition = Assert.Single(options["preconditions"]!.AsObject());
            Assert.Equal("uid", condition.Key);
            Assert.Equal("u", condition.Value!.ToString());
            return "{}";
        };
        var target = new ManifestTarget { Version = "v1", Resource = "pods", Namespace = "n", Name = "p", Uid = "u" };
        Assert.Equal(State.Submitted, (await api.Client.DeleteAsync(target)).State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SecretWatchNegotiatesMetadataAndFallsBackOnlyOn406(bool fallback)
    {
        await using var api = new MockApi();
        await api.ActivateAsync();
        int watches = 0;
        api.Respond = c =>
        {
            var accept = c.Request.Headers["Accept"];
            if (c.Request.QueryString["watch"] == null)
            {
                Assert.Equal("application/json;as=PartialObjectMetadataList;g=meta.k8s.io;v=v1", accept);
                return Text(Empty);
            }
            if (++watches == 1)
            {
                Assert.Equal("application/json;as=PartialObjectMetadata;g=meta.k8s.io;v=v1", accept);
                if (fallback) return Fail(c, 406);
            }
            else Assert.Equal("application/json", accept);
            return Text("""{"type":"ADDED","object":{"metadata":{"name":"x","uid":"u","resourceVersion":"r"},"data":{"key":"abc"}}}""");
        };
        var q = List("secrets");
        q.WatchId = (await api.Client.CallAsync(q)).WatchId;
        q.Operation = Operation.Subscribe;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var sub = api.Client.SubscribeAsync(q, timeout.Token).GetAsyncEnumerator();
        Assert.True(await sub.MoveNextAsync());
        Assert.Empty(Assert.Single(sub.Current.Changes).Row.RawJson);
        Assert.Equal(fallback ? 2 : 1, watches);
    }

    [Fact]
    public async Task DetachBeforeApplyingReplacementResumesOpaqueCheckpointAndUidIndex()
    {
        await using var api = new MockApi();
        await api.ActivateAsync();
        string version = new string('x', 128) + "+/=";
        const string replacement = """{"type":"ADDED","object":{"metadata":{"name":"p","uid":"new","resourceVersion":"next"}}}""";
        api.Respond = c => c.Request.QueryString["resourceVersion"] switch
        {
            null => Text(Empty),
            "collection" => Text($$$$"""
                {"type":"ADDED","object":{"metadata":{"name":"p","uid":"old","resourceVersion":"{{{{version}}}}"}}}
                {{{{replacement}}}}
                """),
            var rv when rv == version => Text(replacement),
            _ => Fail(c, 410)
        };
        var q = List();
        q.WatchId = (await api.Client.CallAsync(q)).WatchId;
        q.Operation = Operation.Subscribe;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using (var sub = api.Client.SubscribeAsync(q, timeout.Token).GetAsyncEnumerator())
        {
            Assert.True(await sub.MoveNextAsync());
            q.WatchCursor = sub.Current.Cursor;
            Assert.InRange(q.WatchCursor.Length, 1, 64);
            Assert.All(q.WatchCursor, ch => Assert.True(char.IsAscii(ch)));
            Assert.Equal(version, Assert.Single(sub.Current.Changes).Row.Revision);
            Assert.True(await sub.MoveNextAsync());
            Assert.NotEqual(q.WatchCursor, sub.Current.Cursor);
        }
        await using var resumed = api.Client.SubscribeAsync(q, timeout.Token).GetAsyncEnumerator();
        Assert.True(await resumed.MoveNextAsync());
        Assert.Equal(State.Ok, resumed.Current.State);
        Assert.Collection(resumed.Current.Changes,
            old => { Assert.True(old.Deleted); Assert.Equal("old", old.Row.Uid); },
            added => { Assert.False(added.Deleted); Assert.Equal("new", added.Row.Uid); });
    }

    [Fact]
    public async Task LargeRelistResetsOnceInBoundedChunksAndRestartsPartialSnapshot()
    {
        await using var api = new MockApi();
        await api.ActivateAsync();
        api.Respond = _ => Text(Empty);
        var q = List();
        q.WatchId = (await api.Client.CallAsync(q)).WatchId;
        q.Operation = Operation.Subscribe;
        var items = string.Join(",", Enumerable.Range(0, 257).Select(i =>
            $$$"""{"metadata":{"name":"p{{{i}}}","uid":"u{{{i}}}","resourceVersion":"r"}}"""));
        api.Respond = c => c.Request.QueryString["watch"] != null ? Fail(c, 410) :
            Text("""{"metadata":{"resourceVersion":"new"},"items":[""" + items + "]}");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using (var sub = api.Client.SubscribeAsync(q, timeout.Token).GetAsyncEnumerator())
        {
            Assert.True(await sub.MoveNextAsync());
            Assert.Equal(State.Expired, sub.Current.State);
            Assert.True(await sub.MoveNextAsync());
            Assert.True(sub.Current.Reset);
            Assert.Equal(256, sub.Current.Changes.Count);
            q.WatchCursor = sub.Current.Cursor;
        }
        await using var resumed = api.Client.SubscribeAsync(q, timeout.Token).GetAsyncEnumerator();
        Assert.True(await resumed.MoveNextAsync());
        Assert.True(resumed.Current.Reset);
        Assert.Equal(256, resumed.Current.Changes.Count);
        Assert.True(await resumed.MoveNextAsync());
        Assert.False(resumed.Current.Reset);
        Assert.Equal("p256", Assert.Single(resumed.Current.Changes).Row.Name);
    }

    [Theory]
    [InlineData("{password: secret}")]
    [InlineData("{as-uid: u}")]
    [InlineData("{as-groups: [group]}")]
    public async Task UnsupportedIdentityIsNeverActivated(string user)
    {
        await using var api = new MockApi();
        File.WriteAllText(api.FileName, MockApi.Config(api.Url, user));
        var request = new Request { File = api.FileName, Context = "Dev", Operation = Operation.Candidates };
        Assert.False(Assert.Single((await api.Client.CallAsync(request)).Candidates).Supported);
        request.Operation = Operation.Activate;
        Assert.Equal(State.Unsupported, (await api.Client.CallAsync(request)).State);
        Assert.Equal(0, api.Calls);
    }

    [Fact]
    public async Task RejectInvalidDraftsBeforeDispatch()
    {
        await using var api = new MockApi();
        await api.ActivateAsync();
        var calls = api.Calls;
        Assert.Equal(State.Invalid, (await api.Client.SaveManifestAsync(new(), "\ud800")).State);
        Assert.Equal(State.Limit, (await api.Client.SaveManifestAsync(new(), new string('界', 100000))).State);
        Assert.Equal(State.Invalid, (await api.Client.CallAsync(new() { Operation = Operation.List, Yaml = "draft" })).State);
        Assert.Equal(State.Invalid, (await api.Client.CallAsync(new()
        {
            Operation = Operation.PrepareWorkload, WorkloadAction = WorkloadAction.Apply, Manifest = new(), Yaml = "draft"
        })).State);
        Assert.Equal(calls, api.Calls);
    }

    [Fact]
    public void CloneIsolatesBuffersTargetsAndOptionalScalars()
    {
        byte[] fingerprint = [1, 2];
        var request = new Request
        {
            Fingerprint = fingerprint, Attempt = new() { Restarts = 0 },
            Manifest = new() { Uid = "first" }, Choice = new() { Pod = new() { Uid = "pod" } }
        };
        var copy = request.Clone();
        fingerprint[0] = 0;
        request.Manifest.Uid = request.Choice.Pod.Uid = "replacement";
        request.Attempt.ClearRestarts();
        Assert.False(request.Attempt.HasRestarts);
        Assert.Equal(1, copy.Fingerprint.Span[0]);
        Assert.True(copy.Attempt!.HasRestarts);
        Assert.Equal("first", copy.Manifest!.Uid);
        Assert.Equal("pod", copy.Choice!.Pod.Uid);

        var frame = new PodStreamFrame { ExitCode = 0, Channel = 2, Data = fingerprint };
        var snapshot = frame.Clone();
        frame.ClearExitCode();
        fingerprint[1] = 0;
        Assert.False(frame.HasExitCode);
        Assert.True(snapshot.HasExitCode);
        Assert.Equal(2, snapshot.Channel);
        Assert.Equal(2, snapshot.Data.Span[1]);
    }

    [Fact]
    public void FullCopiesPreserveNestedExtensionsWithoutSharingMutableData()
    {
        var row = KubeProjection.Project(JsonNode.Parse(Pod)!, List());
        row.Message = "event";
        row.Columns["key"] = "value";
        var batch = new WatchBatch { State = State.Ok, Reset = true, Diagnostic = "reset", RetrySeconds = 4,
            Changes = { new ResourceChange { Row = row } } };
        var reply = new Reply { State = State.Ok, Rows = { row }, Update = batch, Diagnostic = "hint", RetrySeconds = 7,
            ApiGroups = { new Discovery.ApiGroup("apps", "v1", State.Ok, []) } };
        var copy = reply.CopyFull();
        Assert.Equivalent(reply, copy, strict: true);
        Assert.Equivalent(reply, reply.Clone(), strict: true);
        Assert.Equal("hint", copy.Diagnostic);
        Assert.Equal(7u, copy.RetrySeconds);
        Assert.Equal("apps", Assert.Single(copy.ApiGroups).Group);
        Assert.NotSame(reply.ApiGroups, copy.ApiGroups);
        Assert.True(copy.Update!.Reset);
        Assert.Equal("reset", copy.Update.Diagnostic);
        Assert.Equal(4u, copy.Update.RetrySeconds);
        foreach (var clone in new[] { copy.Rows[0], copy.Update.Changes[0].Row, batch.CopyFull().Changes[0].Row, row.CopyFull() })
        {
            Assert.Equal(row.RawJson, clone.RawJson);
            Assert.Equal("event", clone.Message);
            Assert.Equal("value", clone.Columns["key"]);
            Assert.Equal("original", clone.Containers[1].EnvironmentValues["PASSWORD"]);
            clone.Columns.Clear();
            clone.Containers[1].EnvironmentValues.Clear();
        }
        Assert.Equal("value", row.Columns["key"]);
        Assert.Equal("original", row.Containers[1].CopyFull().EnvironmentValues["PASSWORD"]);
    }

    [Fact]
    public void NetworkAndEnvironmentProjection()
    {
        var obj = JsonNode.Parse("""
            {"spec":{"rules":[{},{}]},"status":{"loadBalancer":{"ingress":[{"ip":"10.0.0.1"},{"hostname":"demo"}]}}}
            """)!;
        var ingress = KubeProjection.Project(obj, List("ingresses", "networking.k8s.io")).Network;
        Assert.Equal(2, ingress!.IngressRules);
        Assert.Equal(["10.0.0.1", "demo"], ingress.Addresses.ToArray());
        Assert.Equal(ingress!.Addresses, KubeProjection.Project(obj, List("services")).Network!.Addresses);
        var pod = JsonNode.Parse("""{"spec":{"containers":[{"envFrom":[]},{"envFrom":[{}]}]}}""")!;
        var containers = KubeProjection.Project(pod, List()).Containers;
        Assert.True(containers[0].EnvironmentKnown);
        Assert.False(containers[1].EnvironmentKnown);
    }

    [Fact]
    public async Task OneShotWatchReportsUnavailableDiagnosticAndRetry()
    {
        await using var api = new MockApi();
        await api.ActivateAsync();
        api.Respond = _ => Text(Empty);
        var q = List();
        q.WatchId = (await api.Client.CallAsync(q)).WatchId;
        q.Operation = Operation.CheckChanges;
        api.Respond = c =>
        {
            c.Response.Headers["Retry-After"] = "7";
            return Fail(c, 503);
        };
        var result = await api.Client.CallAsync(q);
        Assert.Equal(State.Unavailable, result.State);
        Assert.Equal(7u, result.RetrySeconds);
        Assert.Contains("diagnostic", result.Diagnostic);
    }
}
