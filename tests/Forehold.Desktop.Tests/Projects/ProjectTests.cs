using System.Collections.Concurrent;
using System.Net;
using Forehold.Application;
using Forehold.Connections;
using Forehold.Diagnostics;
using Fuju;
using Fuju.Fluent;
using Fuju.Testing;
using Xunit;

namespace Forehold.Desktop.Tests.Projects;

[Collection(nameof(DesktopScreenshotCollection))]
public sealed class ProjectTests : IDisposable
{
    readonly DirectoryInfo directory = Directory.CreateTempSubdirectory();
    readonly Api api = new();
    Shell shell = null!;
#if FUJU_LINUX_TEST
    readonly Fuju.Linux.Typography.LinuxTextSystem? fonts =
        Environment.GetEnvironmentVariable("FOREHOLD_SCREENSHOTS") == null ? null : new();
#endif

    public void Dispose()
    {
#if FUJU_LINUX_TEST
        fonts?.Dispose();
#endif
        directory.Delete(true);
        api.Dispose();
    }

    UITest Connect()
    {
        var files = new DesktopFiles(directory.FullName);
        files.Change(null, Profile.ForTarget(new SocketTarget(SocketKind.Docker),
            Path.Combine(directory.FullName, "fixture.sock"), label: "Workshop"));
        var ui = UITest.Mount(TestWindow(files, () => api), new TestOptions
        {
            ImageDecoder = new Fuju.Imaging.PngDecoder(),
#if FUJU_LINUX_TEST
            TextSystem = fonts,
#endif
        });
        shell = ui.Find<Shell>();
        ui.RunUntil(() => shell.Ready);
        ViewContainers(ui, shell);
        Assert.Equal(3, api.Calls.Count);
        return ui;
    }

    static void Capture(UITest ui, string name)
    {
        if (Environment.GetEnvironmentVariable("FOREHOLD_SCREENSHOTS") is not { Length: > 0 } path) return;
        Directory.CreateDirectory(path);
        ui.RunUntil(() => ui.FindAll<ImageNode>().All(n => n.LoadState == ImageLoadState.Loaded));
        ui.RunAnimations();
        ui.Capture().Save(Path.Combine(path, $"projects-{name}.png"));
    }

    void Loaded(UITest ui)
    {
        ui.RunUntil(() => !shell.Connecting && !shell.Loading && !shell.Filtering);
        ui.RunUntilIdle();
        Assert.Empty(shell.Error);
    }

    void Click(UITest ui, string id)
    {
        ui.Click(id);
        Loaded(ui);
    }

    void Search(UITest ui, string query)
    {
        ui.Click("filter");
        ui.PressShortcut('a');
        ui.Press(Key.FromNamed(NamedKey.Delete));
        ui.Type("filter", query);
        Loaded(ui);
        Assert.Equal(query, shell.Query);
    }

    [Fact]
    public void RangesRespectHostProtocolAndNeverPromoteTargets()
    {
        var source = new Instance("profile", Guid.NewGuid(), "row", "row");
        var item = new EngineRow(source, [], null, null, null, null, null,
            [new("::", 7000, 9000, "tcp,udp", 4)]) { ExposedPorts = [new(5000, "udp", 10)] };
        var inventory = new Inventory([new ResourceRow("row", ["name", "running"], container: item)], DateTime.Now);
        ResourceRow[] Filter(string q) => inventory.Filter(q, TableViewSort.None, Section.Containers, InventoryFilter.All, default).Rows;
        Assert.Single(Filter("5007"));
        Assert.Single(Filter("9002"));
        Assert.Single(Filter("host:7003/udp"));
        Assert.Empty(Filter("host:7003/sctp"));
        Assert.Empty(Filter("host:7004"));
        Assert.Empty(Filter("host:7000/"));
        Assert.Empty(Filter("host:5007"));
        Assert.Empty(Filter("host:9002"));
    }

