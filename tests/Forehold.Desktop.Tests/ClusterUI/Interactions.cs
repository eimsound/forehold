using Forehold.Connections;
using Forehold.Desktop.Cluster;
using Fuju;
using Fuju.Testing;
using Xunit;
using KState = Forehold.Clusters.State;

namespace Forehold.Desktop.Tests.ClusterUI;

[Collection(nameof(DesktopScreenshotCollection))]
public sealed partial class Interactions : IDisposable
{
    readonly DirectoryInfo dir = Directory.CreateTempSubdirectory("forehold-k-");
    DesktopFiles Files => new(dir.FullName);
    static string? Shots => Environment.GetEnvironmentVariable("FOREHOLD_SCREENSHOTS");
#if FUJU_LINUX_TEST
    readonly Fuju.Linux.Typography.LinuxTextSystem? fonts = Shots == null ? null : new();
#endif
    public void Dispose()
    {
#if FUJU_LINUX_TEST
        fonts?.Dispose();
#endif
        dir.Delete(true);
    }

    UITest Mount(out Shell shell)
    {
        var ui = UITest.Mount(TestWindow(Files, () => throw new InvalidOperationException()), new TestOptions
        {
            ImageDecoder = new Fuju.Imaging.PngDecoder(),
#if FUJU_LINUX_TEST
            TextSystem = fonts,
#endif
        });
        var mounted = shell = ui.Find<Shell>();
        Wait(ui, () => mounted.Ready && !mounted.Connecting && mounted.OverviewBusy == null);
        return ui;
    }

    static void Wait(UITest ui, Func<bool> done)
    {
        ui.RunUntil(done, TimeSpan.FromSeconds(12));
        ui.RunUntilIdle();
    }

    static void Shot(UITest ui, string name)
    {
        if (Shots is not { Length: > 0 } path) return;
        Directory.CreateDirectory(path);
        ui.RunAnimations();
        ui.Capture().Save(Path.Combine(path, "cluster-" + name + ".png"));
    }

    static string Config(PodStreamFixture api, int count)
    {
        var file = api.Profile.LocalPath;
        var config = File.ReadAllText(file);
        File.WriteAllText(file, config[..config.IndexOf("contexts:", StringComparison.Ordinal)] +
            "contexts:\n- name: disabled\n  context: { cluster: fixture, user: absent }\n" +
            string.Concat(Enumerable.Range(0, count).Select(i =>
                $"- name: test-{i:D3}\n  context: {{cluster: fixture, user: example, namespace: demo}}\n")));
        return file;
    }

    [Fact]
    public void ImportManageAndConnectDirectly()
    {
        using var api = new PodStreamFixture(Path.Combine(dir.FullName, "config"));
        var path = Config(api, 145);
        var legacy = Profile.Create(path, "test-002");
        Files.Change(null, legacy);
        using var ui = Mount(out var s);
        ui.Click("welcome-import");
        ui.Type("config-path", path);
        ui.Click("preview");
        Wait(ui, () => !s.Previewing);
        Assert.Empty(s.FormError);
        Assert.Equal(146, s.Candidates.Length);
        Assert.InRange(ui.FindAll(n => n.TestIdentifier == "candidate-check").Count, 2, 50);
        ui.Click("select-all");
        Assert.Equal(144, s.CheckedCount);
        Shot(ui, "import");
        ui.Click("import-selected");
        Wait(ui, () => !s.Saving);
        Assert.Empty(s.FormError);
        Assert.Equal(145, Files.Load().Length);
        Assert.Equal("test-000", s.Target!.Context);
        ui.Click("manage");
        ui.Type("cluster-name", "Lab");
        ui.Click("save");
        Wait(ui, () => !s.Saving);
        Assert.Equal("Lab", Files.Load()[1].Label);
        Wait(ui, () => !s.Connecting && !s.Loading && !s.Filtering);
        Assert.Empty(s.Error);
        Assert.True(s.Browser!.Direct);
        ui.Click("session-details");
        ui.Expect("session-access").IsAbsent();
        ui.Press(Fuju.Key.Escape);
        ui.Click("manage");
        ui.Click("remove");
        ui.Click("confirm-remove");
        Wait(ui, () => !s.Saving && !s.Connecting && s.OverviewBusy == null);
        Assert.Equal(144, Files.Load().Length);
        Assert.Contains(legacy, Files.Load());
    }

