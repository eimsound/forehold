using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using Forehold.Clusters;
using Forehold.Connections;
using Forehold.Desktop.Cluster;
using Forehold.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Forehold.Application.Tests;

// A fresh API and kubeconfig per test. Both contexts talk to the same objects.
internal sealed class NativeApi : IAsyncDisposable
{
    readonly WebApplication server;
    readonly Dictionary<string, JsonNode> objects = [];
    int revision = 1;
    public Profile Admin { get; }
    public Profile Limited { get; }
    public ConcurrentQueue<string> Requests { get; } = new();
    public ConcurrentQueue<string[]> Commands { get; } = new();
    public const string Log = "password=plain\nkey: value\n";
    public int RelistCount { get; set; }
    public int WatchStatus { get; set; } = 410;
    int lists;

    public static async Task<NativeApi> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(o => o.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        var api = new NativeApi(app);
        app.UseWebSockets();
        app.Run(api.ServeAsync);
        await app.StartAsync();
        await File.WriteAllTextAsync(api.Admin.LocalPath, $$"""
            apiVersion: v1
            kind: Config
            clusters:
            - name: fixture
              cluster: {server: '{{app.Urls.Single()}}'}
            users:
            - name: admin
              user: {token: admin}
            - name: limited
              user: {token: limited}
            - name: plugin
              user: {exec: {command: missing-command, apiVersion: client.authentication.k8s.io/v1} }
            contexts:
            - name: dev
              context: {cluster: fixture, user: admin, namespace: forehold}
            - name: restricted
              context: {cluster: fixture, user: limited}
            - name: passive
              context: {cluster: fixture, user: plugin}
            """);
        return api;
    }

