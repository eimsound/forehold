using System.Collections.Immutable;
using System.Text.Json;

namespace Forehold.Runtime;

public sealed record Binding(string? Address, long Host, long Target, string Protocol, long Count)
{
    public bool HasHostPort(int port, string protocol) =>
        port is > 0 and <= 65535 && Host > 0 && port >= Host && port - Host < Count && Supports(protocol);

    internal bool Supports(string protocol)
    {
        foreach (var range in Protocol.AsSpan().Split(','))
            if (Protocol.AsSpan(range).Equals(protocol, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
}

public sealed record Container(string Id, ImmutableArray<string> Names, string? Image, string? ImageId,
    string? State, string? Status, ImmutableDictionary<string, string>? Labels, string? PodId,
    string? PodName, bool? Infrastructure, ImmutableArray<Binding> Ports)
{
    public ImmutableArray<ExposedPort> ExposedPorts { get; init; } = [];
    public string? Project => Labels?.GetValueOrDefault("com.docker.compose.project");
    public string? Service => Labels?.GetValueOrDefault("com.docker.compose.service");
    public bool OneOff => bool.TryParse(Labels?.GetValueOrDefault("com.docker.compose.oneoff"), out var value) && value;
    public string? SystemdUnit => Labels?.GetValueOrDefault("PODMAN_SYSTEMD_UNIT");
    public string? SwarmService => Labels?.GetValueOrDefault("com.docker.swarm.service.id");
    public bool ClusterManaged => Labels?.Keys.Any(k => k.StartsWith("io.kubernetes.", StringComparison.Ordinal)
        || k is "io.x-k8s.kind.cluster" or "k3d.cluster" or "k3d.role") == true;
}

// Project and service labels are hints for grouping only. Never forward
// paths, configuration files or unrecognized label values.
public static class ComposeLabels
{
    public static string? Project(ImmutableDictionary<string, string>? labels) =>
        Name(labels?.GetValueOrDefault("com.docker.compose.project") ??
            labels?.GetValueOrDefault("io.podman.compose.project"));

    public static string? Name(string? value) =>
        value is { Length: > 0 and <= 256 } && value is not ("." or "..") &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') ? value : null;
}

public sealed record ImageInfo(string Id, ImmutableArray<string> Tags, long? Bytes)
{
    public ImmutableArray<string> RepoDigests { get; init; } = [];
}
public sealed record NetworkInfo(string Id, string? Name, string? Driver, ImmutableDictionary<string, string>? Labels = null)
{
    public string? Project { get; init; } = ComposeLabels.Project(Labels);
}
public sealed record VolumeInfo(string Name, string? Driver, string? Mountpoint, ImmutableDictionary<string, string>? Labels = null)
{
    public string? Project { get; init; } = ComposeLabels.Project(Labels);
}
public sealed record PodInfo(string Id, string? Name, string? Status, string? InfraId);
public sealed record Inventory(ImmutableDictionary<string, Container> Containers,
    ImmutableDictionary<string, ImageInfo> Images, ImmutableDictionary<string, NetworkInfo> Networks,
    ImmutableDictionary<string, VolumeInfo> Volumes, ImmutableDictionary<string, PodInfo>? Pods)
{
    public IEnumerable<Container> FindHostPort(int port, string protocol = "tcp") =>
        Containers.Values.Where(c => c.Ports.Any(b => b.HasHostPort(port, protocol)));
}

public enum Resource { Container, Image, Pod, Network, Volume }
public sealed record ContainerDetails(string Id, string? Name, bool? Tty, JsonElement Data);

public sealed partial class RuntimeClient
{
    private static string Full(string? id) => id is { Length: 64 } && id.All(char.IsAsciiHexDigit)
        ? id : throw new InvalidDataException("Expected full engine ID");

    private static string ImageKey(string? id) => id?.StartsWith("sha256:", StringComparison.Ordinal) == true
        ? "sha256:" + Full(id[7..]) : Full(id);

    public async Task<ImmutableDictionary<string, Container>> ListContainersAsync(CancellationToken token = default)
    {
        const string path = "containers/json?all=true";
        IEnumerable<Container> rows = Native
            ? (await Read(path, NativeInventoryJson.Default.NativeContainerArray, token)).Select(NativeRow)
            : (await Read(path, Wire.Default.ContainerSummaryArray, token)).Select(DockerRow);
        return rows.ToImmutableDictionary(c => c.Id);
    }

    public async Task<ImmutableDictionary<string, ImageInfo>> ListImagesAsync(CancellationToken token = default)
    {
        const string path = "images/json?all=true";
        IEnumerable<ImageInfo> rows = Native
            ? (await Read(path, Wire.Default.LibpodImageSummaryArray, token)).Select(i =>
                new ImageInfo(ImageKey(i.Id), [.. i.RepoTags ?? []], i.Size) { RepoDigests = [.. i.RepoDigests ?? []] })
            : (await Read(path, Wire.Default.ImageSummaryArray, token)).Select(i =>
                new ImageInfo(ImageKey(i.Id), [.. i.RepoTags ?? []], i.Size) { RepoDigests = [.. i.RepoDigests ?? []] });
        return rows.ToImmutableDictionary(i => i.Id);
    }

    public async Task<ImmutableDictionary<string, NetworkInfo>> ListNetworksAsync(CancellationToken token = default) =>
        (await Read(Native ? "networks/json" : "networks", Wire.Default.NetworkArray, token))
        .Select(n => new NetworkInfo(Native ? Full(n.Id) : Key(n.Id), n.Name, n.Driver, n.Labels?.ToImmutableDictionary())).ToImmutableDictionary(n => n.Id);

    private static string Key(string? name) => string.IsNullOrWhiteSpace(name) || name is "." or ".." ||
        name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '.' or '-'))
        ? throw new InvalidDataException("Invalid resource key") : name;

    public async Task<ImmutableDictionary<string, VolumeInfo>> ListVolumesAsync(CancellationToken token = default)
    {
        Volume[] rows;
        if (Native) rows = await Read("volumes/json", Wire.Default.VolumeArray, token);
        else
        {
            var response = await Read("volumes", Wire.Default.VolumeListResponse, token);
            if (response.Warnings is { Length: > 0 }) throw new InvalidDataException("Incomplete volume inventory");
            rows = response.Volumes ?? [];
        }
        return rows.Select(v => new VolumeInfo(Key(v.Name), v.Driver, v.Mountpoint, v.Labels?.ToImmutableDictionary())).ToImmutableDictionary(v => v.Name);
    }

    public async Task<ImmutableDictionary<string, PodInfo>> ListPodsAsync(CancellationToken token = default)
    {
        if (!Native) throw new NotSupportedException();
        return (await Read("pods/json", Wire.Default.ListPodsReportArray, token))
            .Select(p => new PodInfo(Full(p.Id), p.Name, p.Status, p.InfraId)).ToImmutableDictionary(p => p.Id);
    }

    public async Task<Inventory> InventoryAsync(CancellationToken token = default) =>
        new(await ListContainersAsync(token), await ListImagesAsync(token), await ListNetworksAsync(token),
            await ListVolumesAsync(token), Native ? await ListPodsAsync(token) : null);

    public async Task<JsonElement> DetailsAsync(Resource resource, string key, CancellationToken token = default)
    {
        var path = resource switch
        {
            Resource.Container => $"containers/{Full(key)}/json",
            Resource.Pod when Native => $"pods/{Full(key)}/json",
            Resource.Image => $"images/{ImageKey(key)}/json",
            Resource.Network => $"networks/{Key(key)}" + (Native ? "/json" : ""),
            Resource.Volume => $"volumes/{Key(key)}" + (Native ? "/json" : ""),
            _ => throw new NotSupportedException()
        };
        var data = await Read(path, Wire.Default.JsonElement, token);
        string? actual = null;
        foreach (var field in data.EnumerateObject())
            if (field.Name.Equals(resource == Resource.Volume ? "Name" : "Id", StringComparison.OrdinalIgnoreCase))
                actual = field.Value.GetString();
        if (actual != key) throw new InvalidDataException("Resource identity mismatch");
        return data;
    }

    public async Task<ContainerDetails> InspectAsync(string id, CancellationToken token = default)
    {
        var data = await DetailsAsync(Resource.Container, id, token);
        if (Native)
        {
            var native = data.Deserialize(Wire.Default.InspectContainerData)!;
            return new(id, native.Name, native.Config?.Tty, data);
        }
        var docker = data.Deserialize(Wire.Default.Inspect)!;
        return new(id, docker.Name, docker.Config?.Tty, data);
    }
}
