using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Serialization;
using Forehold.Diagnostics;
using Forehold.Runtime;

namespace Forehold.Application;

// Observations only. None does not establish that a container is independent.
[Flags]
public enum ContainerManager { None = 0, Compose = 1, Pod = 2, Systemd = 4, Swarm = 8, Cluster = 16 }

// Shared browser contract. The receiving session supplies its own identity.
public sealed record ContainerItem(string Id, ImmutableArray<string> Names, string? Image, string? State,
    string? Status, string? Project, string? Service, ImmutableArray<Binding> Ports)
{
    public string? ImageId { get; init; }
    public ImmutableDictionary<string, string>? Labels { get; init; }
    public ImmutableArray<ExposedPort> ExposedPorts { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool? OneOff { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int? Ordinal { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string? PodId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string? PodName { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool? Infrastructure { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ContainerManager ManagedBy { get; init; }

    public static ContainerItem From(EngineRow row) =>
        new(row.Source.WorkloadId, row.Names, row.Image, row.State, row.Status, row.Project, row.Service, row.Ports)
        {
            ImageId = row.ImageId, Labels = row.Labels,
            ExposedPorts = row.ExposedPorts, OneOff = row.OneOff, Ordinal = row.Ordinal,
            PodId = row.PodId, PodName = row.PodName, Infrastructure = row.Infrastructure, ManagedBy = row.ManagedBy
        };

    public EngineRow ToRow(Instance source)
    {
        if (source.WorkloadId != Id || source.ContainerInstanceId != Id) throw new InvalidDataException();
        return new(source, Names, Image, State, Status, Project, Service, Ports)
        {
            ImageId = ImageId, Labels = Labels,
            ExposedPorts = ExposedPorts.IsDefault ? [] : ExposedPorts, OneOff = OneOff, Ordinal = Ordinal,
            PodId = PodId, PodName = PodName, Infrastructure = Infrastructure, ManagedBy = ManagedBy
        };
    }
}

public sealed partial record EngineRow
{
    public string? ImageId { get; init; }
    public ImmutableDictionary<string, string>? Labels { get; init; }
    public ImmutableArray<ExposedPort> ExposedPorts { get; init; } = [];
    public bool? OneOff { get; init; }
    public int? Ordinal { get; init; }
    public string? PodId { get; init; }
    public string? PodName { get; init; }
    public bool? Infrastructure { get; init; }
    public ContainerManager ManagedBy { get; init; }

    internal static EngineRow ProjectContainer(Instance source, Container c)
    {
        var manager = c.PodId != null || !string.IsNullOrEmpty(c.PodName) || c.Infrastructure == true
            ? ContainerManager.Pod : ContainerManager.None;
        if (c.ClusterManaged) manager |= ContainerManager.Cluster;
        if (c.Labels != null)
            foreach (var key in c.Labels.Keys)
            {
                if (key.StartsWith("com.docker.compose.", StringComparison.Ordinal) ||
                    key.StartsWith("io.podman.compose.", StringComparison.Ordinal)) manager |= ContainerManager.Compose;
                if (key.StartsWith("com.docker.swarm.", StringComparison.Ordinal) ||
                    key == "com.docker.stack.namespace") manager |= ContainerManager.Swarm;
                if (key is "PODMAN_SYSTEMD_UNIT" or "io.containers.systemd.unit" or "io.containers.quadlet")
                    manager |= ContainerManager.Systemd;
            }

        var number = c.Labels?.GetValueOrDefault("com.docker.compose.container-number");
        return new(source, c.Names, c.Image, c.State, c.Status,
            ComposeLabels.Project(c.Labels), ComposeLabels.Name(c.Service), c.Ports)
        {
            ImageId = c.ImageId, Labels = c.Labels,
            ExposedPorts = c.ExposedPorts, PodId = c.PodId, PodName = c.PodName, Infrastructure = c.Infrastructure,
            ManagedBy = manager,
            OneOff = bool.TryParse(c.Labels?.GetValueOrDefault("com.docker.compose.oneoff"), out var once) ? once : null,
            Ordinal = int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : null
        };
    }
}