    [Fact]
    public void ClusterSwitchRetainsDirectSessionUntilWorkspaceCloses()
    {
        using var api = new PodStreamFixture(Path.Combine(dir.FullName, "config"));
        var path = Config(api, 2);
        var first = Profile.ForTarget(new KubeconfigTarget(), path, "test-000");
        var second = Profile.ForTarget(new KubeconfigTarget(), path, "test-001");
        Files.Change(null, first);
        Files.Change(null, second);
        using var ui = Mount(out var s);
        Wait(ui, () => !s.Connecting && !s.Loading && !s.Filtering);
        Assert.Empty(s.Error);
        var browser = Assert.IsType<ClusterBrowser>(s.Browser);
        Assert.Equal("demo", s.ScopeName);
        ui.Expect("approve").IsAbsent();
        ui.Expect("grant-scale").IsAbsent();
        ui.Expect("disconnect").IsAbsent();
        Shot(ui, "connected");
        Assert.True(browser.Direct);
        Assert.False(browser.Lease.Lifetime.IsCancellationRequested);
        Assert.Equal(default, browser.Grants);
        Assert.Null(s.View);
        Assert.Equal(1, s.Readings[ResourceType.Pods].Summary!.Total);
        ui.Click("nav-Pod");
        Wait(ui, () => !s.Loading && !s.Filtering);
        Assert.Single(api.Requests, r => r.Contains("/pods?limit="));
        Assert.Equal("web-0", Assert.Single(s.KPage).Name);
        ui.Click("dock");
        ui.RunUntil(() => s.Activities.Length == 0);
        ui.FindByTestId("tasks-empty");
        ui.Click($"profile-{second.Id}");
        var next = s.LiveWorkspaces.Single(x => x.IsActiveWorkspace);
        Assert.Equal(second, next.Target);
        Wait(ui, () => next.Browser != null && next.OverviewBusy == null);
        Assert.Null(next.View);
        Assert.NotSame(browser, next.Browser);
        Assert.Equal(1, next.Readings[ResourceType.Pods].Summary!.Total);
        Assert.False(browser.Lease.Lifetime.IsCancellationRequested);
        ui.Click(ui.Within(next).FindByTestId($"profile-{first.Id}"));
        Assert.True(s.IsActiveWorkspace);
        Assert.Same(browser, s.Browser);
        Assert.Equal(ResourceType.Pods, s.View!.Type);
        ui.Click(ui.Within(s).FindByTestId($"profile-{first.Id}"));
        Assert.Null(s.View);
        CloseTab(ui, ui.Within(s).FindByTestId("workspace-1"));
        Wait(ui, () => !s.IsMounted);
        Assert.True(browser.Lease.Lifetime.IsCancellationRequested);
        Assert.Null(s.Browser);
        Assert.True(next.IsActiveWorkspace);
    }

    [Fact]
    public void RestoreClusterResourceAndScopeWithoutLoadingNamespaces()
    {
        using var api = new PodStreamFixture(Path.Combine(dir.FullName, "config"));
        Files.Change(null, api.Profile);
        using (var ui = Mount(out var shell))
        {
            ui.Click("nav-Pod");
            Idle(ui, shell);
            Wait(ui, () => api.Watching == 1);
            ui.Click("namespace");
            Wait(ui, () => !shell.NamespaceBusy);
            ui.Fill("namespace-input", "other");
            ui.Press(Fuju.Key.Enter);
            Idle(ui, shell);
            Wait(ui, () => api.Requests.Any(r => r.StartsWith("/api/v1/namespaces/other/pods?watch=true")));
            Assert.Equal("other", shell.ScopeName);
            Assert.True(ui.Await(shell.CloseAsync()));
        }
        api.Requests.Clear();
        using (var ui = Mount(out var shell))
        {
            Idle(ui, shell);
            Assert.Equal(ResourceType.Pods, shell.View!.Type);
            Assert.Equal("other", shell.View.Namespace);
            Wait(ui, () => api.Requests.Any(r => r.StartsWith("/api/v1/namespaces/other/pods?watch=true")));
            Assert.Single(api.Requests, r => r.StartsWith("/api/v1/namespaces/other/pods?limit="));
            Assert.DoesNotContain(api.Requests, r => r.Contains("/namespaces?") || r.Contains("/deployments?"));
            Assert.True(ui.Await(shell.CloseAsync()));
        }
    }

    [Fact]
    public void MissingNamespaceWaitsForExplicitSelectionBeforeListingPods()
    {
        using var api = new PodStreamFixture(Path.Combine(dir.FullName, "config"));
        var path = api.Profile.LocalPath;
        File.WriteAllText(path, File.ReadAllText(path).Replace(", namespace: demo", ""));
        Files.Change(null, api.Profile);
        using var ui = Mount(out var s);
        Wait(ui, () => !s.Connecting);
        Assert.False(s.Picking);
        Assert.Null(s.View);
        ui.Click("nav-Pod");
        Assert.True(s.Picking);
        Assert.Equal(ResourceType.Pods, s.PendingType);
        Assert.Null(s.View);
        ui.Type("namespace-input", "demo");
        ui.RunUntilIdle();
        Wait(ui, () => !s.NamespaceBusy);
        Assert.All(api.Requests, r => Assert.Contains("/namespaces?", r));
        ui.Click("use-ns");
        Wait(ui, () => api.Watching == 1 && !s.Filtering);
        Assert.Equal("web-0", Assert.Single(s.KPage).Name);
        Assert.Single(api.Requests, r => r.StartsWith("/api/v1/namespaces/demo/pods?limit="));
        Assert.Single(api.Requests, r => r.Contains("/pods?watch=true"));
        Assert.Single(api.Requests, r => r.Contains("/namespaces?"));
        Assert.True(ui.Await(s.CloseAsync()));
    }