    NativeApi(WebApplication app)
    {
        server = app;
        var file = Path.GetTempFileName();
        Admin = Profile.ForTarget(new KubeconfigTarget(), file, "dev");
        Limited = Profile.ForTarget(new KubeconfigTarget(), file, "restricted");
        foreach (var ns in new[] { "forehold", "other" })
        {
            foreach (var name in new[] { "web", "side" })
                objects[$"/api/v1/namespaces/{ns}/pods/{name}"] = JsonNode.Parse($$$"""
                    {"apiVersion":"v1","kind":"Pod","metadata":{"name":"{{{name}}}","namespace":"{{{ns}}}","uid":"{{{ns}}}-{{{name}}}","resourceVersion":"1"},
                    "spec":{"containers":[{"name":"app","env":[{"name":"PASSWORD","value":"a=b"},{"name":"EMPTY","value":""}],
                    "volumeMounts":[{"name":"data","mountPath":"/srv/cache","readOnly":true}]}]},
                    "status":{"phase":"Running","conditions":[{"type":"Ready","status":"True"}],
                    "containerStatuses":[{"name":"app","restartCount":1,"containerID":"cri://running"}]}}
                    """)!;
            objects[$"/apis/apps/v1/namespaces/{ns}/deployments/web"] = JsonNode.Parse($$$"""
                {"kind":"Deployment","apiVersion":"apps/v1","metadata":{"name":"web","namespace":"{{{ns}}}","uid":"deploy","resourceVersion":"1",
                "labels":{"app.kubernetes.io/managed-by":"argocd","autoscaling":"hpa"}},
                "spec":{"replicas":1,"template":{"spec":{"containers":[{"image":"example.invalid/web:v1"}]} } } }
                """)!;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await server.StopAsync();
        await server.DisposeAsync();
        File.Delete(Admin.LocalPath);
    }

    async Task ServeAsync(HttpContext context)
    {
        var req = context.Request;
        var path = req.Path.Value!;
        Requests.Enqueue($"{req.Method} {path}{req.QueryString}");
        if (context.WebSockets.IsWebSocketRequest)
        {
            bool exec = path.EndsWith("/exec");
            using var ws = await context.WebSockets.AcceptWebSocketAsync(exec ? "v5.channel.k8s.io" : "v4.channel.k8s.io");
            var bytes = new byte[128];
            if (!exec)
            {
                await ws.ReceiveAsync(bytes, context.RequestAborted);
                return;
            }
            Commands.Enqueue(req.Query["command"].Select(x => x!).ToArray());
            bool tty = req.Query["tty"] == "true";
            if (tty)
            {
                await ws.ReceiveAsync(bytes, context.RequestAborted);
                if (bytes[0] != 4) return;
            }
            await ws.SendAsync(tty ? "\u0001tty"u8.ToArray() : "\u0002err"u8.ToArray(),
                WebSocketMessageType.Binary, true, context.RequestAborted);
            await ws.SendAsync("\u0003{\"status\":\"Success\"}"u8.ToArray(), WebSocketMessageType.Binary, true, context.RequestAborted);
            await ExecWebSocket.CloseAsync(ws, context.RequestAborted);
            return;
        }

        var response = context.Response;
        if (path.EndsWith("/log"))
        {
            await response.WriteAsync(Log);
            return;
        }
        JsonNode? body = req.ContentLength > 0 ? await JsonNode.ParseAsync(req.Body) : null;
        lock (objects)
        {
            var (status, json) = Request(req, path, body);
            response.StatusCode = status;
            response.ContentType = "application/json";
            body = json;
        }
        await response.WriteAsync(body?.ToJsonString() ?? "{}");
    }

    (int, JsonNode?) Request(HttpRequest req, string path, JsonNode? body)
    {
        bool limited = req.Headers.Authorization == "Bearer limited";
        bool scale = path.EndsWith("/scale");
        if (scale) path = path[..^6];
        if (limited && (path == "/api/v1/namespaces" || body != null && !scale)) return (403, null);
        if (path == "/api") return (200, JsonNode.Parse("""{"versions":["v1"]}"""));
        if (path == "/apis") return (200, JsonNode.Parse("""{"groups":[{"name":"example.io","versions":[{"version":"v1"}]}]}"""));
        if (path == "/apis/example.io/v1") return (200, JsonNode.Parse("""
            {"resources":[{"name":"widgets","kind":"Widget","namespaced":false},{"name":"widgets/scale","kind":"Scale"}]}
            """));
        if (path == "/api/v1") return (200, JsonNode.Parse("""
            {"resources":[{"name":"configmaps","kind":"ConfigMap","namespaced":true},{"name":"secrets","kind":"Secret","namespaced":true},
            {"name":"namespaces","kind":"Namespace","namespaced":false}]}
            """));
        if (path == "/apis/apps/v1") return (200, JsonNode.Parse("""
            {"resources":[{"name":"deployments","kind":"Deployment","namespaced":true}]}
            """));
        if (path.EndsWith("/eviction"))
            return (body?["deleteOptions"]?["preconditions"]?["uid"]?.ToString() == "other-web" ? 201 : 409, null);
        if (scale && path == "/apis/example.io/v1/widgets/sample" && !objects.ContainsKey(path))
            objects[path] = JsonNode.Parse("""{"metadata":{"uid":"id","resourceVersion":"1"},"spec":{"replicas":2}}""")!;
        if (req.Query.ContainsKey("watch")) return (WatchStatus, null);
        if (path.EndsWith("/widgets")) return (200, JsonNode.Parse("""
            {"kind":"Table","metadata":{"resourceVersion":"1"},"columnDefinitions":[{"name":"Size"}],
            "rows":[{"cells":["large"],"object":{"metadata":{"name":"sample","uid":"id","resourceVersion":"1"}}}]}
            """));
        if (path.EndsWith("/events")) return (200, JsonNode.Parse("""
            {"items":[{"metadata":{"namespace":"other","name":"notice","uid":"event","resourceVersion":"1"},
            "message":"full event password=visible","involvedObject":{"kind":"Pod","name":"web","uid":"other-web"}}]}
            """));
        if (path.EndsWith("/configmaps") && req.Method == "GET")
        {
            var items = new JsonArray();
            bool first = lists++ == 0;
            for (int i = 0; i < (first ? 1 : RelistCount); i++)
            {
                string name = first ? "stale" : $"new-{i}";
                items.Add(new JsonObject { ["metadata"] = new JsonObject { ["name"] = name,
                    ["namespace"] = "other", ["uid"] = name, ["resourceVersion"] = "1" } });
            }
            return (200, List(items));
        }
        if (req.Query.ContainsKey("limit") || req.Query.ContainsKey("labelSelector"))
        {
            var items = new JsonArray();
            foreach (var (key, obj) in objects)
                if (key[..key.LastIndexOf('/')] == path || path == "/api/v1/secrets" && obj["kind"]?.ToString() == "Secret")
                    items.Add(obj.DeepClone());
            return (200, List(items));
        }
        if (req.Method == "POST") path += "/" + body!["metadata"]!["name"];
        var current = objects.GetValueOrDefault(path);
        if (req.Method == "GET") return (current == null ? 404 : 200, current);
        bool dry = req.Query.ContainsKey("dryRun");
        if (req.Method == "DELETE")
        {
            if (current == null || body!["preconditions"]!["uid"]!.ToString() != current["metadata"]!["uid"]!.ToString())
                return (409, null);
            if (!dry) objects.Remove(path);
            return (200, current);
        }
        var metadata = body!["metadata"]!;
        if (body["spec"]?["replicas"]?.ToString() == "-1") return (422, null);
        if (current != null && (req.Method == "POST" || metadata["resourceVersion"]?.ToString() !=
            current["metadata"]!["resourceVersion"]!.ToString())) return (409, null);
        if (!dry)
        {
            metadata["uid"] ??= Guid.NewGuid().ToString("N");
            metadata["resourceVersion"] = (++revision).ToString();
            objects[path] = body;
        }
        return (200, body);

        JsonObject List(JsonArray items) => new() { ["items"] = items,
            ["metadata"] = new JsonObject { ["resourceVersion"] = revision.ToString() } };
    }
}

public class NativeClusterSessionTests
{
    sealed class BrowserIO(Session session) : IClusterIO, IResourceWatch
    {
        public SessionLease Lease { get; } = session.Activate(
            Profile.ForTarget(new KubeconfigTarget(), Path.GetFullPath("config"), "dev"), "api", "dev", "pin");
        public Action OnCall { get; set; } = () => { };

