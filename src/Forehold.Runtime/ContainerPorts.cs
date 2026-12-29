using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Serialization;

namespace Forehold.Runtime;

// Separate from Binding by construction. A target is never a host lookup key.
public sealed record ExposedPort(long Target, string Protocol, long Count);

// Libpod reports additional exposures outside Ports. Keep this read-only
// extension local, reusing the generated mapping contract for published ports.
internal sealed record NativeContainer(string? Id, string[]? Names, string? Image, string? ImageID,
    Dictionary<string, string>? Labels, string? State, string? Status, PortMapping[]? Ports,
    string? Pod, string? PodName, bool? IsInfra, Dictionary<string, string[]>? ExposedPorts);

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(NativeContainer[]))]
internal partial class NativeInventoryJson : JsonSerializerContext;

public sealed partial class RuntimeClient
{
    static Container DockerRow(ContainerSummary row)
    {
        var ports = new ContainerPorts();
        foreach (var p in row.Ports ?? [])
            ports.Add(p.IP, p.PublicPort, p.PrivatePort, p.Type ?? "", 1);
        return new Container(Full(row.Id), [.. row.Names ?? []], row.Image, row.ImageID, row.State, row.Status,
            row.Labels?.ToImmutableDictionary(), null, null, null, [.. ports.Published])
            { ExposedPorts = [.. ports.Exposed] };
    }

    static Container NativeRow(NativeContainer row)
    {
        var ports = new ContainerPorts();
        foreach (var p in row.Ports ?? [])
            ports.Add(p.host_ip, p.host_port, p.container_port, p.protocol ?? "tcp", p.range ?? 1);
        if (row.ExposedPorts != null)
        {
            int remaining = 1024;
            foreach (var (key, protocols) in row.ExposedPorts)
            {
                if (!ushort.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var target) || target == 0)
                    throw new InvalidDataException("Invalid exposed port");
                if (protocols == null) throw new InvalidDataException("Invalid exposed protocols");
                if ((remaining -= protocols.Length) < 0) throw new EngineDataLimitException();
                foreach (var protocol in protocols)
                {
                    if (protocol is not ("tcp" or "udp" or "sctp")) throw new InvalidDataException("Invalid exposed protocol");
                    if (ports.Published.Any(b => b.Target > 0 && target >= b.Target && target - b.Target < b.Count &&
                        b.Supports(protocol))) continue;
                    ports.Add(null, null, target, protocol, 1);
                }
            }
        }
        return new Container(Full(row.Id), [.. row.Names ?? []], row.Image, row.ImageID, row.State, row.Status,
            row.Labels?.ToImmutableDictionary(), string.IsNullOrEmpty(row.Pod) ? null : Full(row.Pod),
            row.PodName, row.IsInfra, [.. ports.Published]) { ExposedPorts = [.. ports.Exposed] };
    }

    sealed class ContainerPorts
    {
        public readonly List<Binding> Published = [];
        public readonly List<ExposedPort> Exposed = [];

        public void Add(string? address, long? host, long? target, string protocol, long count)
        {
            if (count == 0) count = 1;
            if (count is < 1 or > 65535 || host is < 0 || target is < 0 ||
                host > 65536 - count || target > 65536 - count)
                throw new InvalidDataException("Invalid port range");
            if (Published.Count + Exposed.Count >= 1024) throw new EngineDataLimitException();
            if (host > 0) Published.Add(new(address, host.Value, target ?? 0, protocol, count));
            else if (target > 0) Exposed.Add(new(target.Value, protocol, count));
        }
    }
}
