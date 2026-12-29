using System.Collections.Immutable;

namespace Forehold.Diagnostics;

public enum StreamState { Active, Ended, Replaced }
public enum Channel { Stdout, Stderr, Combined }
public enum LogGap { Disconnected, Dropped, Oversized }
public sealed record LogEntry(Instance Source, DateTimeOffset Received, DateTimeOffset? SourceTime,
    Channel Channel, string? Text, LogGap? Gap);
public sealed record SourceStatus(StreamState State, long Evicted);

public sealed class Logs
{
    private readonly int capacity;
    private readonly int maxCharacters;
    private readonly Queue<LogEntry> entries = new();
    private readonly Dictionary<Instance, SourceStatus> sources;

    public Logs(IEnumerable<Instance> selection, int capacity, int maxCharacters)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCharacters);
        this.capacity = capacity;
        this.maxCharacters = maxCharacters;
        sources = selection.ToDictionary(s => s, _ => new SourceStatus(StreamState.Active, 0));
    }

    public SourceStatus Status(Instance source) => sources[source];

    public void End(Instance source, bool replaced = false)
    {
        var status = sources[source];
        if (status.State == StreamState.Active)
            sources[source] = status with { State = replaced ? StreamState.Replaced : StreamState.Ended };
    }

    public bool Append(LogEntry entry)
    {
        if (!sources.TryGetValue(entry.Source, out var status) || status.State != StreamState.Active)
            return false;
        if ((entry.Text is null) == (entry.Gap is null))
            throw new ArgumentException("Supply either text or a gap.");
        if (entry.Text?.Length > maxCharacters)
            entry = entry with { Text = null, Gap = LogGap.Oversized };
        if (entries.Count == capacity)
        {
            var source = entries.Dequeue().Source;
            var previous = sources[source];
            sources[source] = previous with { Evicted = previous.Evicted + 1 };
        }
        entries.Enqueue(entry);
        return true;
    }

    public ImmutableArray<LogEntry> Read(Instance? source = null, Channel? channel = null,
        string? contains = null) =>
        [.. entries.Where(e => (source is null || source == e.Source)
            && (channel is null || channel == e.Channel || e.Channel == Channel.Combined && e.Gap.HasValue)
            && (contains is null || e.Gap.HasValue || e.Text!.Contains(contains, StringComparison.OrdinalIgnoreCase)))];
}
