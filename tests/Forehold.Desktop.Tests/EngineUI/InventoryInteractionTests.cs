using Forehold.Connections;
using Fuju;
using Fuju.Fluent;
using Xunit;

namespace Forehold.Desktop.Tests;

public sealed partial class WorkspaceTests
{
    [Theory]
    [InlineData("created", true)]
    [InlineData("configured", true)]
    [InlineData("Created", true)]
    [InlineData("paused", false)]
    [InlineData("Paused", false)]
    [InlineData("removing", false)]
    [InlineData("Unknown", false)]
    public void InventoryStatusFiltersIncludeNonRunningStates(string state, bool stopped)
    {
        var row = new ResourceRow("id", ["name", state]);
        Assert.False(row.Includes(InventoryFilter.Running));
        Assert.Equal(stopped, row.Includes(InventoryFilter.Stopped));
        Assert.Equal(!stopped, row.Includes(InventoryFilter.Attention));
    }

    [Fact]
    public void FiltersAndColumnsKeepQueriesLocalAndSelectedResourceStable()
    {
        Seed();
        using var ui = Mount();
        var shell = Ready(ui);
        ViewContainers(ui, shell);
        var filters = ui.FindByTestId<SelectorBarNode>("inventory-filters");
        ui.Click("running");
        Loaded(ui, shell);
        Assert.Same(filters, ui.FindByTestId("inventory-filters"));
        Assert.Equal(3, shell.Page.Count(r => r.Container != null));
        ui.Click("filter-Stopped");
        Loaded(ui, shell);
        var row = Assert.Single(shell.Page, r => r.Container != null);
        Assert.Equal("exited", row.Container!.State);
        ui.Click("filter-Attention");
        Loaded(ui, shell);
        Assert.Empty(shell.Page);
        ui.Click("clear-filters");
        Loaded(ui, shell);
        ui.Click("inventory-columns");
        ui.RunAnimations();
        ui.Click("column-3");
        ui.Press(Key.Escape);
        ui.RunAnimations();
        ui.ExpectText(Expected("Exposed only", "仅容器内")).IsVisible();
        ui.Click(ui.FindByText(row.Cells[0]));
        var tabs = ui.FindByTestId<SelectorBarNode>("detail-tabs");
        ui.Click("expand-detail");
        ui.RunUntilIdle();
        ui.Expect("table").IsAbsent();
        ui.Click("expand-detail");
        ui.RunUntilIdle();
        ui.Expect("table").IsVisible();
        Assert.Same(row, shell.Selected);
        Assert.Same(tabs, ui.FindByTestId("detail-tabs"));
        ui.Click("copy-resource-id");
        Assert.Equal(row.Id, ui.Platform.TestClipboard.Text);
        Assert.Equal(3, calls.Count);
    }

    [Theory]
    [InlineData("Images")]
    [InlineData("Volumes")]
    [InlineData("Networks")]
    [InlineData("Pods")]
    public void ResourceDetailsAreReachableAtMinimumSize(string area)
    {
        var section = Enum.Parse<Section>(area);
        if (section == Section.Pods) Seed("Podman", SocketKind.Podman);
        else Seed();
        using var ui = Mount();
        var shell = Ready(ui);
        Loaded(ui, shell);
        ChooseSection(ui, section, shell);
        Loaded(ui, shell);
        Capture(ui, $"inventory-{section}");
        var item = Assert.Single(shell.Page);
        ui.Window.Resize(new(800, 560), 1);
        ui.RunUntilIdle();
        ui.Expect("refresh").IsVisible();
        ui.Click(ui.FindByTestId("resource-name"));
        Assert.Same(item, shell.Selected);
        Capture(ui, $"inventory-{section}-narrow");
        ui.Click("copy-resource-id");
        Assert.Equal(item.Id, ui.Platform.TestClipboard.Text);
        ui.Click("close-detail");
        Assert.Null(shell.Selected);
    }

