using System.Collections.Immutable;

namespace Forehold.Diagnostics;

public enum Metric { CpuPercentOfOneCore, CpuMillicores, MemoryBytesIncludingCache, MemoryBytesExcludingCache, WorkingSetBytes }
public enum MetricGap { MissingApi, Forbidden, MissingBaseline, CounterReset, Interrupted }
public enum Freshness { Empty, Current, Gap, Stale }
public sealed record Sample(Instance Source, Metric Metric, DateTimeOffset At, TimeSpan Window,
    double? Value, MetricGap? Gap);

public sealed class Metrics
{
    private readonly Queue<Sample> samples = new();
    private readonly int capacity;
    private Sample? latest;

    public Instance Source { get; }
    public Metric Metric { get; }

    public Metrics(Instance source, Metric metric, int capacity)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        Source = source;
        Metric = metric;
        this.capacity = capacity;
    }

    public bool Append(Sample sample)
    {
        if (sample.Source != Source || sample.Metric != Metric || sample.At < latest?.At)
            return false;
        if ((sample.Value is null) == (sample.Gap is null) || sample.Window < TimeSpan.Zero ||
            sample.Value is double value && (!double.IsFinite(value) || value < 0))
            throw new ArgumentException("Expected a valid measurement or gap.");
        if (samples.Count == capacity) samples.Dequeue();
        samples.Enqueue(sample);
        latest = sample;
        return true;
    }

    public ImmutableArray<Sample> Read() => [.. samples];

    public Freshness Status(DateTimeOffset now, TimeSpan maxAge)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxAge, TimeSpan.Zero);
        if (latest is null) return Freshness.Empty;
        if (latest.Gap.HasValue) return Freshness.Gap;
        return now - latest.At > maxAge ? Freshness.Stale : Freshness.Current;
    }
}
