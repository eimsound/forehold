using System.Collections.Immutable;
using Forehold.Diagnostics;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    internal sealed record CompareRow(string Label, string Result, string A, string B, Match? Verdict = null)
    {
        public bool Matches(string query) => Label.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            A.Contains(query, StringComparison.OrdinalIgnoreCase) || B.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    static string ResultText(Match match) => match switch
    {
        Match.Equal => Local("Equal", "相同"),
        Match.Different => Local("Different", "不同"),
        Match.Incomparable => Local("Incompatible", "不可比"),
        _ => Words.Unknown
    };

    internal static IEnumerable<CompareRow> CompareRows(ComparePin? left, ComparePin? right)
    {
        var diff = left != null && right != null ? left.Evidence.Compare(right.Evidence) : null;
        CompareRow Pair(string label, Func<ComparePin, string?> read, string status = "") =>
            new(label, status, left == null ? "" : Known(read(left)), right == null ? "" : Known(read(right)));
        CompareRow Compared(string label, Func<ComparePin, string?> read, Match? match) =>
            Pair(label, read, match == null ? "" : ResultText(match.Value)) with { Verdict = match };

        yield return Pair(Words.Container, p => p.Pod
            ? $"{p.Namespace}/{p.Name} · {(p.Init ? Words.InitContainer : Words.Container)} · {p.Container}"
            : Local("Engine container", "引擎容器"));
        yield return Pair(Local("Pinned (UTC)", "固定时间 (UTC)"), p => p.Pinned.UtcDateTime.ToString("O"));
        yield return Compared(Words.Digest, p => p.Evidence.Digest?.Value, diff?.Digest);
        yield return Pair(Local("Digest type", "摘要类型"), p => p.Evidence.Digest?.Kind switch
        {
            DigestKind.Manifest => Words.ManifestDigest,
            DigestKind.Configuration => Words.ConfigDigest,
            DigestKind.Index => Words.IndexDigest,
            _ => null
        });
        yield return Pair(Words.Platform, p => p.Evidence.Digest?.Platform);
        yield return Compared(Local("Image reference", "镜像引用"), p => p.Evidence.Tag, diff?.Tag);
        if (left?.Pod == true || right?.Pod == true)
        {
            yield return Pair(Local("Pod image ID", "Pod 镜像 ID"), p => p.ImageId, Local("Untyped", "类型未知"));
            yield return Pair(Local("Pod observed (UTC)", "Pod 观察时间 (UTC)"), p => p.Observed?.UtcDateTime.ToString("O"));
        }
        yield return Pair(Local("Profile ID", "连接 ID"), p => p.Source.Profile);
        yield return Pair(Local("Session generation", "会话代次"), p => p.Source.Generation.ToString());
        yield return Pair(Local("Container ID / Pod UID", "容器 ID / Pod UID"), p => p.Source.WorkloadId);
        yield return Pair(Words.ExecutionID, p => p.Source.ContainerInstanceId);
        if (left?.Pod == true || right?.Pod == true)
            yield return Pair(Words.RestartCount, p => p.Restarts?.ToString());
        Match? host = left == null || right == null ? null :
            left.Host == null || right.Host == null ? Match.Unknown :
            left.Host == right.Host ? Match.Equal : Match.Different;
        yield return Pair(Local("Host scope", "主机范围"), p => p.Host, host switch
        {
            Match.Equal => Local("Same scope", "同一范围"),
            Match.Different => Local("Different host scopes", "主机范围不同"),
            Match.Unknown => Words.Unknown,
            _ => ""
        }) with { Verdict = host };
        yield return Pair(Local("Cached Pod logs", "已缓存的 Pod 日志"),
            p => p.Excerpt ?? Local("No excerpt", "无摘录"), Local("Last 4 lines", "最后 4 行"));

        var a = left?.Evidence;
        var b = right?.Evidence;
        foreach (var row in Sets(Words.Port, a?.Ports, b?.Ports, diff?.Ports,
            p => $"{Publication(p.Address, p.Published, p.Target, p.Protocol)} · {p.HostScope}")) yield return row;
        foreach (var row in Sets(Words.Mount, a?.Mounts, b?.Mounts, diff?.Mounts,
            m => $"{m.Kind} {MountSource(m)} → {m.Target} · {(m.ReadOnly ? Words.ReadOnly : Words.Writable)} · {m.HostScope}")) yield return row;
        yield return Compared(Words.Mount, p => p.Evidence.MountsState.ToString(), diff?.MountsMatch);
        yield return Compared(Words.Environment, p => p.Evidence.EnvironmentState.ToString(), diff?.EnvironmentMatch);
        static ImmutableHashSet<KeyValuePair<string, string>>? Values(Evidence? evidence) =>
            evidence?.EnvironmentState == EvidenceState.Known ? evidence.Environment?.ToImmutableHashSet() : null;
        foreach (var row in Sets(Words.EnvironmentVariable, Values(a), Values(b),
            diff?.Environment, pair => $"{pair.Key}={pair.Value}")) yield return row;
    }

    static string MountSource(Mount m) => m.SourceState == EvidenceState.Known ? m.Source : m.SourceState.ToString();

    static IEnumerable<CompareRow> Sets<T>(string label, ImmutableHashSet<T>? a, ImmutableHashSet<T>? b,
        Difference<T>? diff, Func<T, string> format)
    {
        static string Count(ImmutableHashSet<T>? set) => set == null ? Words.UnknownOrIncomplete :
            set.Count == 0 ? Words.None : set.Count.ToString();
        var verdict = diff == null ? Match.Unknown :
            diff.LeftOnly.Count + diff.RightOnly.Count == 0 ? Match.Equal : Match.Different;
        yield return new(label, ResultText(verdict), Count(a), Count(b), verdict);
        if (a != null)
            foreach (var item in a.OrderBy(format, StringComparer.Ordinal))
            {
                bool shared = diff != null && !diff.LeftOnly.Contains(item);
                var text = format(item);
                yield return new(label, diff == null ? Words.Unknown : shared ? ResultText(Match.Equal) :
                    Local("A only", "仅 A"), text, shared ? text : "", shared ? Match.Equal : verdict);
            }
        if (b != null)
            foreach (var item in (diff?.RightOnly ?? b).Select(format).Order(StringComparer.Ordinal))
                yield return new(label, diff == null ? Words.Unknown : Local("B only", "仅 B"), "", item, verdict);
    }
}