    [Fact]
    public void InspectShowsUnpublishedPortWithoutCreatingAHostBinding()
    {
        using var ui = Connect();
        ui.Click(ui.FindByText("runner"));
        ui.Click("tab-Evidence");
        ui.RunUntil(() => !shell.Inspecting);
        Assert.Empty(shell.DetailError);
        Assert.Contains(shell.Facts, f => f.Value == "5353/udp" && f.Label == Expected("Exposed only", "仅容器内"));
        Assert.DoesNotContain(shell.Facts, f => f.Label == UiText.Words.PublishedAt);
        ui.Click("inspect-switch");
        var json = ui.Find<Fuju.Editor.CodeEditorNode>().Document.Text;
        Assert.Contains("ExposedPorts", json);
        Assert.Contains("5353", json);
        Assert.DoesNotContain("hidden", json);
        Assert.Equal(4, api.Calls.Count);
    }

    [Fact]
    public void LeavingProjectsCancelsPendingReadBeforeVolumeRequest()
    {
        api.Hold = true;
        using var ui = Connect();
        ChooseSection(ui, Section.Projects);
        Loaded(ui);
        ui.Click("project-assets");
        ui.RunUntil(() => api.Calls.Count == 4);
        ChooseSection(ui, Section.Containers);
        Loaded(ui);
        ui.RunUntil(() => api.Cancelled);
        Assert.Equal(5, shell.Page.Count(r => r.Container != null));
        Assert.Equal(4, api.Calls.Count);
        Assert.Equal(Section.Containers, shell.Area);
        Assert.Null(shell.Data!.Scan);
    }

    [Fact]
    public void ContainerAndHostFiltersUseSeparatePortEvidence()
    {
        using var ui = Connect();
        Click(ui, "group-projects");
        Search(ui, "5353");
        Assert.Equal(2, shell.Count);
        var exposed = shell.Page.Single(r => r.Cells[0] == "runner");
        Assert.Equal(Inventory.Unknown, exposed.Cells[2]);
        Assert.Equal("5353/udp", exposed.Cells[3]);
        ui.Click(ui.FindByText("runner"));
        Assert.Equal(ContainerManager.Compose | ContainerManager.Systemd, shell.Selected!.Container!.ManagedBy);
        Assert.NotEmpty(ui.FindAllContainingText("systemd"));
        Capture(ui, "summary");
        Click(ui, "close-detail");
        Search(ui, "host:5353/tcp");
        Assert.Empty(shell.Page);
        Search(ui, "host:5353/udp");
        Assert.Equal("dns", Assert.Single(shell.Page).Cells[0]);
        Assert.NotEmpty(ui.FindAllContainingText("[::1]:5353"));
        ui.Click(ui.FindByText("dns"));
        Assert.NotEmpty(ui.FindAllContainingText(Expected("VM or remote", "虚拟机或远端")));
        Click(ui, "close-detail");
        Search(ui, "host:53");
        Assert.Empty(shell.Page);
        ChooseSection(ui, Section.Overview);
        Loaded(ui);
        ui.Click("overview-Published");
        Assert.Single(ui.FindAll(n => n.TestIdentifier == "overview-row"));
        Assert.Equal(3, api.Calls.Count);
    }

    [Fact]
    public void ComposeGroupOpensItsEditorWithoutLosingFilterOrFetchingAnotherInventory()
    {
        using var ui = Connect();
        Search(ui, "runner");
        ui.Expect("inventory-count").HasText("1 / 5");
        ui.Click("row-compose");
        ui.RunAnimations();
        ui.Expect("yaml-project").IsVisible();
        ui.Click("yaml-close");
        Loaded(ui);
        Assert.Equal("shop", shell.Selected?.Id);
        Assert.Equal("runner", shell.Query);
        Assert.Equal(Section.Containers, shell.Area);
        Assert.Equal(3, api.Calls.Count);
    }