        public Task<Reply> ReadAsync(Request request) => Task.FromResult(new Reply
        {
            State = State.Ok, WatchId = "list",
            Rows = { new Row { Namespace = "other", Name = "web", Uid = "pod", Revision = "1" } }
        });

        public async IAsyncEnumerable<WatchBatch> SubscribeAsync(Request query,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
        {
            OnCall();
            await Task.Delay(TimeSpan.FromSeconds(5), token);
            yield break;
        }

        public Task<Reply> RelatedAsync(Request collection, Reference parent)
        {
            OnCall();
            return Task.FromResult(new Reply { State = State.Unauthorized });
        }

        public Task<IReadOnlyList<Clusters.PodLog>> AggregateLogsAsync(string ns, string container, LogOptions options,
            string labelSelector, string ownerUid)
        {
            OnCall();
            return Task.FromResult<IReadOnlyList<Clusters.PodLog>>([
                new(new(), new() { State = State.Ok }), new(new(), new() { State = State.Unauthorized })]);
        }

        public Task<(State, LogEntry?)> LogsAsync(PodSnapshot snapshot, bool previous) => throw new NotSupportedException();
        public Task<Reply> PreviewAsync(Reference source, int replicas) => throw new NotSupportedException();
        public Task<Reply> ConfirmAsync(string ticket, bool zero) => throw new NotSupportedException();
        public Task<Reply> ResolveAsync(Reference source, uint port) => throw new NotSupportedException();
        public Task<Reply> StartAsync(Choice choice, uint local) => throw new NotSupportedException();
        public Task<Reply> StopAsync(string ticket) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WatchSetupCancelsOnLeaseLossOrRetirement(bool expireLease)
    {
        using var session = new Session();
        var io = new BrowserIO(session);
        var browser = ClusterBrowser.CreateDirect(io);
        var view = browser.Select(ResourceType.Pods, "other");
        var page = (await view.RowsAsync()).Value!;
        io.OnCall = () =>
        {
            Assert.False(browser.Gate.IsHeldByCurrentThread);
            if (expireLease) Assert.True(session.Invalidate(io.Lease));
            else browser.ClearSelection();
        };
        await using var watch = view.WatchAsync(page).GetAsyncEnumerator();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => watch.MoveNextAsync().AsTask());
        await using var stale = view.WatchAsync(page).GetAsyncEnumerator();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stale.MoveNextAsync().AsTask());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnauthorizedDirectReadRequiresApproval(bool aggregate)
    {
        using var session = new Session();
        var io = new BrowserIO(session);
        var browser = ClusterBrowser.CreateDirect(io);
        io.OnCall = () => Assert.False(browser.Gate.IsHeldByCurrentThread);
        var view = browser.Select(ResourceType.Pods, "other");
        var pod = Assert.Single((await view.RowsAsync()).Value!.Items);
        Assert.False(browser.RequiresApproval);
        if (aggregate)
            Assert.Equal(State.Unauthorized, (await browser.AggregateLogsAsync("other", "app", new()))[1].Result.State);
        else
            Assert.Equal(State.Unauthorized, (await browser.RelatedAsync(new(), pod)).State);
        Assert.False(io.Lease.Lifetime.IsCancellationRequested);
        Assert.True(browser.RequiresApproval);
    }

