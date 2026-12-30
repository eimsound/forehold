using System.Collections.Concurrent;
using System.Net;
using Forehold.Connections;
using Forehold.Runtime;
using Fuju;
using Fuju.Testing;
using Xunit;

namespace Forehold.Desktop.Tests.ConnectionUI;

[Collection(nameof(DesktopScreenshotCollection))]
public sealed class Connections : IDisposable
{
    readonly DirectoryInfo root = Directory.CreateTempSubdirectory("connections-");
    DesktopFiles Files => new(root.FullName);
    readonly ConcurrentQueue<string> calls = new();
    public void Dispose() => root.Delete(true);

    sealed class Api(ConcurrentQueue<string> calls, bool deny) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            calls.Enqueue(path);
            Assert.True(request.Method == HttpMethod.Get || request.Method == HttpMethod.Head);
            string body = path switch
            {
                "/_ping" => "",
                "/version" => """{"ApiVersion":"1.44"}""",
                "/v5.0.0/libpod/info" => """{"version":{"APIVersion":"5.2.0"}}""",
                "/v5.0.0/libpod/containers/json" => "[]",
                "/v1.44/containers/json" => """[{"Id":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","Names":["/one"],"Labels":{"com.docker.compose.project":"shop","com.docker.compose.service":"api"}}]""",
                _ => throw new InvalidDataException()
            };
            return Task.FromResult(new HttpResponseMessage(deny ? HttpStatusCode.Forbidden : HttpStatusCode.OK)
                { Content = new StringContent(body) });
        }
    }

    UITest Mount(out Shell shell, bool failFirst = false)
    {
        int count = 0;
        var ui = UITest.Mount(TestWindow(Files, () => new Api(calls, failFirst && ++count == 1)),
            new TestOptions { ImageDecoder = new Fuju.Imaging.PngDecoder() });
        var app = shell = ui.Find<Shell>();
        ui.RunUntil(() => app.Ready);
        ui.RunUntilIdle();
        return ui;
    }

    static void Idle(UITest ui, Shell shell)
    {
        ui.RunUntil(() => !shell.Saving && !shell.Connecting && !shell.Loading && !shell.Filtering);
        ui.RunUntilIdle();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SshAutoConnectsAndRetryIsScoped(bool podman)
    {
        if (OperatingSystem.IsWindows() && podman) return;
        using var ui = Mount(out var app, true);
        ui.Click("welcome-add");
        ui.Click("source-Ssh");
        if (podman) ui.Click("api-podman");
        ui.Type("address", "fixture");
        ui.Click("save");
        Assert.NotEmpty(app.FormError);
        Assert.Empty(Files.Load());
        ui.Type("user", "dev");
        if (podman) ui.Type("remote-socket", "/run/podman/podman.sock");
        ui.Type("alias", "dev");
        ui.Click("save");
        Idle(ui, app);
        var profile = Assert.Single(Files.Load());
        Assert.Equal("dev", profile.Label);
        Assert.Equal<ProfileTarget>(podman ? new PodmanSshTarget("fixture", "dev", 22, "/run/podman/podman.sock")
            : new DockerSshTarget("fixture", "dev", 22), profile.Target);
        Assert.Single(calls);
        Assert.Empty(app.Profiles);
        ui.Expect("connect").IsAbsent();
        ui.Expect("edit-connection").IsVisible();
        Assert.Null(app.Engine);
        Assert.NotEmpty(app.Error);
        ui.Click("retry-connection");
        Idle(ui, app);
        Assert.Empty(app.Error);
        var engine = app.Engine!;
        Assert.Equal(podman ? EngineKind.Podman : EngineKind.Docker, engine.Kind);
        Assert.Equal(profile, engine.Lease.Profile);
        Assert.True(engine.Lease.ReadOnly);
        Assert.Equal(podman, calls.All(c => c.Contains("/libpod/")));
        ui.Expect("engine-caption").HasText($"{engine.Kind} · {UiText.Words.ReadOnly}");
        ui.Expect("write-Pull").IsAbsent();
        RetireOnlyWorkspace(ui);
        ui.RunUntil(() => !app.IsMounted);
        Assert.True(engine.Lease.Lifetime.IsCancellationRequested);
        app = ui.Find<Shell>();
        ui.Click($"profile-{profile.Id}");
        ui.Click("manage");
        ui.Type("alias", "-renamed");
        ui.Click("save");
        Idle(ui, app);
        var renamed = Assert.Single(Files.Load());
        Assert.Equal(profile.Id, renamed.Id);
        Assert.Equal(profile.Target, renamed.Target);
        Assert.NotEqual(profile.Label, renamed.Label);
        ui.Click("settings");
        ChooseSetting(ui, UiText.Words.Connections);
        ui.Click($"remove-{profile.Id}");
        ui.Click("confirm-remove");
        Idle(ui, app);
        Assert.Empty(Files.Load());
    }

    [Fact]
    public void ContextImportIsVirtualAndRetainsReadOnlySocketProvenance()
    {
        if (OperatingSystem.IsWindows()) return;
        var path = Path.Combine(root.FullName, "contexts.json");
        File.WriteAllText(path, "[" + string.Join(",", Enumerable.Range(0, 500).Select(i =>
            $$$$"""{"Name":"colima-{{{{i}}}}","Endpoints":{"docker":{"Host":"unix:///tmp/fixture.sock"}}}""")) + "]");
        using var ui = Mount(out var app);
        ui.Click("welcome-add");
        ui.Click("source-Colima");
        ui.Click("import-metadata");
        ui.Type("metadata-path", path);
        ui.Click("metadata-preview");
        ui.RunUntil(() => ui.FindAll(n => n.TestIdentifier == "metadata-entry").Count > 0);
        var rows = ui.FindAll(n => n.TestIdentifier == "metadata-entry");
        Assert.InRange(rows.Count, 1, 60);
        ui.Click(rows.First());
        File.Delete(path);
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            ui.Expect("endpoint-read-only").IsAbsent();
        ui.Type("alias", "test");
        ui.Click("save");
        Idle(ui, app);
        var profile = Assert.Single(Files.Load());
        var entry = Assert.IsType<DiscoveredTarget>(profile.Target);
        Assert.Equal(EngineProvider.Colima, entry.Provider);
        Assert.Equal("test", profile.Label);
        Assert.NotEmpty(calls);
        Assert.Empty(app.Error);
        Assert.Equal(profile, app.Engine!.Lease.Profile);
        Assert.Equal("/tmp/fixture.sock", app.Engine.Lease.Endpoint);
        Assert.False(app.Engine.CanOperate);
        ui.Expect("engine-caption").HasText($"Docker · {UiText.Words.ReadOnly}");
        ChooseSection(ui, Section.Overview);
        ui.Expect("overview-access").HasText(UiText.Words.ReadOnly);
        ChooseSection(ui, Section.Projects);
        Idle(ui, app);
        ui.Click(ui.FindByText("shop"));
        ui.Expect("compose-editor").IsVisible();
        ui.Expect("write-Pull").IsAbsent();
        ui.Click("manage");
        ui.Click("save");
        Idle(ui, app);
        Assert.Equal(profile, app.Engine!.Lease.Profile);
        Assert.Equal(profile, Assert.Single(Files.Load()));
    }

    [Theory]
    [InlineData(EngineSource.LocalPodman, EngineProvider.PodmanMachine, "Podman · Unix")]
    [InlineData(EngineSource.DockerContext, EngineProvider.Unknown, "Docker · Unix")]
    public void UnixReaderAutomaticallyLoadsReadOnlyOverview(EngineSource source, EngineProvider provider, string caption)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;
        var path = Path.Combine(root.FullName, "engine.sock");
        using var server = new EngineUI.SocketFixture(path);
        Files.Change(null, Profile.ForTarget(new DiscoveredTarget(source, "fixture", "unix://" + path,
            provider, EnginePrivilege.Unknown)));
        using var ui = UITest.Mount(TestWindow(Files));
        var app = ui.Find<Shell>();
        ui.RunUntil(() => app.Ready);
        ui.Expect("remote-authorize").IsAbsent();
        Idle(ui, app);
        Assert.Empty(app.Error);
        Assert.True(app.Engine!.CanOperate);
        Assert.True(app.Engine.Lease.ReadOnly);
        ui.Expect("engine-caption").HasText(caption);
        ChooseSection(ui, Section.Overview);
        ui.Expect("overview-access").HasText(Expected("Direct access", "直接操作"));
        Assert.Equal(source == EngineSource.LocalPodman ? 2 : 3, server.Requests.Count);
        Assert.Empty(server.Writes);
    }

    [Theory]
    [InlineData("Pipe")]
    [InlineData("Tls")]
    [InlineData("Lima")]
    [InlineData("PodmanMachine")]
    public void SaveAndReloadConnectsOnlySupportedEngines(string source)
    {
        if (OperatingSystem.IsWindows() && source == "Lima") return;
        var expectedSupported = source switch
        {
            "Pipe" => OperatingSystem.IsWindows(),
            "Tls" => true,
            "Lima" or "PodmanMachine" => OperatingSystem.IsLinux() || OperatingSystem.IsMacOS(),
            _ => throw new ArgumentOutOfRangeException(nameof(source))
        };
        void AssertConnection(Shell app)
        {
            if (expectedSupported)
            {
                Assert.Empty(app.Error);
                Assert.NotNull(app.Engine);
            }
            else
            {
                Assert.Equal(UiText.Words.Unsupported, app.Error);
                Assert.Null(app.Engine);
                Assert.Empty(calls);
            }
        }

        var file = Path.Combine(root.FullName, "absent");
        var profile = Profile.ForTarget(new SocketTarget(SocketKind.Node), file);
        using (var ui = Mount(out var app))
        {
            ui.Click("welcome-add");
            ui.Click("source-" + source);
            switch (source)
            {
                case "Pipe": ui.Type("address", "npipe:////./pipe/docker_engine"); break;
                case "Tls":
                    ui.Click("api-podman");
                    ui.Type("address", "https://fixture:2376");
                    foreach (var id in new[] { "ca", "certificate", "key" }) ui.Type(id, file);
                    break;
                case "Lima": ui.Type("address", "unix:///tmp/fixture.sock"); break;
                default: ui.Type("address", "ssh://dev@fixture:22/run/user/42/podman/podman.sock"); break;
            }
            if (source != "Lima") ui.Expect("endpoint-policy").ContainsText(Expected("engine host", "引擎主机"));
            ui.Click("save");
            Idle(ui, app);
            Assert.Empty(app.FormError);
            AssertConnection(app);
            Files.Change(null, profile);
        }
        using (var ui = Mount(out var app))
        {
            Assert.Equal(2, app.Environments.Length);
            Assert.Empty(app.Profiles);
            Assert.True(source switch
            {
                "Pipe" => app.Target!.Target is PipeTarget { Kind: SocketKind.Docker, Name: "docker_engine" },
                "Tls" => app.Target!.Target is TlsTarget { Kind: SocketKind.Podman },
                "Lima" => app.Target!.Target is DiscoveredTarget { Provider: EngineProvider.Lima },
                _ => app.Target!.Target is DiscoveredTarget { Provider: EngineProvider.PodmanMachine }
            });
            Idle(ui, app);
            AssertConnection(app);
            var reads = calls.Count;
            ui.Click($"profile-{profile.Id}");
            ui.Expect("connect").IsAbsent();
            ui.Click("settings");
            ChooseSetting(ui, UiText.Words.Connections);
            ui.Click($"edit-{profile.Id}");
            ui.Click("native-cancel");
            Assert.Equal(reads, calls.Count);
        }
    }

    sealed class Pending : HttpMessageHandler
    {
        public TaskCompletionSource<CancellationToken> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Started.TrySetResult(token);
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException();
        }
    }

    [Fact]
    public void OpeningCannotFollowSelectionToNode()
    {
        var remote = Profile.ForTarget(new DockerSshTarget("fixture", "dev", 22));
        var node = Profile.ForTarget(new SocketTarget(SocketKind.Node), Path.Combine(root.FullName, "unused"));
        Files.Change(null, remote);
        Files.Change(null, node);
        using var pending = new Pending();
        using var ui = UITest.Mount(TestWindow(Files, () => pending),
            new TestOptions { ImageDecoder = new Fuju.Imaging.PngDecoder() });
        var app = ui.Find<Shell>();
        ui.RunUntil(() => app.Ready);
        ui.Expect("connecting").IsVisible();
        ui.Expect("retry-connection").IsAbsent();
        var token = ui.Await(pending.Started.Task);
        ui.Click($"profile-{node.Id}");
        ui.RunUntil(() => token.IsCancellationRequested);
        ui.RunUntilIdle();
        Assert.Equal(node, app.Target);
        Assert.False(app.Connecting);
        Assert.Null(app.Engine);
        Assert.Null(app.NativeLease);
        ui.Expect("connect").IsAbsent();
        ui.Expect("remote-authorize").IsAbsent();
    }

    [Fact]
    public void NativeActivityAndSwitchUseExactLease()
    {
        if (OperatingSystem.IsWindows()) return;
        var file = Path.Combine(root.FullName, "unused");
        var native = Profile.ForTarget(new SocketTarget(SocketKind.Containerd), file, preferredNamespace: "test");
        var remote = Profile.ForTarget(new DockerSshTarget("fixture", "dev", 22), label: "dev");
        var kube = Profile.ForTarget(new KubeconfigTarget(), file, "dev");
        Files.Change(null, native);
        Files.Change(null, remote);
        Files.Change(null, kube);
        using var ui = Mount(out var app);
        Assert.Empty(app.Profiles);
        bool hold = false;
        var blocked = new TaskCompletionSource<(int, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        app.NativeCliFixture = (_, _, _, token) => hold ? blocked.Task.WaitAsync(token) : Task.FromResult((0, ""));
        ui.Click("native-nerdctl");
        ui.Type("native-tool", "/fixture/nerdctl");
        ui.Click("native-review");
        ui.Click("native-authorize");
        ui.RunUntil(() => app.NativeConnected);
        ui.Click("dock");
        var lease = app.NativeLease!;
        ui.RunUntil(() => app.Activities.Length == 0);
        ui.FindByTestId("tasks-empty");
        hold = true;
        ui.Click("native-refresh");
        ui.RunUntil(() => app.Activities.Length > 0);
        Assert.All(app.Activities, t => Assert.Equal(lease.Generation, t.Generation));
        ui.Click($"profile-{remote.Id}");
        Assert.True(lease.Lifetime.IsCancellationRequested);
        Assert.Empty(app.Activities);
        Assert.Null(app.NativeLease);
        Idle(ui, app);
        Assert.Equal(remote, app.Engine!.Lease.Profile);
        ui.Click($"profile-{kube.Id}");
        ui.Click("manage");
        ui.Type("cluster-name", "cluster");
        ui.Click("save");
        Idle(ui, app);
        Assert.Contains(native, app.Environments);
        Assert.Contains(remote, app.Environments);
        Assert.Equal(3, calls.Count);
    }

    [Fact]
    public void PassiveTcpNeedsExplicitMatchingTls()
    {
        var entry = new DiscoveredTarget(EngineSource.DockerContext, "kiri", "tcp://vm:2376",
            EngineProvider.Kiri, EnginePrivilege.Unknown);
        Files.Change(null, Profile.ForTarget(entry));
        using var ui = Mount(out var app);
        ui.Click("retry-connection");
        Assert.Empty(calls);
        ui.Click("edit-connection");
        ui.Expect("endpoint-policy").ContainsText(Expected("engine host", "引擎主机"));
        var file = Path.Combine(root.FullName, "absent");
        foreach (var id in new[] { "ca", "certificate", "key" }) ui.Type(id, file);
        ui.Click("save");
        Idle(ui, app);
        var configured = Assert.IsType<DiscoveredTarget>(Assert.Single(Files.Load()).Target);
        Assert.Equal(new TlsTarget("https://vm:2376", file, file, file) { Kind = SocketKind.Docker }, configured.Tls);
        Assert.NotEmpty(calls);
        Assert.Empty(app.Error);
        Assert.Equal(configured, app.Engine!.Lease.Profile.Target);
        Assert.Equal("https://vm:2376", app.Engine.Lease.Endpoint);
        ui.Expect("engine-caption").HasText($"Docker · {UiText.Words.ReadOnly}");
    }

    [Fact]
    public void MetadataKeepsAuthorityAndRejectsAmbiguity()
    {
        var path = Path.Combine(root.FullName, "data.json");
        File.WriteAllText(path, """
            [{"Name":"podman-machine-dev","URI":"ssh://dev@fixture/run/user/42/podman/podman.sock"}]
            """);
        var entry = Assert.Single(Shell.Metadata(path, SocketKind.Podman));
        Assert.Equal(42u, entry.Uid);
        Assert.Equal(EnginePrivilege.Rootless, entry.Privilege);
        Assert.Equal(EngineProvider.PodmanMachine, entry.Provider);
        foreach (var input in new[]
        {
            """[{"Name":"ok","URI":"ssh://dev@fixture/run/p.sock"},{"Name":"bad","URI":"ssh://user:secret@host/run/p.sock"}]""",
            """[{"Name":"dev","URI":"unix:///tmp/a","URI":"unix:///tmp/b"}]""",
            """[{"Name":"dev","URI":"unix:///tmp/%E2%80%AE.sock"}]""",
            """[{"Name":"dev","URI":"http://host:2375"}]"""
        })
        {
            File.WriteAllText(path, input);
            var error = Record.Exception(() => Shell.Metadata(path, SocketKind.Podman));
            Assert.True(error is System.Text.Json.JsonException or ArgumentException or InvalidDataException);
        }
        Assert.Throws<ArgumentException>(() => Shell.Metadata("//not-local/file", SocketKind.Docker));
        Assert.Empty(Files.Load());
    }
}
