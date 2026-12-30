using System.Net;
using Forehold.Application;
using Forehold.Clusters;
using Forehold.Connections;
using Forehold.Desktop.Cluster;
using Forehold.Diagnostics;
using Fuju;
using Fuju.Testing;
using Fuju.Accessibility;
using Xunit;
using static Fuju.UI;
using Container = Forehold.Clusters.Container;
using State = Forehold.Clusters.State;

namespace Forehold.Desktop.Tests.Compare;

[Collection(nameof(DesktopScreenshotCollection))]
public sealed class ComparisonTests : IDisposable
{
    readonly DirectoryInfo dir = Directory.CreateTempSubdirectory("compare-");
    public void Dispose() => dir.Delete(true);

    sealed class EngineApi : HttpMessageHandler
    {
        internal int Calls;
        internal string Started = "2026-01-01T01:02:03Z";
        internal static readonly string Id = new('f', 64);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            string text = request.RequestUri!.AbsolutePath switch
            {
                "/_ping" => "",
                "/version" => """{"ApiVersion":"1.45"}""",
                "/v1.45/containers/json" => $$"""[{"Id":"{{Id}}","Names":["/worker"],"Image":"same:v1","State":"running"}]""",
                var path when path.EndsWith("/json") => $$$"""
                    {"Id":"{{{Id}}}","Name":"/worker","Config":{"Image":"same:v1","Env":["API_TOKEN=private-value"]},
                     "State":{"Status":"running","StartedAt":"{{{Started}}}"},
                     "Mounts":[{"Type":"bind","Destination":"/data","Source":"/private-source","RW":false}],
                     "ImageManifestDescriptor":{"mediaType":"application/vnd.oci.image.manifest.v1+json",
                     "digest":"sha256:{{{Id}}}","platform":{"os":"linux","architecture":"arm","variant":"v7"}},
                     "NetworkSettings":{"Ports":{"80/tcp":[{"HostIp":"127.0.0.1","HostPort":"8080"}]}} }
                    """,
                _ => throw new InvalidOperationException()
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(text) });
        }
    }

    sealed class ClusterApi(SessionLease lease) : IClusterIO
    {
        public SessionLease Lease => lease;
        internal int Reads, Logs;
        internal long Restart = 1;
        public Task<Reply> ReadAsync(Request request)
        {
            Reads++;
            var row = new Forehold.Clusters.Row
            {
                Name = "sample", Namespace = "demo", Node = "node-a", Uid = "uid", Revision = "12",
                Containers =
                {
                    new Container
                    {
                        Name = "main", Image = "same:v1", ImageId = "sha256:" + EngineApi.Id,
                        RuntimeId = "containerd://attempt-" + Restart, Restarts = Restart,
                        EnvironmentKnown = true, MountsKnown = true, PortsKnown = true,
                        HostPorts = { new HostPort { Address = "127.0.0.1", Published = 8080, Target = 80, Protocol = "tcp" } },
                        Mounts = { new VolumeMount { Name = "cache", Target = "/data", ReadOnly = true } }
                    }
                }
            };
            for (int i = 0; i < 256; i++)
            {
                row.Containers[0].Environment.Add("VAR_" + i);
                row.Containers.Add(new Container { Name = "init-" + i, Init = true, Restarts = 0 });
            }
            return Task.FromResult(new Reply { State = State.Ok, Rows = { row } });
        }

        public Task<(State, LogEntry?)> LogsAsync(PodSnapshot snapshot, bool previous)
        {
            Logs++;
            return Task.FromResult<(State, LogEntry?)>((State.Ok, new(snapshot.Overview.Evidence.Source,
                DateTimeOffset.UtcNow, null, Channel.Combined, previous ? "previous" :
                    "omit\nready\nsecret: private-value\nA=private-value\n" + new string('x', 257), null)));
        }
        public Task<Reply> PreviewAsync(Reference source, int replicas) => throw new NotSupportedException();
        public Task<Reply> ConfirmAsync(string ticket, bool zero) => throw new NotSupportedException();
        public Task<Reply> ResolveAsync(Reference source, uint port) => throw new NotSupportedException();
        public Task<Reply> StartAsync(Choice choice, uint local) => throw new NotSupportedException();
        public Task<Reply> StopAsync(string ticket) => throw new NotSupportedException();
    }

    [Fact]
    public void SharedMountedShellsOnlyUseExplicitReadsAndExpireIndependently()
    {
        var files = new DesktopFiles(dir.FullName);
        var docker = Profile.ForTarget(new SocketTarget(SocketKind.Docker), Path.Combine(dir.FullName, "test.sock"));
        var kube = Profile.ForTarget(new KubeconfigTarget(), Path.Combine(dir.FullName, "fixture"), "demo");
        files.Change(null, docker);
        files.Change(null, kube);
        using var session = new Session();
        using var api = new EngineApi();
        var io = new ClusterApi(session.Activate(kube, "fixture", "cluster", "pin"));
        var engine = new Shell(files, () => api, new(), Language);
        var pods = new Shell(files, null, new(), Language) { Ready = true, Target = kube, Environments = [docker, kube] };
        var second = new Signal<bool>(false);
        var mounted = new Signal<bool>(true);
#if FUJU_LINUX_TEST
        var output = Environment.GetEnvironmentVariable("FOREHOLD_SCREENSHOTS");
        using var fonts = output == null ? null : new Fuju.Linux.Typography.LinuxTextSystem();
#endif
        using var ui = UITest.Mount(new Window("Fixture", new Size(1320, 820), () =>
            Column(Show(() => mounted.Value, () => engine.Grow().Visible(() => !second.Value)),
                pods.Grow().Visible(() => second.Value))), new TestOptions
                {
                    ImageDecoder = new Fuju.Imaging.PngDecoder(),
#if FUJU_LINUX_TEST
                    TextSystem = fonts,
#endif
                });
        ui.RunUntil(() => pods.Ready && engine.Ready);
        ui.RunUntil(() => !pods.Connecting);
        pods.ActivateBrowser(ClusterBrowser.CreateDirect(io, TimeProvider.System), "");
        ui.RunUntilIdle();
        void Click(string id) => ui.Click(ui.FindAll(n => n.TestIdentifier == id && n.IsEffectivelyVisible).First());
        ViewContainers(ui, engine);
        ui.RunUntil(() => engine.Page.Length > 0);
        ui.Click(ui.FindByText("worker"));
        Click("tab-Evidence");
        ui.RunUntil(() => !engine.Inspecting);
        ui.Click(ui.FindByRole(SemanticRole.Button, Expected("Compare containers", "对比容器")));
        Click("compare-pin-0");
        var pins = ComparePins.For(files);
        var a = Assert.IsType<ComparePin>(pins[0]);
        Assert.Null(ComparePins.For(new DesktopFiles(dir.FullName))[0]);
        Assert.Equal("linux/arm/v7", a.Evidence.Digest!.Platform);
        Assert.Equal("API_TOKEN", Assert.Single(a.Evidence.EnvironmentKeys!));
        Assert.Equal("/private-source", Assert.Single(a.Evidence.Mounts!).Source);
        Assert.Equal(4, api.Calls);
        Click("compare-close");
        second.Value = true;
        ui.RunUntilIdle();
        Click("nav-Pod");
        ui.Type("namespace-input", "demo");
        Click("use-ns");
        ui.RunUntil(() => !pods.Loading && !pods.Filtering);
        ui.Click(ui.FindByText("sample"));
        Click("k-Logs");
        Click("current-log");
        ui.RunUntil(() => !pods.Inspecting);
        Click("k-Summary");
        ui.Click(ui.FindByRole(SemanticRole.Button, Expected("Compare containers", "对比容器")));
        Assert.InRange(ui.FindAll(n => n.TestIdentifier == "compare-choice").Count, 1, 20);
        Click("compare-pin-1");
        var b = Assert.IsType<ComparePin>(pins[1]);
        Assert.Equal("main", b.Container);
        Assert.Equal("containerd://attempt-1", b.Source.ContainerInstanceId);
        Assert.Equal(256, b.Evidence.EnvironmentKeys!.Count);
        Assert.Contains("ready", b.Excerpt);
        Assert.DoesNotContain("omit", b.Excerpt);
        Assert.Contains("private-value", b.Excerpt);
        Assert.Equal("sha256:" + EngineApi.Id, b.ImageId);
        Assert.Null(b.Evidence.Digest);
        Assert.Equal($"{kube.Id}/node/node-a", Assert.Single(b.Evidence.Ports!).HostScope);
        Assert.Equal($"{kube.Id}/pod/uid", Assert.Single(b.Evidence.Mounts!).HostScope);
        var rows = Shell.CompareRows(a, b).ToArray();
        Assert.Contains(rows, r => r.Label == UiText.Words.Digest && r.Result == UiText.Words.Unknown);
        Assert.Contains(rows, r => r.Result == Expected("A only", "仅 A") && r.A.Contains("8080"));
        Assert.Contains(rows, r => r.A == a.Source.Generation.ToString() && r.B == b.Source.Generation.ToString());
        Assert.Contains(rows, r => r.A.Contains("API_TOKEN=private-value"));
        Assert.Contains(rows, r => r.A.Contains("/private-source"));
        Assert.InRange(ui.FindAll(n => n.TestIdentifier == "compare-row").Count, 2, 60);
        Assert.Equal((4, 2, 1), (api.Calls, io.Reads, io.Logs));

        ui.Window.Resize(new Size(800, 560), 1);
        ui.RunUntilIdle();
#if FUJU_LINUX_TEST
        if (output != null)
        {
            Directory.CreateDirectory(output);
            ui.RunAnimations();
            ui.Capture().Save(Path.Combine(output, $"compare-{Language}.png"));
        }
#endif
        Click("compare-different");
        ui.Fill("compare-filter", Expected("Host scope", "主机范围"));
        ui.ExpectText(Expected("Different host scopes", "主机范围不同")).IsVisible();
        ui.Fill("compare-filter", "8080");
        Assert.InRange(ui.FindAll(n => n.TestIdentifier == "compare-row").Count, 1, 2);
        Click("compare-uncertain");
        ui.Expect("compare-row").IsAbsent();
        ui.Fill("compare-filter", "");
        Assert.NotEmpty(ui.FindAll(n => n.TestIdentifier == "compare-row"));
        Assert.Equal((4, 2, 1), (api.Calls, io.Reads, io.Logs));
        mounted.Value = false;
        ui.RunUntil(() => pins[0] == null);
        Assert.Same(b, pins[1]);
        Assert.Empty(ui.FindAllContainingText("linux/arm/v7"));
        var choices = ui.FindAll(n => n.TestIdentifier == "compare-pin-0");
        ui.Click(choices[1]);
        var init = pins[0];
        Assert.Equal("init-0/0", init!.Source.ContainerInstanceId);
        Assert.Null(init.Excerpt);
        Assert.Same(b, pins[1]);
        Click("compare-close");
        io.Restart++;
        Click("reread");
        ui.RunUntil(() => !pods.Inspecting);
        Assert.Null(pins[1]);
        Assert.Same(init, pins[0]);
        ui.Click(ui.FindByRole(SemanticRole.Button, Expected("Compare containers", "对比容器")));
        Click("compare-pin-1");
        Assert.Null(pins[1]!.Excerpt);
        var fresh = pins[1];
        Click("compare-close");
        Click("k-close");
        ui.Click(ui.FindByText("sample"));
        Click("compare");
        Assert.False(ui.FindAll(n => n.TestIdentifier == "compare-pin-0").First().IsEffectivelyEnabled);
        Assert.Same(fresh, pins[1]);
        session.Dispose();
        Assert.Null(pins[1]);
        ui.RunUntil(() => !pods.Saving);
        ui.Expect("compare-row").IsAbsent();
        Assert.Equal((4, 3, 1), (api.Calls, io.Reads, io.Logs));
    }

    [Fact]
    public void EnginePinsExpireOnAttemptChangeAndDisconnect()
    {
        using var api = new EngineApi();
        var files = new DesktopFiles(dir.FullName);
        files.Change(null, Profile.ForTarget(new SocketTarget(SocketKind.Docker), Path.Combine(dir.FullName, "test.sock")));
        using var ui = UITest.Mount(TestWindow(files, () => api),
            new TestOptions { ImageDecoder = new Fuju.Imaging.PngDecoder() });
        var shell = ui.Find<Shell>();
        ui.RunUntil(() => shell.Ready);
        ViewContainers(ui, shell);
        ui.RunUntil(() => shell.Page.Length > 0);
        void Inspect()
        {
            ui.Click(ui.Within("table").FindByText("worker"));
            ui.Click("tab-Evidence");
            ui.RunUntil(() => !shell.Inspecting);
            ui.Click("compare");
        }
        var pins = ComparePins.For(files);
        Inspect();
        ui.Click("compare-pin-0");
        Assert.NotNull(pins[0]);
        ui.Click("compare-close");
        ui.Click("close-detail");
        api.Started = "2026-01-01T01:08:03Z";
        Inspect();
        Assert.Null(pins[0]);
        ui.Click("compare-pin-1");
        Assert.EndsWith(api.Started, pins[1]!.Source.ContainerInstanceId);
        ui.Click("compare-clear-1");
        Assert.Null(pins[1]);
        ui.Click("compare-pin-1");
        ui.Press(Key.Escape);
        RetireOnlyWorkspace(ui);
        Assert.Null(pins[1]);
        Assert.Equal(5, api.Calls);
    }

    [Fact]
    public void HostScopeVerdictRequiresTwoPinsAndKnownHostsForEquality()
    {
        var evidence = new Evidence(new("profile", Guid.NewGuid(), "a", "a/start"), null, null, null, null, null);
        var pin = new ComparePin(evidence, default, "pod", 0, Container: "worker", Node: "one");
        var unknown = pin with { Node = null };
        Shell.CompareRow Host(ComparePin? left, ComparePin? right) => Shell.CompareRows(left, right)
            .Single(r => r.Label == Expected("Host scope", "主机范围"));

        Assert.Null(Host(null, pin).Verdict);
        Assert.Null(Host(pin, null).Verdict);
        Assert.Equal(Match.Unknown, Host(unknown, pin).Verdict);
        Assert.Equal(Match.Unknown, Host(pin, unknown).Verdict);
        Assert.Equal(Match.Unknown, Host(unknown, unknown).Verdict);
        Assert.Equal(Match.Equal, Host(pin, pin).Verdict);
        Assert.Equal(Match.Different, Host(pin, pin with { Node = "two" }).Verdict);
    }

    [Fact]
    public void DigestNeedsTheSameKindAndPlatformAndUnknownCollectionsStayUnknown()
    {
        var digest = new ImageDigest(DigestKind.Manifest, "sha256:" + EngineApi.Id, "linux/arm/v7");
        var a = new Evidence(new("profile", Guid.NewGuid(), "a", "a/start"), digest, "app:v1",
            ["PATH", "Path"], [], []);
        var b = a with { Source = new("another", Guid.NewGuid(), "b", "b/start"), EnvironmentKeys = null };
        ComparePin Pin(Evidence evidence) => ComparePin.FromEngine(evidence, DateTimeOffset.UnixEpoch)!;
        string Result(ImageDigest? other) => Shell.CompareRows(Pin(a), Pin(b with { Digest = other }))
            .Single(r => r.Label == UiText.Words.Digest).Result;
        Assert.Equal(Expected("Equal", "相同"), Result(digest));
        Assert.Equal(Expected("Different", "不同"), Result(digest with { Value = "sha256:" + new string('e', 64) }));
        Assert.Equal(Expected("Incompatible", "不可比"), Result(digest with { Platform = "linux/arm/v6" }));
        Assert.Equal(Expected("Incompatible", "不可比"), Result(digest with { Kind = DigestKind.Index }));
        Assert.Equal(UiText.Words.Unknown, Result(digest with { Platform = null }));
        Assert.Equal(UiText.Words.Unknown, Result(null));
        Assert.Contains(Shell.CompareRows(Pin(a), Pin(b)), r => r.Label == UiText.Words.Environment &&
            r.A == "Unread" && r.Result == UiText.Words.Unknown);
        var unsafeFields = Pin(a with { Tag = "https://user:pass@example", EnvironmentKeys = ["TOKEN=private"],
            Mounts = [new Mount("profile", "bind", "/private-source", "/app", false)] });
        Assert.Equal("/private-source", Assert.Single(unsafeFields.Evidence.Mounts!).Source);
        Assert.Null(ComparePin.FromEngine(a with { Source = new("profile", Guid.NewGuid(), "a", "a") }, default));
    }

    sealed class Clock : TimeProvider
    {
        internal long Time;
        public override long GetTimestamp() => Time;
    }

    [Fact]
    public async Task OnlyFreshCachedMatchingCurrentAttemptsCanSupplyExcerpts()
    {
        using var session = new Session();
        var profile = Profile.ForTarget(new KubeconfigTarget(), Path.Combine(dir.FullName, "fixture"), "demo");
        var io = new ClusterApi(session.Activate(profile, "fixture", "cluster", "pin"));
        var clock = new Clock();
        var browser = ClusterBrowser.CreateDirect(io, clock);
        var view = browser.Select(ResourceType.Pods, "demo");
        var item = Assert.Single((await view.RowsAsync()).Value!.Items);
        var c = item.Data.Containers[0];
        ComparePin? Project(Container selected) => ComparePin.FromPod(item, selected, io.Lease, default, default);
        Assert.Null(Project(c.Clone()));
        var first = Project(c)!;
        var init = Project(item.Data.Containers[1])!;
        Assert.True(init.Init);
        Assert.Equal("init-0/0", init.Source.ContainerInstanceId);
        Assert.False(ComparePin.HasAttempt(new Container { Name = "app" }));
        Assert.Null(view.CompareExcerpt(item, c.Name, first.Source));
        await view.LogsAsync(item, c.Name, previous: true);
        Assert.Null(view.CompareExcerpt(item, c.Name, first.Source));
        await view.LogsAsync(item, c.Name);
        Assert.Null(view.CompareExcerpt(item, c.Name, init.Source));
        Assert.Null(view.CompareExcerpt(item, init.Container!, first.Source));
        Assert.NotNull(view.CompareExcerpt(item, c.Name, first.Source));
        clock.Time += clock.TimestampFrequency * 90;
        Assert.Null(view.CompareExcerpt(item, c.Name, first.Source));
        session.Invalidate(io.Lease);
        Assert.ThrowsAny<OperationCanceledException>(() => Project(c));
        Assert.Equal((1, 2), (io.Reads, io.Logs));
    }
}
