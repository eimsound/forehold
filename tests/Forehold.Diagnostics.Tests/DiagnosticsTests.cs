using Xunit;

namespace Forehold.Diagnostics.Tests;

public class DiagnosticsTests
{
    static readonly Instance A = new("local", Guid.NewGuid(), "uid", "id");
    static readonly Instance B = new("remote", Guid.NewGuid(), "uid", "id");
    static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;

    [Theory]
    [InlineData(DigestKind.Configuration, DigestKind.Configuration, "a", Match.Equal)]
    [InlineData(DigestKind.Configuration, DigestKind.Configuration, "b", Match.Different)]
    [InlineData(DigestKind.Configuration, DigestKind.Manifest, "a", Match.Incomparable)]
    [InlineData(DigestKind.Manifest, DigestKind.Manifest, "a", Match.Unknown)]
    [InlineData(DigestKind.Index, DigestKind.Index, "a", Match.Unknown)]
    public void DigestsWithoutPlatform(DigestKind left, DigestKind right, string value, Match expected)
    {
        var a = new Evidence(A, new(left, "a", null), null, [], [], []);
        var b = a with { Source = B, Digest = new(right, value, null) };
        Assert.Equal(expected, a.Compare(b).Digest);
    }

    [Fact]
    public void TagsDoNotEstablishDigestEquality()
    {
        var digest = new ImageDigest(DigestKind.Manifest, "a", "linux/amd64");
        var a = new Evidence(A, digest, "stable", [], [], []);
        var b = a with { Source = B, Digest = null };
        Assert.Equal(Match.Equal, a.Compare(b).Tag);
        Assert.Equal(Match.Unknown, a.Compare(b).Digest);
        Assert.Equal(Match.Incomparable, a.Compare(b with { Digest = digest with { Kind = DigestKind.Configuration } }).Digest);
        Assert.Equal(Match.Incomparable, a.Compare(b with { Digest = digest with { Platform = "linux/arm64" } }).Digest);
        Assert.Equal(Match.Different, a.Compare(b with { Digest = digest with { Value = "b" } }).Digest);
        Assert.Equal(Match.Equal, a.Compare(b with { Digest = digest, Tag = "other" }).Digest);
    }

    [Fact]
    public void ScopeAndMissingEvidenceSurviveComparison()
    {
        var mount = new Mount("node1", "bind", "/tmp", "/data", true);
        var port = new Port("node1", "127.0.0.1", 80, 80, "tcp");
        var a = new Evidence(A, null, null, ["PATH"], [mount], [port]);
        var known = a with { MountsState = EvidenceState.Known };
        Assert.Equal(a, known);
        Assert.Equal(a.GetHashCode(), known.GetHashCode());
        var b = new Evidence(B, null, null, null, [mount with { HostScope = "node2" }], [port with { HostScope = "node2" }]);
        var result = a.Compare(b);
        Assert.Null(result.EnvironmentKeys);
        Assert.Equal(mount, Assert.Single(result.Mounts!.LeftOnly));
        Assert.Equal("node2", Assert.Single(result.Ports!.RightOnly).HostScope);
        Assert.Equal("PATH", Assert.Single(a.Compare(b with { EnvironmentKeys = [] }).EnvironmentKeys!.LeftOnly));
        Assert.Throws<ArgumentException>(() => a.Compare(b with { EnvironmentKeys = ["KEY=value"] }));
    }