    [Fact]
    public void GroupingFiltersChildrenButKeepsCompleteProjectAndDrillsIntoFailedReplica()
    {
        using var ui = Connect();
        Assert.NotNull(shell.Data!.Collapsed);
        Assert.Equal(7, shell.Count);
        var project = shell.Page[0];
        Assert.Equal("shop", project.Id);
        Assert.Equal(2, project.Services);
        Assert.Equal(1, project.Attention);
        Assert.Equal(["broken", "runner", "migrate", "frontend"], project.Members!.Select(m => m.Cells[0]));
        Assert.Equal(2, project.Entries![0].Observed);
        Assert.Equal(1, project.Entries[2].Observed);
        Assert.True(project.Members![2].Container!.OneOff);
        Capture(ui, "groups");
        ui.Click(ui.FindAll(n => n.TestIdentifier == "toggle-project")[0]);
        Loaded(ui);
        Assert.Equal(3, shell.Count);
        ui.Click(ui.FindAll(n => n.TestIdentifier == "toggle-project")[0]);
        Loaded(ui);
        Assert.Equal(7, shell.Count);
        Search(ui, Expected("one-off", "一次性"));
        Assert.Same(project.Members[2], shell.Page[1]);
        Search(ui, "runner");
        Assert.Equal(2, shell.Count);
        ui.Click("project-heading");
        Assert.Same(project, shell.Selected);
        ui.Expect("open-log").IsVisible();
        Assert.Equal(4, ui.FindAll(n => n.TestIdentifier == "member").Count);
        ui.Click(ui.FindAll(n => n.TestIdentifier == "member")[0]);
        Loaded(ui);
        Assert.Same(project.Members[0], shell.Selected);
        Assert.Equal(3, api.Calls.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AssetDiscoveryIsExplicitAndPartialDenialKeepsKnownProjects(bool deny)
    {
        api.Deny = deny;
        using var ui = Connect();
        ChooseSection(ui, Section.Projects);
        Loaded(ui);
        ui.Click(ui.FindByText("shop"));
        Assert.Equal(3, api.Calls.Count);
        Capture(ui, "services");
        Click(ui, "project-assets");
        Assert.Equal(5, api.Calls.Count);
        Assert.Equal(deny ? 3 : 4, shell.Count);
        Assert.Equal(deny ? UiText.Words.AccessDenied : null, shell.Data!.Scan!.NetworkError);
        Assert.Equal(deny ? Inventory.Unknown : "1", shell.Page.Single(r => r.Id == "shop").Cells[4]);
        if (deny) Assert.NotEmpty(ui.FindAllContainingText(UiText.Words.AccessDenied));
        Assert.Empty(ui.FindAllContainingText("hidden"));
        if (!deny)
        {
            ui.Click(ui.FindByText("demo"));
            Assert.Null(shell.Selected!.Members);
            ui.ExpectText("legacy").IsVisible();
            Click(ui, "close-detail");
        }
        Search(ui, "old-data");
        ui.Click(ui.FindByText("archive"));
        Assert.Null(shell.Selected!.Members);
        ui.Expect("open-log").IsAbsent();
        ui.ExpectText("old-data").IsVisible();
        Capture(ui, "assets");
        Search(ui, "jobs");
        Assert.Equal("shop", Assert.Single(shell.Page).Id);
        Search(ui, "host:5353");
        Assert.Equal("infra", Assert.Single(shell.Page).Id);
        ChooseSection(ui, Section.Containers);
        Loaded(ui);
        ChooseSection(ui, Section.Projects);
        Loaded(ui);
        Assert.Null(shell.Data!.Scan);
        Assert.Equal(2, shell.Count);
        Assert.Equal(5, api.Calls.Count);
    }

    [Fact]
    public void ProjectAssetsNavigateToFilteredInventoryAndBackToCompose()
    {
        using var ui = Connect();
        ChooseSection(ui, Section.Projects);
        Loaded(ui);
        Click(ui, "project-assets");
        ui.Click(ui.FindByText("demo"));
        Click(ui, "project-resource");
        Assert.Equal(Section.Networks, shell.Area);
        Assert.Equal("legacy", shell.Query);
        Assert.Equal("n2", Assert.Single(shell.Page).Id);
        ui.Click("resource-name");
        ui.Click("copy-resource-name");
        Assert.Equal("legacy", ui.Platform.TestClipboard.Text);
        Click(ui, "asset-project");
        Assert.Equal(Section.Projects, shell.Area);
        Assert.Equal("demo", shell.Query);
        Assert.Equal(6, api.Calls.Count);
        Click(ui, "project-assets");
        Search(ui, "old-data");
        ui.Click(ui.FindByText("archive"));
        Click(ui, "project-resource");
        Assert.Equal(Section.Volumes, shell.Area);
        Assert.Equal("old-data", shell.Query);
        ui.Click("resource-name");
        ui.Click("copy-mount-point");
        Assert.Equal("hidden", ui.Platform.TestClipboard.Text);
        Assert.Equal(9, api.Calls.Count);
    }

    [Fact]
    public void LargeServiceListPagesWithoutInspectingContainers()
    {
        api.Extra = 12000;
        using var ui = Connect();
        ChooseSection(ui, Section.Projects);
        Loaded(ui);
        ui.Window.Resize(new Size(820, 580), 1);
        ui.RunUntilIdle();
        ui.Click(ui.FindByText("shop"));
        Assert.InRange(ui.FindAll(n => n.TestIdentifier == "member").Count, 2, 40);
        var expected = shell.Selected!.Members![Inventory.PageSize];
        var pager = ui.Find<PagerControlNode>();
        Assert.Equal(3, pager.NumberOfPages);
        ui.Click(pager.LastButton);
        Assert.Equal(2, pager.SelectedPageIndex);
        ui.Click(pager.FirstButton);
        Assert.Equal(0, pager.SelectedPageIndex);
        ui.Click("members-next");
        ui.RunUntilIdle();
        Assert.Equal(1, pager.SelectedPageIndex);
        Capture(ui, "narrow");
        ui.Click(ui.FindAll(n => n.TestIdentifier == "member")[0]);
        Loaded(ui);
        Assert.Same(expected, shell.Selected);
        Assert.Equal(3, api.Calls.Count);
    }

    sealed class Api : HttpMessageHandler
    {
        public readonly ConcurrentQueue<string> Calls = new();
        public bool Deny, Hold;
        public volatile bool Cancelled;
        public int Extra;

        static string Row(int id, string name, string service, int ordinal, bool once = false) => $$$"""
            {"Id":"{{{id:x64}}}","Names":["/{{{name}}}"],"Image":"test:1","State":"running","Status":"{{{(id == 2 ? "Up (unhealthy)" : "Up")}}}",
            "Labels":{"com.docker.compose.project":"{{{(id == 4 ? "infra" : "shop")}}}","com.docker.compose.service":"{{{service}}}",
            "com.docker.compose.container-number":"{{{ordinal}}}","com.docker.compose.oneoff":"{{{once}}}",
            "com.docker.compose.project.working_dir":"hidden"{{{(id == 1 ? ",\"PODMAN_SYSTEMD_UNIT\":\"hidden\"" : "")}}}},
            "Ports":{{{(id switch
            {
                1 => """[{"PrivatePort":5353,"Type":"udp"}]""",
                4 => """[{"PrivatePort":53,"PublicPort":5353,"IP":"::1","Type":"udp"}]""",
                _ => "[]"
            })}}} }
            """;

        string Containers() => "[" + string.Join(",", new[]
        {
            Row(1, "runner", "jobs", 1), Row(2, "broken", "jobs", 2), Row(3, "migrate", "jobs", 1, true),
            Row(4, "dns", "resolver", 1), Row(5, "frontend", "app", 1)
        }.Concat(Enumerable.Range(6, Extra).Select(i => Row(i, $"runner-{i}", "jobs", i)))) + "]";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            Calls.Enqueue(path);
            if (path.EndsWith("/networks") && Hold)
            {
                try { await Task.Delay(Timeout.Infinite, token); }
                finally { Cancelled = true; }
            }
            var body = path switch
            {
                "/_ping" => "",
                "/version" => """{"ApiVersion":"1.45"}""",
                "/v1.45/containers/json" => Containers(),
                _ when path.EndsWith("/json") => $$$"""
                    {"Id":"{{{1:x64}}}","Config":{"ExposedPorts":{"5353/udp":{}} },
                     "NetworkSettings":{"Ports":{"5353/udp":null}} }
                    """,
                "/v1.45/networks" when Deny => "hidden",
                "/v1.45/networks" => """
                    [{"Id":"n1","Name":"default","Labels":{"com.docker.compose.project":"shop"}},
                    {"Id":"n2","Name":"legacy","Labels":{"io.podman.compose.project":"demo"}},
                    {"Id":"n3","Name":"hidden","Labels":{"com.docker.compose.project":"../hidden"}}]
                    """,
                "/v1.45/volumes" => """
                    {"Volumes":[{"Name":"old-data","Mountpoint":"hidden","Labels":{"com.docker.compose.project":"archive"}}]}
                    """,
                _ => throw new InvalidOperationException()
            };
            return new HttpResponseMessage(body == "hidden" ? HttpStatusCode.Forbidden : HttpStatusCode.OK)
                { Content = new StringContent(body) };
        }
    }
}