    [Fact]
    public void EmptyPathCannotMatchLegacyPin()
    {
        using var session = new Session();
        // Kubeconfig profiles require a path. Exercise the constructor guard with a pathless lease.
        var lease = session.Activate(Profile.ForTarget(new PipeTarget("test")), "api", "dev", "pin");
        using var client = ClusterClient.CreateInProcess();
        var error = Assert.Throws<UnauthorizedAccessException>(() => new ClusterSession(
            new Connection(lease, new(), session.Dispose), client, new(), false, false, false, false, null, false, new string('0', 64)));
        Assert.Equal("Kubeconfig changed", error.Message);
    }

    static async Task<ClusterSession> OpenAsync(DesktopSlot slot, NativeApi api)
    {
        var session = await slot.OpenClusterAsync(api.Admin);
        Assert.False(session.Lease.ReadOnly);
        Assert.False(session.Active);
        Assert.Equal(State.Ok, await session.ApproveAsync());
        Assert.True(session.Active);
        return session;
    }

    [Fact]
    public async Task LegacySingleFilePinDoesNotOverrideNativeActivationIdentity()
    {
        await using var api = await NativeApi.StartAsync();
        await using var slot = new DesktopSlot(new());
        var file = api.Admin.LocalPath;
        var legacy = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            [.. Encoding.UTF8.GetBytes(file + "\0"), .. await File.ReadAllBytesAsync(file)]));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => slot.OpenClusterAsync(api.Admin, legacy));
        var pinned = await slot.PinnedCandidatesAsync(api.Admin, "", "", legacy);
        Assert.Equal(legacy, Convert.ToHexString(pinned.Candidates.Fingerprint.Span));
        Assert.Equal(State.Ok, await pinned.ApproveAsync());
        var changed = await slot.PinnedCandidatesAsync(api.Admin, "", "", legacy);
        await File.AppendAllTextAsync(file, "\n# changed\n");
        Assert.Equal(State.Changed, await changed.ApproveAsync());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => slot.PinnedCandidatesAsync(api.Admin, "", "", legacy));
    }

    [Fact]
    public async Task PassiveEnumerationAndActivationAreSeparate()
    {
        await using var api = await NativeApi.StartAsync();
        await using var slot = new DesktopSlot(new());
        var passive = await slot.CandidatesAsync(api.Admin);
        Assert.Contains("passive", passive.Contexts);
        var candidates = passive.Candidates;
        candidates.Candidates.Clear();
        Assert.Equal(3, passive.Candidates.Candidates.Count);
        var pin = Convert.ToHexString(candidates.Fingerprint.Span);
        var direct = await slot.OpenClusterAsync(api.Admin, pin);
        Assert.False(direct.CanCreateWorkload);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => direct.ReadManifestAsync(new()));
        await File.AppendAllTextAsync(api.Admin.LocalPath, "\n# changed\n");
        Assert.Equal(State.Changed, await direct.ApproveAsync());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => slot.OpenClusterAsync(api.Admin, pin));
        Assert.Empty(api.Requests);
    }

    [Fact]
    public async Task OneSessionEditsCreatesAppliesAndDeletesAcrossScopes()
    {
        await using var api = await NativeApi.StartAsync();
        await using var slot = new DesktopSlot(new());
        var session = await OpenAsync(slot, api);
        Assert.Null(session.WorkloadNamespace);
        Assert.True(session.CanCreateWorkload && session.CanApplyWorkload && session.CanDeleteWorkload);
        Assert.True(session.CanReadManifest && session.CanUpdateManifest);
        foreach (var (kind, ns) in new[] { ("ConfigMap", "forehold"), ("Secret", "other"), ("Namespace", "") })
        {
            string scope = ns == "" ? "" : $", namespace: {ns}";
            string yaml = $"apiVersion: v1\nkind: {kind}\nmetadata: {{name: example{scope}, labels: {{stage: original}}}}";
            var prepare = (await session.PrepareCreateAsync(yaml)).Review!;
            Assert.Equal(ns, prepare.Target.Namespace);
            var create = (await session.PreviewCreateAsync(yaml)).Review!;
            Assert.False(prepare.CanConfirm);
            var created = await session.ConfirmWorkloadAsync(create);
            Assert.Equal(State.Submitted, created.State);
            var baseline = (await session.ReadManifestAsync(created.Target!)).Document!;
            string draft = baseline.Yaml.Replace("original", "changed");
            Assert.Equal(State.Ok, (await session.DryRunManifestAsync(baseline, draft)).State);
            var saved = await session.SaveManifestAsync(baseline, draft);
            Assert.Equal(State.Submitted, saved.State);
            Assert.Contains("changed", saved.Document!.Yaml);
            var applied = await session.PreviewApplyAsync(saved.Document.Target, yaml);
            Assert.Equal(State.Ok, applied.State);
            Assert.Contains("changed", applied.Review!.BeforeYaml);
            var result = await session.ConfirmWorkloadAsync(applied.Review);
            Assert.Equal(State.Submitted, result.State);
            Assert.Equal(State.Ok, (await session.PrepareDeleteAsync(result.Target!)).State);
            var delete = (await session.PreviewDeleteAsync(result.Target!)).Review!;
            Assert.Equal(State.Submitted, (await session.ConfirmWorkloadAsync(delete)).State);
            Assert.Equal(State.Missing, (await session.ReadManifestAsync(delete.Target)).State);
        }
    }

    [Fact]
    public async Task BrowserReviewsClusterAndAllNamespaceChangesWithoutGrants()
    {
        await using var api = await NativeApi.StartAsync();
        await using var slot = new DesktopSlot(new());
        var browser = ClusterBrowser.CreateDirect(new DirectClusterIO(await OpenAsync(slot, api)));
        foreach (var kind in new[] { "Namespace", "Secret" })
        {
            var type = ResourceType.BuiltIns.Single(x => x.Kind == kind);
            var view = browser.Select(type, type.Namespaced ? ResourceView.All : "");
            string scope = type.Namespaced ? ", namespace: other" : "";
            var yaml = $"apiVersion: v1\nkind: {kind}\nmetadata: {{name: test{scope}, labels: {{stage: draft}}}}";
            var create = await browser.PrepareWorkloadAsync(view, WorkloadAction.Create, null, yaml);
            Assert.Equal(State.Ok, create.State);
            Assert.Equal(State.Submitted, (await browser.ConfirmWorkloadAsync(view, create.Diff!)).State);
            var row = Assert.Single((await view.RowsAsync(true)).Value!.Items);
            var opened = await browser.OpenManifestAsync(row);
            Assert.True(browser.CanSubmitManifest(row, opened.Document!));
            var saved = await browser.SubmitManifestAsync(row, opened.Document!,
                opened.Document!.Yaml.Replace("draft", "saved"), true);
            Assert.Equal(State.Submitted, saved.State);
            browser.CloseManifest(saved.Document);
            row = Assert.Single((await view.RowsAsync(true)).Value!.Items);
            var doc = (await browser.OpenManifestAsync(row)).Document!;
            var apply = await browser.PreviewWorkloadAsync(view, WorkloadAction.Apply, row, doc, yaml);
            Assert.Equal(State.Ok, apply.State);
            Assert.Equal(State.Submitted, (await browser.ConfirmWorkloadAsync(view, apply.Diff!)).State);
            row = Assert.Single((await view.RowsAsync(true)).Value!.Items);
            var delete = await browser.PrepareWorkloadAsync(view, WorkloadAction.Delete, row, "");
            Assert.Equal(State.Ok, delete.State);
            Assert.Equal(State.Submitted, (await browser.ConfirmWorkloadAsync(view, delete.Diff!)).State);
        }
    }

    [Fact]
    public async Task ScaleRolloutEvictionAndCustomResourceColumns()
    {
        await using var api = await NativeApi.StartAsync();
        await using var slot = new DesktopSlot(new());
        var session = await OpenAsync(slot, api);
        var browser = ClusterBrowser.CreateDirect(new DirectClusterIO(session));
        var deployments = browser.Select(ResourceType.Deployments, "other");
        var web = Assert.Single((await deployments.RowsAsync()).Value!.Items);
        Assert.Contains("argocd", web.RawJson);
        var scale = (await browser.PreviewScaleAsync(web, 0)).Value!;
        Assert.Equal(State.ZeroConfirmationRequired, (await browser.ConfirmScaleAsync(scale)).State);
        Assert.Equal(State.Submitted, (await browser.ConfirmScaleAsync(scale, true)).State);
        web = Assert.Single((await deployments.RowsAsync(true)).Value!.Items);
        Assert.Equal(State.Submitted, (await browser.RolloutAsync(web, Rollout.Restart)).State);
        Assert.Contains("restartedAt", Assert.Single((await deployments.RowsAsync(true)).Value!.Items).RawJson);
        var pods = browser.Select(ResourceType.Pods, "other");
        var pod = (await pods.RowsAsync()).Value!.Items.Single(x => x.Name == "web");
        Assert.Equal(State.Submitted, (await browser.EvictPodAsync(pod)).State);
        await browser.GroupsAsync();
        var type = Assert.Single((await browser.DiscoverAsync("example.io", "v1")).Value!);
        var widgets = browser.Select(type, "");
        var widget = Assert.Single((await widgets.RowsAsync()).Value!.Items);
        var copy = widget.CopyDetails();
        Assert.Equal("large", copy.Columns["Size"]);
        copy.Columns.Clear();
        Assert.Equal("large", widget.Columns["Size"]);
        Assert.Contains("sample", widget.RawJson);
        Assert.Equal(widget.RawJson, copy.RawJson);
        var plan = (await browser.PreviewScaleAsync(widget, 4)).Value!;
        Assert.Equal(State.Submitted, (await browser.ConfirmScaleAsync(plan)).State);
        Assert.Contains(api.Requests, r => r.StartsWith("PUT /apis/example.io/v1/widgets/sample/scale?"));
    }

    [Fact]
    public async Task RawLogsEnvironmentMountsAndRelatedEventsSurviveProjection()
    {
        await using var api = await NativeApi.StartAsync();
        await using var slot = new DesktopSlot(new());
        var session = await slot.OpenClusterAsync(api.Admin);
        var choice = session.Candidates.Candidates.Single(c => c.Context == api.Admin.Context);
        var review = ClusterReview.CreateDirect(new DirectClusterIO(session),
            new(choice.Context, choice.Cluster, choice.User, choice.Namespace, choice.Server, choice.EmbeddedCa, choice.Supported),
            Convert.ToHexString(session.Candidates.Fingerprint.Span), session.ApproveAsync);
        var browser = (await review.ApproveAsync()).Browser!;
        Assert.True(browser.Direct && browser.CanReadLogs);
        var pods = browser.Select(ResourceType.Pods, "other");
        var pod = (await pods.RowsAsync()).Value!.Items.Single(x => x.Name == "web");
        var log = (await pods.LogsAsync(pod, "app")).Value!;
        Assert.Equal(NativeApi.Log, log.Entry.Text);
        Assert.Equal("password=plain", log[0].ToString());
        var all = await browser.AggregateLogsAsync("other", "app", new(TailLines: 20), "app=web");
        Assert.Equal(2, all.Count);
        Assert.All(all, x => Assert.Equal(NativeApi.Log, System.Text.Encoding.UTF8.GetString(x.Result.Log.Span)));
        var row = pod.CopyDetails();
        var container = Assert.Single(row.Containers);
        var evidence = ClusterSession.ProjectPod(row, container, session.Lease).Overview.Evidence;
        container.EnvironmentValues.Clear();
        Assert.Equal("a=b", pod.CopyDetails().Containers[0].EnvironmentValues["PASSWORD"]);
        Assert.Equal(EvidenceState.Known, evidence.EnvironmentState);
        Assert.Equal("a=b", evidence.Environment!["PASSWORD"]);
        Assert.Equal("", evidence.Environment["EMPTY"]);
        Assert.Contains("PASSWORD", evidence.EnvironmentKeys!);
        var mount = Assert.Single(evidence.Mounts!);
        Assert.Equal(("data", "/srv/cache", true), (mount.Source, mount.Target, mount.ReadOnly));
        var related = await browser.RelatedAsync(new() { Version = "v1", Resource = "events",
            Scope = Scope.Namespace, Namespace = "other" }, pod);
        var item = Assert.Single(related.Rows);
        var events = browser.Select(ResourceType.BuiltIns.Single(t => t.Resource == "events"), "other");
        var notice = Assert.Single((await events.RowsAsync()).Value!.Items);
        Assert.Equal("full event password=visible", notice.Message);
        Assert.Equal(item.Message, notice.CopyDetails().Message);
        Assert.Equal(item.RawJson, notice.CopyDetails().RawJson);
    }

    [Fact]
    public async Task FollowInTwoNamespacesAndRunFrozenArgvWithAndWithoutTty()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        await using var api = await NativeApi.StartAsync();
        await using var slot = new DesktopSlot(new());
        var browser = ClusterBrowser.CreateDirect(new DirectClusterIO(await OpenAsync(slot, api)));
        foreach (string ns in new[] { "forehold", "other" })
        {
            var pods = browser.Select(ResourceType.Pods, ns);
            var row = (await pods.RowsAsync()).Value!.Items[0];
            var follow = (await browser.PrepareFollowAsync(row, "app", ct)).Review!;
            await using var live = (await follow.StartAsync(true, ct)).Stream!;
            var bytes = new byte[128];
            using var output = new MemoryStream();
            while (await live.ReadAsync(bytes, ct) is > 0 and var n) output.Write(bytes, 0, n);
            Assert.Equal(NativeApi.Log, Encoding.UTF8.GetString(output.ToArray()));
            var argv = new[] { "/bin/echo", "one two", "a&b", "" };
            var attempt = (ns == "other" ? await browser.PrepareExecAsync(row, "app", argv, ct) :
                await browser.PrepareTerminalAsync(row, "app", argv, 80, 24, ct)).Review!;
            argv[1] = "changed";
            var opened = await attempt.StartAsync(true, ct);
            Assert.Equal(State.Ok, opened.State);
            await using var stream = opened.Stream!;
            Assert.Equal(ns == "forehold", stream.Terminal);
            Assert.Equal(3, await stream.ReadAsync(bytes, ct));
            Assert.Equal(stream.Terminal ? "tty" : "err", Encoding.UTF8.GetString(bytes, 0, 3));
            Assert.Equal(0, await stream.ReadAsync(bytes, ct));
            Assert.Equal(0, stream.ExitCode);
            Assert.Equal(State.Expired, (await attempt.StartAsync(true, ct)).State);
        }
        Assert.Equal(2, api.Commands.Count);
        Assert.All(api.Commands, argv => Assert.Equal(new[] { "/bin/echo", "one two", "a&b", "" }, argv));
        Assert.Contains(api.Requests, x => x.Contains("stdin=false&tty=false&stderr=true"));
    }

    [Fact]
    public async Task PortForwardReleasesListener()
    {
        await using var api = await NativeApi.StartAsync();
        await using var slot = new DesktopSlot(new());
        var session = await OpenAsync(slot, api);
        var choices = await session.ResolveAsync(new() { Kind = "Pod", Namespace = "other", Name = "web", Uid = "other-web" }, 80);
        var started = await session.StartForwardAsync(Assert.Single(choices.Choices), "127.0.0.1");
        Assert.Equal(State.Ok, started.State);
        Assert.Equal("127.0.0.1", started.Address);
        Assert.True(started.LocalPort > 0);
        Assert.Equal(State.Stopped, (await session.StopForwardAsync(started.Token)).State);
        using var listener = new TcpListener(IPAddress.Loopback, (int)started.LocalPort);
        listener.Start();
    }

    [Theory]
    [InlineData(410, State.Expired)]
    [InlineData(429, State.Throttled)]
    public async Task LegacyWatchEndsAfterErrorWithoutRelistOrRetry(int status, State expected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var api = await NativeApi.StartAsync();
        api.WatchStatus = status;
        await using var slot = new DesktopSlot(new());
        var session = await slot.CandidatesAsync(api.Admin);
        Assert.Equal(State.Ok, await session.ApproveAsync());
        var query = new Request { Operation = Operation.List, Version = "v1", Resource = "configmaps",
            Scope = Scope.Namespace, Namespace = "other" };
        query.WatchId = (await session.ReadAsync(query)).WatchId;
        query.Operation = Operation.Subscribe;
        await using var watch = session.SubscribeAsync(query, timeout.Token).GetAsyncEnumerator();
        Assert.True(await watch.MoveNextAsync());
        if (watch.Current.State == State.Ok) Assert.True(await watch.MoveNextAsync()); // Quiet-watch acknowledgement
        Assert.Equal(expected, watch.Current.State);
        Assert.False(await watch.MoveNextAsync());
        Assert.Collection(api.Requests, list => Assert.Contains("?limit=", list), watch => Assert.Contains("?watch=true", watch));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(513)]
    public async Task GoneResetsOnceAndAppendsEveryChunk(int count)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var api = await NativeApi.StartAsync();
        api.RelistCount = count;
        await using var slot = new DesktopSlot(new());
        var browser = ClusterBrowser.CreateDirect(new DirectClusterIO(await OpenAsync(slot, api)));
        var view = browser.Select(ResourceType.BuiltIns.Single(t => t.Resource == "configmaps"), "other");
        var original = await view.RowsAsync();
        Assert.Equal("stale", Assert.Single(original.Value!.Items).Name);
        int chunks = 0;
        await foreach (var update in view.WatchAsync(original.Value, timeout.Token))
        {
            Assert.False(original.IsCurrent);
            Assert.True(update.IsCurrent);
            Assert.Equal(Math.Min(++chunks * 256, count), update.Value!.Items.Length);
            Assert.DoesNotContain(update.Value.Items, x => x.Name == "stale");
            if (update.Value.Items.Length == count) break;
        }
        Assert.Equal(count == 0 ? 1 : 3, chunks);
        Assert.Equal(Enumerable.Range(0, count).Select(i => $"new-{i}"),
            (await view.RowsAsync()).Value!.Items.Select(x => x.Name));
    }
}
