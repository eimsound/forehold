using Forehold.Clusters;
using Forehold.Connections;
using Forehold.Diagnostics;
using Xunit;

namespace Forehold.Application.Tests;

public class PodProjection
{
    [Theory]
    [InlineData("containerd://full", "node")]
    [InlineData("", "")]
    public void SingleContainerMatchesCollectionWithoutInferringMissingFacts(string runtime, string node)
    {
        using var session = new Session();
        var lease = session.Activate(Profile.Create("/fixture"), "endpoint", "identity", "pin");
        var c = new Container
        {
            Name = "prepare", Init = true, Restarts = 3, RuntimeId = runtime, LastRuntimeId = "old",
            Image = "example:v1", ImageId = "sha256:untyped", LastExitCode = 12, LastReason = "Failed",
            Environment = { "PARTIAL" }, PortsKnown = true, MountsKnown = true,
            Mounts = { new VolumeMount { Name = "cache", Target = "/cache", ReadOnly = true } },
            HostPorts = { new HostPort { Address = "::1", Target = 80, Published = 8000, Protocol = "tcp" } }
        };
        var row = new Row { Uid = "uid", Name = "pod", Namespace = "ns", Node = node,
            Containers = { new Container { Name = "app" }, c } };
        var direct = ClusterSession.ProjectPod(row, c, lease);
        var all = ClusterSession.ProjectPods(new Reply { Rows = { row } }, lease);
        var evidence = direct.Overview.Evidence;
        var diff = evidence.Compare(all[1].Overview.Evidence);
        Assert.Equal(new Instance(lease.ProfileId.ToString(), lease.Generation, "uid",
            runtime == "" ? "prepare/3" : runtime), evidence.Source);
        Assert.Equal(diff.Left.Source, diff.Right.Source);
        Assert.Equal(Match.Unknown, diff.Digest);
        Assert.Equal(Match.Equal, diff.Tag);
        Assert.Equal("sha256:untyped", direct.ImageId);
        Assert.True(direct.Init);
        Assert.Equal("old", direct.LastRuntimeId);
        Assert.Equal(12, direct.LastExitCode);
        Assert.Equal("Failed", direct.LastReason);
        Assert.Null(evidence.EnvironmentKeys);
        Assert.Null(evidence.Environment);
        Assert.Equal(EvidenceState.Unread, evidence.EnvironmentState);
        var mount = Assert.Single(evidence.Mounts!);
        Assert.Equal(("cache", "/cache", true), (mount.Source, mount.Target, mount.ReadOnly));
        Assert.Equal($"{lease.ProfileId}/pod/uid", mount.HostScope);
        Assert.Empty(diff.Mounts!.LeftOnly);
        if (node == "") Assert.Null(evidence.Ports);
        else Assert.Equal($"{lease.ProfileId}/node/node", Assert.Single(evidence.Ports!).HostScope);
        session.Invalidate(lease);
        Assert.ThrowsAny<OperationCanceledException>(() => ClusterSession.ProjectPod(row, c, lease));
    }
}