    [Fact]
    public void RawBoundedPodTail()
    {
        var source = new Diagnostics.Instance("test", Guid.NewGuid(), "uid", "attempt");
        var snapshot = LogSnapshot.From(new(new(source, default, null, Diagnostics.Channel.Combined,
            new string('\n', 5000) + "password=private\r\n-----BEGIN key-----\nprivate", null)));
        Assert.True(snapshot.Truncated);
        Assert.Equal(2000, snapshot.Count);
        Assert.Equal("password=private", snapshot.GetText(snapshot.KeyAt(1997)));
        Assert.Equal("private", snapshot.GetText(snapshot.KeyAt(1999)));
    }

    sealed class EnvFactAttribute : FactAttribute
    {
        public EnvFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("FOREHOLD_KUBECONFIG") == null)
                Skip = "Requires an envtest kubeconfig.";
        }
    }

    [EnvFact]
    public void RestrictedClusterUI()
    {
        var profile = Profile.ForTarget(new KubeconfigTarget(), Environment.GetEnvironmentVariable("FOREHOLD_KUBECONFIG")!,
            Environment.GetEnvironmentVariable("FOREHOLD_LIMITED_CONTEXT")!);
        Files.Change(null, profile);
        using var ui = Mount(out var s);
        Wait(ui, () => !s.Connecting && !s.Loading && !s.Filtering);
        Assert.Empty(s.Error);
        Assert.Equal(default, s.Browser!.Grants);
        ui.Click("nav-Pod");
        Wait(ui, () => !s.Loading && !s.Filtering);
        Assert.Equal(ResourceType.Pods, s.View!.Type);
        Assert.Single(s.KPage);
        ui.Click("nav-overview");
        Wait(ui, () => s.Readings.ContainsKey(ResourceType.Pods));
        Shot(ui, "overview");
        ui.Click("nav-Pod");
        Wait(ui, () => !s.Loading && !s.Filtering);
        ui.Click("namespace");
        Wait(ui, () => !s.NamespaceBusy);
        Assert.Equal(KState.Denied, s.NamespaceResult!.State);
        Shot(ui, "namespace");
        ui.Click("use-ns");
        Wait(ui, () => !s.Loading && !s.Filtering);
        Assert.Empty(s.Error);
        ui.Click(ui.FindByText("web"));
        ui.Click("reread");
        Wait(ui, () => !s.Inspecting);
        Assert.Empty(s.DetailError);
        Assert.Equal(KState.Ok, s.DetailResult!.State);
        Shot(ui, "detail");
        ui.Click("nav-Deployment");
        Wait(ui, () => !s.Loading && !s.Filtering);
        Assert.Empty(s.Error);
        ui.Click(ui.FindByText("web"));
        ui.Click("k-Scale");
        Assert.Equal("web", s.CurrentItem!.Name);
        ui.Type("parameter", "3");
        ui.Click("preview-action");
        Wait(ui, () => !s.Inspecting);
        Assert.Empty(s.DetailError);
        Assert.Equal(3, s.Plan!.Server);
        Shot(ui, "scale");
        ui.Click("api-groups");
        Wait(ui, () => !s.DiscoverBusy);
        ui.Type("api-query", "forehold.test");
        ui.Click("api-forehold.test/v1");
        Wait(ui, () => !s.DiscoverBusy);
        ui.Click("api-Widget");
        Wait(ui, () => !s.Loading && !s.Filtering);
        Assert.Equal("sample", Assert.Single(s.KPage).Name);
        Shot(ui, "custom");
        ui.Type("k-filter", "sample");
        Wait(ui, () => !s.Filtering);
        ui.Click("lookup");
        Wait(ui, () => !s.Inspecting);
        Assert.Empty(s.DetailError);
        Assert.Equal("sample", s.CurrentItem!.Name);
        Assert.False(s.Snapshot!.IsCurrent);
        var lease = s.Browser.Lease;
        RetireOnlyWorkspace(ui);
        Assert.True(lease.Lifetime.IsCancellationRequested);
        Assert.Null(s.View);
    }
}
