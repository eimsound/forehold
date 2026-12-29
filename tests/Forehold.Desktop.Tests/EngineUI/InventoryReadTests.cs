using System.Collections.Immutable;
using Forehold.Application;
using Forehold.Runtime;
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
                [new(new("fixture", Guid.NewGuid(), "id", "id"), ["/web"], "app", "running", null, "shop", "web", [])]);

        public Task<ImmutableDictionary<string, ImageInfo>> ImagesAsync(CancellationToken token) =>
            Reply(Section.Images, token, ImmutableDictionary<string, ImageInfo>.Empty.Add("img", new("img", ["app"], 42)));

        public Task<ImmutableDictionary<string, NetworkInfo>> NetworksAsync(CancellationToken token) =>
            Reply(Section.Networks, token, ImmutableDictionary<string, NetworkInfo>.Empty.Add("net",
                new("net", "frontend", "bridge") { Project = "shop" }));

        public Task<ImmutableDictionary<string, VolumeInfo>> VolumesAsync(CancellationToken token) =>
            Reply(Section.Volumes, token, ImmutableDictionary<string, VolumeInfo>.Empty.Add("cache",
                new("cache", "local", null) { Project = "shop" }));

        public Task<ImmutableDictionary<string, PodInfo>> PodsAsync(CancellationToken token) =>
            Reply(Section.Pods, token, ImmutableDictionary<string, PodInfo>.Empty.Add("pod",
                new("pod", "group", "running", "infra")));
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
