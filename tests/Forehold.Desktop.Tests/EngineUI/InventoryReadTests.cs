using System.Collections.Immutable;
using Forehold.Application;
using Forehold.Runtime;
using Fuju;
using Xunit;

namespace Forehold.Desktop.Tests.EngineUI;

public sealed class InventoryReadTests
{
    sealed class Reads(CancellationToken expected) : IEngineInventoryReads
    {
        public readonly List<Section> Calls = [];

        Task<T> Reply<T>(Section section, CancellationToken token, T data)
        {
            Assert.Equal(expected, token);
            Calls.Add(section);
            return Task.FromResult(data);
        }

        public Task<ImmutableArray<EngineRow>> ListAsync(CancellationToken token) =>
            Reply<ImmutableArray<EngineRow>>(Section.Containers, token,
                [new(new("fixture", Guid.NewGuid(), "id", "id"), ["/web"], "app", "running", null, "shop", "web", []) { ImageId = "sha256:img", PodId = "pod" }]);

        public Task<ImmutableDictionary<string, ImageInfo>> ImagesAsync(CancellationToken token) =>
            Reply(Section.Images, token, ImmutableDictionary<string, ImageInfo>.Empty.Add("img", new("img", ["app"], 42) { RepoDigests = ["app@sha256:digest"] }));

        public Task<ImmutableDictionary<string, NetworkInfo>> NetworksAsync(CancellationToken token) =>
            Reply(Section.Networks, token, ImmutableDictionary<string, NetworkInfo>.Empty.Add("net",
                new("net", "frontend", "bridge") { Project = "shop" }));

        public Task<ImmutableDictionary<string, VolumeInfo>> VolumesAsync(CancellationToken token) =>
            Reply(Section.Volumes, token, ImmutableDictionary<string, VolumeInfo>.Empty.Add("cache",
                new("cache", "local", "/mnt/cache") { Project = "shop" }));

        public Task<ImmutableDictionary<string, PodInfo>> PodsAsync(CancellationToken token) =>
            Reply(Section.Pods, token, ImmutableDictionary<string, PodInfo>.Empty.Add("pod",
                new("pod", "group", "running", "infra")));
    }

    [Fact]
    public async Task FiltersAndContainerLinksUseOnlyExistingEvidence()
    {
        var reads = new Reads(default);
        var source = await Inventory.Read(reads, Section.Containers, null, default);
        var original = Assert.Single(source.Rows);
        var images = await Inventory.Read(reads, Section.Images, source, default);
        var image = Assert.Single(images.Filter("digest", TableViewSort.None, Section.Images, InventoryFilter.Tagged, default).Rows);
        Assert.Same(original, Assert.Single(image.RelatedContainers));
        Assert.False(image.Includes(InventoryFilter.Untagged));
        var pods = await Inventory.Read(reads, Section.Pods, source, default);
        Assert.Same(original, Assert.Single(Assert.Single(pods.Rows).RelatedContainers));
        var volumes = await Inventory.Read(reads, Section.Volumes, null, default);
        Assert.Equal("shop", Assert.Single(volumes.Filter("/mnt", TableViewSort.None,
            Section.Volumes, InventoryFilter.Compose, default).Rows).ComposeProject);
        var unlinked = await Inventory.Read(reads, Section.Images, null, default);
        Assert.Empty(Assert.Single(unlinked.Rows).RelatedContainers);
        Assert.Equal([Section.Containers, Section.Images, Section.Pods, Section.Volumes, Section.Images], reads.Calls);
    }

    [Fact]
    public async Task LinkedContainerSearchUsesCachedNamesAndIdsWithoutAdditionalReads()
    {
        var reads = new Reads(default);
        var source = await Inventory.Read(reads, Section.Containers, null, default);
        Assert.Single(source.Filter("sha256:img", TableViewSort.None, Section.Containers, InventoryFilter.All, default).Rows);
        foreach (var section in new[] { Section.Images, Section.Pods })
        {
            var linked = await Inventory.Read(reads, section, source, default);
            var standalone = await Inventory.Read(reads, section, null, default);
            foreach (var query in new[] { "WEB", "id" })
            {
                Assert.Single(linked.Filter(query, TableViewSort.None, section, InventoryFilter.All, default).Rows);
                Assert.Empty(standalone.Filter(query, TableViewSort.None, section, InventoryFilter.All, default).Rows);
            }
        }
        Assert.Equal([Section.Containers, Section.Images, Section.Images, Section.Pods, Section.Pods], reads.Calls);
    }

    [Fact]
    public async Task SectionsReadOnlyTheRequestedInventory()
    {
        using var stop = new CancellationTokenSource();
        var reads = new Reads(stop.Token);
        async Task<string> Name(Section section) =>
            Assert.Single((await Inventory.Read(reads, section, null, stop.Token)).Rows).Cells[0];

        Assert.Equal("web", await Name(Section.Containers));
        Assert.Equal("web", await Name(Section.Overview));
        Assert.Equal("app", await Name(Section.Images));
        Assert.Equal("frontend", await Name(Section.Networks));
        Assert.Equal("cache", await Name(Section.Volumes));
        Assert.Equal("group", await Name(Section.Pods));
        Assert.Equal([Section.Containers, Section.Containers, Section.Images, Section.Networks,
            Section.Volumes, Section.Pods], reads.Calls);
    }

    [Fact]
    public async Task ProjectAssetsReuseContainersAndOnlyReadNetworksAndVolumesOnRequest()
    {
        using var stop = new CancellationTokenSource();
        var reads = new Reads(stop.Token);
        var projects = await Inventory.Read(reads, Section.Projects, null, stop.Token);
        Assert.Equal([Section.Containers], reads.Calls);
        Assert.Null(Assert.Single(projects.Rows).Assets);

        var enriched = await projects.IncludeAssets(reads, e => e.Message, stop.Token);
        var project = Assert.Single(enriched.Rows);
        Assert.Equal("shop", project.Id);
        Assert.Equal("id", Assert.Single(project.Members!).Id);
        Assert.Equal(["frontend"], project.Assets!.Networks);
        Assert.Equal(["cache"], project.Assets.Volumes);
        Assert.Equal([Section.Containers, Section.Networks, Section.Volumes], reads.Calls);
    }
}
