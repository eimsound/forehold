using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Text;
using System.Text.Json;

namespace Forehold.Runtime;

public sealed record LogTail(string Id, string Output, string Error, bool Merged, bool Truncated);
public sealed record Metrics(string Id, double? CpuPercent, ulong? MemoryBytes, ulong? LimitBytes, ulong? Processes);

public sealed partial class RuntimeClient
{
    public async Task<Metrics> MetricsAsync(string id, CancellationToken token = default)
    {
        Full(id);
        if (Native)
        {
            var report = await Read($"containers/stats?containers={id}&stream=false", Wire.Default.JsonElement, token);
            if (report.TryGetProperty("Error", out var error) && error.ValueKind != JsonValueKind.Null)
                throw new InvalidDataException("Libpod stats failed");
            var row = report.GetProperty("Stats").EnumerateArray().Single().Deserialize(Wire.Default.ContainerStats)!;
            if (row.ContainerID != id) throw new InvalidDataException("Stats identity mismatch");
            return new(id, row.CPU, row.MemUsage, row.MemLimit, row.PIDs);
        }
        var data = await Read($"containers/{id}/stats?stream=false", Wire.Default.JsonElement, token);
        if (data.TryGetProperty("id", out var actual) && actual.GetString() != id)
            throw new InvalidDataException("Stats identity mismatch");
        ulong? Number(params string[] keys)
        {
            var value = data;
            foreach (var key in keys)
                if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(key, out value)) return null;
            return value.GetUInt64();
        }
        var cpu = Number("cpu_stats", "cpu_usage", "total_usage");
        var previous = Number("precpu_stats", "cpu_usage", "total_usage");
        var system = Number("cpu_stats", "system_cpu_usage");
        var before = Number("precpu_stats", "system_cpu_usage");
        var count = Number("cpu_stats", "online_cpus");
        double? percent = system > before && cpu >= previous && count > 0
            ? 100d * (cpu - previous) * count / (system - before) : null;
        return new(id, percent, Number("memory_stats", "usage"), Number("memory_stats", "limit"), Number("pids_stats", "current"));
    }

    public async Task<ImmutableDictionary<string, LogTail>> ComposeLogsAsync(string project,
        IEnumerable<string> services, int tail = 100, int maxBytes = 65536, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(project);
        var selected = services.ToHashSet(StringComparer.Ordinal);
        var logs = ImmutableDictionary.CreateBuilder<string, LogTail>();
        foreach (var c in (await ListContainersAsync(token)).Values)
            if (c.Project == project && !c.OneOff && c.Service is { } service && selected.Contains(service))
                logs.Add(c.Id, await LogsAsync(c.Id, tail, maxBytes, token));
        return logs.ToImmutable();
    }

    public async Task<LogTail> LogsAsync(string id, int tail = 100, int maxBytes = 65536, CancellationToken token = default)
    {
        if (tail is < 1 or > 10000 || maxBytes is < 1 or > 4194304) throw new ArgumentOutOfRangeException();
        var tty = (await InspectAsync(id, token)).Tty ?? throw new InvalidDataException("Missing TTY flag");
        using var timeout = Deadline(token);
        var ct = timeout.Token;
        using var response = await http.GetAsync(prefix + $"containers/{id}/logs?stdout=true&stderr=true&tail={tail}",
            HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var output = new MemoryStream();
        using var error = new MemoryStream();
        var buffer = new byte[8192];
        var header = new byte[8];
        var raw = tty && !Native;
        var truncated = false;
        while (true)
        {
            var destination = output;
            var remaining = 0;
            if (!raw)
            {
                if (await stream.ReadAsync(header.AsMemory(0, 1), ct) == 0) break;
                await stream.ReadExactlyAsync(header.AsMemory(1), ct);
                remaining = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(4));
                if (header[0] is not (1 or 2) || (header[1] | header[2] | header[3]) != 0 || remaining is < 0 or > 16777216)
                    throw new InvalidDataException("Invalid log frame");
                if (remaining == 0) continue;
                if (header[0] == 2 && !tty) destination = error;
            }
            if (maxBytes == 0) { truncated = !raw || await stream.ReadAsync(buffer.AsMemory(0, 1), ct) > 0; break; }
            do
            {
                var length = Math.Min(Math.Min(maxBytes, buffer.Length), raw ? int.MaxValue : remaining);
                if (length == 0) break;
                var read = await stream.ReadAsync(buffer.AsMemory(0, length), ct);
                if (read == 0)
                {
                    if (!raw) throw new EndOfStreamException();
                    break;
                }
                destination.Write(buffer, 0, read);
                maxBytes -= read;
                remaining -= read;
            } while (maxBytes > 0 && (raw || remaining > 0));
            if (raw && maxBytes > 0) break;
            if (remaining > 0) { truncated = true; break; }
        }
        ct.ThrowIfCancellationRequested();
        return new(id, Encoding.UTF8.GetString(output.ToArray()), Encoding.UTF8.GetString(error.ToArray()), tty, truncated);
    }
}