    [Fact]
    public void ContainerLinksFilterByIdAndCopyTheMatchingTagAndPodFields()
    {
        Seed("Podman", SocketKind.Podman);
        using var api = new LinkedResourcesApi();
        using var ui = Mount(handler: () => api);
        var shell = Ready(ui);
        ViewContainers(ui, shell);
        var member = Assert.Single(shell.Page);
        ui.Click("resource-name");
        ui.Click("owner-image");
        Loaded(ui, shell);
        Assert.Equal(Section.Images, shell.Area);
        Assert.Equal(new string('f', 64), shell.Query);
        var image = Assert.Single(shell.Page);
        ui.Click("filter");
        ui.PressShortcut('a');
        ui.Press(Key.FromNamed(NamedKey.Delete));
        ui.Type("filter", "STAGING");
        Loaded(ui, shell);
        ui.Expect("resource-name").HasText("worker:staging");
        Assert.Equal("worker:stable", image.Cells[0]);
        ui.Click("resource-name");
        ui.Click("copy-image-tag");
        Assert.Equal("worker:staging", ui.Platform.TestClipboard.Text);
        ui.Click("copy-image-alias");
        Assert.Equal("worker:stable", ui.Platform.TestClipboard.Text);
        ui.Click("copy-digest");
        Assert.Equal("worker@sha256:" + new string('c', 64), ui.Platform.TestClipboard.Text);
        ui.Click("linked-container");
        Loaded(ui, shell);
        Assert.Same(member, shell.Selected);
        ui.Click("owner-pod");
        Loaded(ui, shell);
        Assert.Equal(Section.Pods, shell.Area);
        Assert.Equal(new string('b', 64), shell.Query);
        ui.Click("filter-Attention");
        Loaded(ui, shell);
        ui.Click("resource-name");
        ui.Click("copy-infra-id");
        Assert.Equal(new string('d', 64), ui.Platform.TestClipboard.Text);
        ui.Click("linked-container");
        Loaded(ui, shell);
        Assert.Same(member, shell.Selected);
        Assert.Equal(4, api.Reads);
    }

    [Fact]
    public void ImageQueryChangesTagAndCopyActionsWithoutRemountingDetail()
    {
        Seed("Podman", SocketKind.Podman);
        using var api = new LinkedResourcesApi();
        using var ui = Mount(handler: () => api);
        var shell = Ready(ui);
        Loaded(ui, shell);
        ChooseSection(ui, Section.Images, shell);
        Loaded(ui, shell);
        ui.Click("resource-name");
        var detail = ui.FindByTestId("detail");
        shell.Query = "stagi";
        ui.RunUntilIdle();
        var copy = ui.FindByTestId("copy-image-tag");
        shell.Query = "staging";
        ui.RunUntilIdle();
        Assert.Same(detail, ui.FindByTestId("detail"));
        Assert.Same(copy, ui.FindByTestId("copy-image-tag"));
        ui.Click("copy-image-tag");
        Assert.Equal("worker:staging", ui.Platform.TestClipboard.Text);
        ui.Click("copy-image-alias");
        Assert.Equal("worker:stable", ui.Platform.TestClipboard.Text);
    }

    [Fact]
    public void ImageDetailsHideStaleLinksWithoutContainerInventory()
    {
        Seed("Podman", SocketKind.Podman);
        using var ui = Mount(handler: () => new LinkedResourcesApi());
        var shell = Ready(ui);
        ViewContainers(ui, shell);
        ChooseSection(ui, Section.Images, shell);
        Loaded(ui, shell);
        var image = Assert.Single(shell.Page);
        Assert.Single(image.RelatedContainers);

        // A workspace restored directly to Images has no container snapshot.
        var other = OpenSibling(ui, shell);
        Loaded(ui, other);
        Assert.Equal(Section.Images, other.Area);
        Assert.Empty(Assert.Single(other.Page).RelatedContainers);
        other.Selected = image;
        ui.RunUntilIdle();
        ui.Expect("copy-image-tag").IsVisible();
        ui.Expect("linked-container").IsAbsent();
        Assert.Empty(ui.Within(other).FindAllContainingText(Expected("linked at", "关联容器 ·")));
    }

    sealed class LinkedResourcesApi : HttpMessageHandler
    {
        public int Reads;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref Reads);
            var data = request.RequestUri!.AbsolutePath switch
            {
                "/v5.0.0/libpod/info" => """{"version":{"APIVersion":"5.0.0"}}""",
                "/v5.0.0/libpod/containers/json" => $$"""
                    [{"Id":"{{new string('a', 64)}}","Names":["worker-1"],"Image":"worker:old",
                      "ImageID":"sha256:{{new string('f', 64)}}","Pod":"{{new string('b', 64)}}","PodName":"group","State":"running"}]
                    """,
                "/v5.0.0/libpod/images/json" => $$"""
                    [{"Id":"{{new string('f', 64)}}","RepoTags":["worker:stable","worker:staging"],
                      "RepoDigests":["worker@sha256:{{new string('c', 64)}}"]}]
                    """,
                "/v5.0.0/libpod/pods/json" => $$"""
                    [{"Id":"{{new string('b', 64)}}","Name":"group","Status":"Degraded","InfraId":"{{new string('d', 64)}}"}]
                    """,
                _ => throw new InvalidOperationException()
            };
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(data) });
        }
    }
}
