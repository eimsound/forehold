using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Forehold.Application;
using Forehold.Runtime;

namespace Forehold.Service;

internal sealed partial class EngineGateway
{
    static JsonObject Data<T>(T value, JsonTypeInfo<T> type) =>
        new() { ["data"] = JsonSerializer.SerializeToNode(value, type) };

    static void Limit(int count)
    {
        if (count > 100_000) throw new Failure(413);
    }

    async Task<JsonObject> Read(Selection s, string action, JsonObject request, CancellationToken ct)
    {
        // Apply the desktop field and character limits before retaining any
        // selection or materializing a JSON response. The host caps encoded bytes.
        var remaining = 32_000_000;
        void Budget(string? value)
        {
            if (value is { Length: > 8192 } || (remaining -= value?.Length ?? 0) < 0) throw new Failure(413);
        }

        var reader = s.Reader;
        var json = WorkspaceJson.Default;
        switch (action)
        {
            case "containers":
                var rows = await reader.ListAsync(ct);
                Limit(rows.Length);
                var containers = new ContainerItem[rows.Length];
                for (var i = 0; i < rows.Length; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var r = rows[i];
                    if (r.Ports.Length + r.ExposedPorts.Length > 1024 || r.Names.Length > 1024) throw new Failure(413);
                    Budget(r.Image);
                    Budget(r.State);
                    Budget(r.Status);
                    Budget(r.Project);
                    Budget(r.Service);
                    Budget(r.PodId);
                    Budget(r.PodName);
                    foreach (var port in r.ExposedPorts)
                    {
                        Budget(port.Protocol);
                        if ((remaining -= 48) < 0) throw new Failure(413);
                    }
                    foreach (var name in r.Names) Budget(name);
                    foreach (var port in r.Ports)
                    {
                        Budget(port.Address);
                        Budget(port.Protocol);
                        // Count the numeric fields and JSON structure as well.
                        if ((remaining -= 48) < 0) throw new Failure(413);
                    }
                    containers[i] = ContainerItem.From(r);
                }
                s.Attempt = null;
                s.Rows = rows.ToDictionary(r => r.Source.WorkloadId, r =>
                    new SelectionRow(r.Source, r.Names, r.State,
                        r.ManagedBy != ContainerManager.None || r.Project != null || r.Service != null));
                foreach (var stream in s.Streams.Keys)
                    if (!s.Rows.TryGetValue(stream.Attempt.WorkloadId, out var current) ||
                        current.State != "running") stream.Revoke();
                return Data(containers, json.ContainerItemArray);
            case "images":
                var images = await reader.ImagesAsync(ct);
                Limit(images.Count);
                foreach (var image in images.Values)
                {
                    if (image.Tags.Length > 4096) throw new Failure(413);
                    foreach (var tag in image.Tags) Budget(tag);
                }
                s.Images = images.Keys.ToHashSet();
                return Data(images.Values.ToArray(), json.ImageInfoArray);
            case "networks":
                var networks = await reader.NetworksAsync(ct);
                Limit(networks.Count);
                foreach (var network in networks.Values)
                {
                    Budget(network.Id);
                    Budget(network.Name);
                    Budget(network.Driver);
                    Budget(network.Project);
                }
                return Data(networks.Values.ToArray(), json.NetworkInfoArray);
            case "volumes":
                var volumes = await reader.VolumesAsync(ct);
                Limit(volumes.Count);
                foreach (var volume in volumes.Values)
                {
                    Budget(volume.Name);
                    Budget(volume.Driver);
                    Budget(volume.Project);
                }
                return Data(volumes.Values.ToArray(), json.VolumeInfoArray);
            case "pods" when reader.Kind == EngineKind.Podman:
                var pods = await reader.PodsAsync(ct);
                Limit(pods.Count);
                foreach (var pod in pods.Values)
                {
                    Budget(pod.Name);
                    Budget(pod.Status);
                    Budget(pod.InfraId);
                }
                return Data(pods.Values.ToArray(), json.PodInfoArray);
            case "overview":
                if (!s.Rows.TryGetValue(Field(request, "id"), out var row)) throw new Failure(409);
                s.Attempt = null;
                var overview = await reader.OverviewAsync(row.Source, ct);
                if (overview.Evidence.Source != row.Source) s.Attempt = overview.Evidence.Source;
                foreach (var stream in s.Streams.Keys)
                    if (stream.Attempt.WorkloadId == row.Source.WorkloadId &&
                        (stream.Attempt != s.Attempt || overview.State != "running")) stream.Revoke();
                return Data(overview, json.Overview);
            case "metrics" or "logs":
                if (s.Attempt is not { } attempt || Field(request, "attempt", 1024) != attempt.ContainerInstanceId)
                    throw new Failure(409);
                if (action == "metrics") return Data(await reader.MetricsAsync(attempt, ct), json.Metrics);
                return Data((await reader.LogsAsync(attempt, ct)).ToArray(), json.LogEntryArray);
            default: throw new Failure(404);
        }
    }
}
