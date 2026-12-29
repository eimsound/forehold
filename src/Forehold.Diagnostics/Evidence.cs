using System.Collections.Immutable;

namespace Forehold.Diagnostics;

public sealed record Instance
{
    public string Profile { get; }
    public Guid Generation { get; }
    public string WorkloadId { get; }
    public string ContainerInstanceId { get; }

    public Instance(string profile, Guid generation, string workloadId, string containerInstanceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profile);
        ArgumentException.ThrowIfNullOrWhiteSpace(workloadId);
        ArgumentException.ThrowIfNullOrWhiteSpace(containerInstanceId);
        (Profile, Generation, WorkloadId, ContainerInstanceId) =
            (profile, generation, workloadId, containerInstanceId);
    }
}

public enum DigestKind { Index, Manifest, Configuration }
public sealed record ImageDigest(DigestKind Kind, string Value, string? Platform);
public enum EvidenceState { Unread, Known, Denied, Truncated }
public sealed record Mount(string HostScope, string Kind, string Source, string Target, bool ReadOnly)
{
    // Legacy projections use an empty source when they did not read it.
    public EvidenceState SourceState { get; init; } =
        string.IsNullOrEmpty(Source) ? EvidenceState.Unread : EvidenceState.Known;
}
public sealed record Port(string HostScope, string Address, int Published, int Target, string Protocol);
public enum Match { Unknown, Equal, Different, Incomparable }

public sealed record Difference<T>(ImmutableHashSet<T> LeftOnly, ImmutableHashSet<T> RightOnly)
{
    internal static Difference<T>? Between(ImmutableHashSet<T>? left, ImmutableHashSet<T>? right)
    {
        if (left is null || right is null) return null;
        left = left.WithComparer(EqualityComparer<T>.Default);
        right = right.WithComparer(EqualityComparer<T>.Default);
        return new(left.Except(right), right.Except(left));
    }
}

public sealed record Evidence(Instance Source, ImageDigest? Digest, string? Tag,
    ImmutableHashSet<string>? EnvironmentKeys, ImmutableHashSet<Mount>? Mounts,
    ImmutableHashSet<Port>? Ports)
{
    public ImmutableDictionary<string, string>? Environment { get; init; }
    public EvidenceState EnvironmentState { get; init; }
    public string? RawJson { get; init; }
    public EvidenceState RawJsonState { get; init; }
    private EvidenceState? mountsState;
    private EvidenceState DefaultMountsState => Mounts is null ? EvidenceState.Unread : EvidenceState.Known;
    public EvidenceState MountsState
    {
        get => mountsState ?? DefaultMountsState;
        init => mountsState = value == DefaultMountsState ? null : value;
    }

    public Comparison Compare(Evidence other)
    {
        Validate();
        other.Validate();
        return new(this, other);
    }

    private void Validate()
    {
        ArgumentNullException.ThrowIfNull(Source);
        if (EnvironmentKeys?.Any(k => string.IsNullOrEmpty(k) || k.Contains('=')) == true)
            throw new ArgumentException("Expected environment keys only.");
        if (Mounts?.Any(m => string.IsNullOrWhiteSpace(m.HostScope)) == true ||
            Ports?.Any(p => string.IsNullOrWhiteSpace(p.HostScope)) == true)
            throw new ArgumentException("Host scope required.");
    }
}

public sealed class Comparison
{
    public Evidence Left { get; }
    public Evidence Right { get; }
    public Match Digest { get; }
    public Match Tag { get; }
    public Difference<string>? EnvironmentKeys { get; }
    public Difference<KeyValuePair<string, string>>? Environment { get; }
    public Match EnvironmentMatch => Status(Environment);
    public Match MountsMatch => Status(Mounts);
    public Difference<Mount>? Mounts { get; }
    public Difference<Port>? Ports { get; }

    internal Comparison(Evidence left, Evidence right)
    {
        Left = left;
        Right = right;
        Tag = CompareText(left.Tag, right.Tag);
        var a = left.Digest;
        var b = right.Digest;
        Digest = a is null || b is null ? Match.Unknown
            : a.Kind != b.Kind ? Match.Incomparable
            : a.Kind == DigestKind.Configuration ? CompareText(a.Value, b.Value)
            : string.IsNullOrWhiteSpace(a.Platform) || string.IsNullOrWhiteSpace(b.Platform) ? Match.Unknown
            : a.Platform != b.Platform ? Match.Incomparable
            : CompareText(a.Value, b.Value);
        EnvironmentKeys = Difference<string>.Between(left.EnvironmentKeys, right.EnvironmentKeys);
        Environment = Difference<KeyValuePair<string, string>>.Between(Values(left), Values(right));
        Mounts = Difference<Mount>.Between(CompleteMounts(left), CompleteMounts(right));
        Ports = Difference<Port>.Between(left.Ports, right.Ports);
    }

    private static Match Status<T>(Difference<T>? difference) => difference == null ? Match.Unknown
        : difference.LeftOnly.IsEmpty && difference.RightOnly.IsEmpty ? Match.Equal : Match.Different;

    private static ImmutableHashSet<KeyValuePair<string, string>>? Values(Evidence item) =>
        item.EnvironmentState == EvidenceState.Known && item.Environment != null &&
        item.Environment.All(pair => pair.Value != null) ? item.Environment.ToImmutableHashSet() : null;

    private static ImmutableHashSet<Mount>? CompleteMounts(Evidence item) =>
        item.MountsState == EvidenceState.Known && item.Mounts != null &&
        item.Mounts.All(m => m.SourceState == EvidenceState.Known && !string.IsNullOrEmpty(m.Source))
            ? item.Mounts : null;

    private static Match CompareText(string? a, string? b) =>
        string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b) ? Match.Unknown
        : a == b ? Match.Equal : Match.Different;
}