    [Theory]
    [InlineData("bind", "/home/a dir/source")]
    [InlineData("volume", "cache")]
    [InlineData("npipe", @"\.\pipe\engine")]
    [InlineData("tmpfs", "tmpfs")]
    public void RawEvidence(string kind, string source)
    {
        var mount = new Mount("host", kind, source, "/dest", false);
        var legacy = new Evidence(A, null, null, ["TOKEN"], [mount], []);
        var a = legacy with
        {
            Environment = System.Collections.Immutable.ImmutableDictionary<string, string>.Empty.Add("TOKEN", "raw=1\n2"),
            EnvironmentState = EvidenceState.Known,
            RawJson = """{"password":"unmodified"}""", RawJsonState = EvidenceState.Known
        };
        Assert.Equal("""{"password":"unmodified"}""", a.RawJson);
        Assert.Equal(Match.Unknown, a.Compare(legacy).EnvironmentMatch);
        Assert.Equal(Match.Equal, a.Compare(a).EnvironmentMatch);
        Assert.Equal(Match.Equal, a.Compare(a).MountsMatch);
        var b = a with { Environment = a.Environment.SetItem("TOKEN", ""), Mounts = [mount with { Source = source + "2" }] };
        Assert.Equal(Match.Different, a.Compare(b).EnvironmentMatch);
        Assert.Equal("raw=1\n2", Assert.Single(a.Compare(b).Environment!.LeftOnly).Value);
        Assert.Equal(Match.Different, a.Compare(b).MountsMatch);
        var empty = a with { Environment = a.Environment.Clear(), Mounts = [] };
        Assert.Equal(Match.Equal, empty.Compare(empty).EnvironmentMatch);
        Assert.Equal(Match.Equal, empty.Compare(empty).MountsMatch);
        Assert.Equal(Match.Unknown, a.Compare(a with { Mounts = [mount with { Source = "" }] }).MountsMatch);
        foreach (var state in new[] { EvidenceState.Unread, EvidenceState.Denied, EvidenceState.Truncated })
        {
            var partial = empty with { EnvironmentState = state, MountsState = state };
            Assert.Equal(Match.Unknown, partial.Compare(empty).EnvironmentMatch);
            Assert.Equal(Match.Unknown, empty.Compare(partial).MountsMatch);
            Assert.Equal(Match.Unknown, a.Compare(a with { Mounts = [mount with { SourceState = state }] }).MountsMatch);
        }
    }

    [Fact]
    public void LogsKeepArrivalOrderAndRejectLateSources()
    {
        var logs = new Logs([A, B], 2, 4);
        var line = new LogEntry(A, Now, Now, Channel.Stdout, "Test", null);
        Assert.True(logs.Append(line));
        logs.Append(line with { Source = B, SourceTime = Now.AddDays(-1) });
        var snapshot = logs.Read();
        logs.Append(line with { Text = "too long" });
        Assert.Equal(A, snapshot[0].Source);
        Assert.Equal(B, logs.Read()[0].Source);
        Assert.Equal(1, logs.Status(A).Evicted);
        Assert.Equal(LogGap.Oversized, Assert.Single(logs.Read(contains: "missing")).Gap);
        Assert.Single(logs.Read(B, Channel.Stdout, "TEST"));
        logs.End(A, true);
        Assert.Equal(StreamState.Replaced, logs.Status(A).State);
        Assert.False(logs.Append(line));
        Assert.False(logs.Append(line with { Source = new("local", Guid.NewGuid(), "uid", "id") }));
        Assert.True(logs.Append(line with { Source = B }));
        logs.End(B);
        Assert.Equal(StreamState.Ended, logs.Status(B).State);
    }

    [Fact]
    public void MetricsNeverFillGapsOrMixInstances()
    {
        var age = TimeSpan.FromSeconds(5);
        var series = new Metrics(A, Metric.CpuMillicores, 2);
        var sample = new Sample(A, series.Metric, Now, age, 0, null);
        Assert.Equal(Freshness.Empty, series.Status(Now, age));
        Assert.True(series.Append(sample));
        Assert.Equal(Freshness.Current, series.Status(Now + age, age));
        Assert.Equal(Freshness.Stale, series.Status(Now + age + age, age));
        Assert.False(series.Append(sample with { Source = new("local", A.Generation, "uid", "new") }));
        Assert.False(series.Append(sample with { Metric = Metric.CpuPercentOfOneCore }));
        series.Append(sample with { At = Now + age, Value = null, Gap = MetricGap.Forbidden });
        Assert.Equal(Freshness.Gap, series.Status(Now + age, age));
        Assert.False(series.Append(sample));
        series.Append(sample with { At = Now + age + age });
        Assert.Equal(2, series.Read().Length);
        Assert.Null(series.Read()[0].Value);
    }
}
