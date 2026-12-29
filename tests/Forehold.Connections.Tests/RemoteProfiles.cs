using Forehold.Connections;
using Xunit;

public sealed class RemoteProfiles
{
    [Fact]
    public void PassiveReferencesKeepSourceAndDestination()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var key = Path.Combine(dir.FullName, "missing");
            var store = new ProfileStore(Path.Combine(dir.FullName, "profiles.json"));
            var tls = new TlsTarget("https://engine:2376", key, key, key) { Kind = SocketKind.Docker };
            Profile[] selected = [
                Profile.ForTarget(new PodmanSshTarget("vm", "dev", 2222, "/run/user/42/podman/podman.sock", key)),
                Profile.ForTarget(new PipeTarget("machine") { Kind = SocketKind.Podman }),
                Profile.ForTarget(tls with { Kind = SocketKind.Podman }),
                Profile.ForTarget(new DiscoveredTarget(EngineSource.DockerContext, "kiri", "tcp://engine:2376",
                    EngineProvider.Kiri, EnginePrivilege.Unknown, TlsDirectory: dir.FullName, SkipTlsVerify: false, Tls: tls)),
                Profile.ForTarget(new DiscoveredTarget(EngineSource.PodmanConnection, "dev",
                    "ssh://dev@vm:2222/run/user/42/podman/podman.sock", EngineProvider.PodmanMachine,
                    EnginePrivilege.Rootless, 42, key)),
                Profile.ForTarget(new KubeconfigTarget(), key, "kiri")
            ];
            store.Save(selected);
            var saved = store.Load();
            Assert.Equal(selected, saved);
            Assert.All(saved[..^1], p => { Assert.Empty(p.LocalPath); Assert.Null(p.Context); });
            Assert.Equal(tls, ((DiscoveredTarget)saved[3].Target!).Resolve().Target);
            Assert.Equal(selected[0].Target, ((DiscoveredTarget)saved[4].Target!).Resolve().Target);
            Assert.False(File.Exists(key));
            Assert.Empty(store.ImportContexts(key, ["kiri"]));
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData("ssh://dev:pass@vm/run/podman/podman.sock")]
    [InlineData("ssh://dev@vm/run/../other")]
    [InlineData("ssh://dev@vm:0/run/podman/podman.sock")]
    [InlineData("ssh://dev@vm")]
    [InlineData("ssh://dev@vm/run/x:/tmp/y")]
    [InlineData("ssh://dev@vm/run/x%20y")]
    [InlineData("ssh://dev@vm/run/$(command)")]
    [InlineData("unix://host/run/x")]
    [InlineData("unix:///%2fserver/pipe")]
    [InlineData("unix:///run/%00")]
    [InlineData("npipe:////host/pipe/name")]
    [InlineData("tcp://user:pass@host:2375")]
    [InlineData("https://host/../")]
    [InlineData("https://host?token")]
    public void RejectMalformedReferences(string endpoint)
    {
        Assert.Throws<ArgumentException>(() => Profile.ForTarget(new DiscoveredTarget(
            EngineSource.PodmanConnection, "test", endpoint, EngineProvider.Unknown, EnginePrivilege.Unknown)));
    }

    [Fact]
    public void NoImplicitTrustOrKindChanges()
    {
        var path = Path.GetTempPath();
        var tls = new TlsTarget("https://host:2376", path, path, path) { Kind = SocketKind.Docker };
        var candidate = new DiscoveredTarget(EngineSource.DockerContext, "docker", "tcp://host:2376",
            EngineProvider.Unknown, EnginePrivilege.Unknown, Tls: tls);
        Assert.Throws<ArgumentException>(() => Profile.ForTarget(candidate with { SkipTlsVerify = true }));
        Assert.Throws<ArgumentException>(() => Profile.ForTarget(candidate with { Tls = tls with { Kind = SocketKind.Podman } }));
        Assert.Throws<ArgumentException>(() => Profile.ForTarget(candidate with { Endpoint = "tcp://other:2376" }));
        Assert.Throws<ArgumentException>(() => Profile.ForTarget(new PipeTarget("test") { Kind = SocketKind.Node }));
        Assert.Throws<ArgumentException>(() => Profile.ForTarget(tls with { Kind = SocketKind.Containerd }));
        Assert.Throws<ArgumentException>(() => Profile.ForTarget(new PodmanSshTarget("vm", "dev", 22, "/run/p", "id")));
    }

    [Fact]
    public void ConfigAliasesAndOverrides()
    {
        var entry = new DiscoveredTarget(EngineSource.DockerContext, "test", "ssh://my-alias",
            EngineProvider.Unknown, EnginePrivilege.Unknown);
        Assert.Equal(new DockerSshTarget("my-alias"), entry.Resolve().Target);
        Assert.Throws<ArgumentException>(() => Profile.ForTarget(new DockerSshTarget("alias", "", 22)));
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var store = new ProfileStore(Path.Combine(directory.FullName, "profiles"));
            Profile[] profiles = [Profile.ForTarget(new DockerSshTarget("_dev+%1")),
                Profile.ForTarget(new PodmanSshTarget("vm:local", "/run/pod.sock")), Profile.ForTarget(entry)];
            store.Save(profiles);
            Assert.Equal(profiles, store.Load());
        }
        finally { directory.Delete(true); }
        foreach (var invalid in new[] { "", "-o", "x y", "x\0", "x\t", "x\u007f", new string('a', 254) })
            Assert.Throws<ArgumentException>(() => Profile.ForTarget(new DockerSshTarget(invalid)));
    }
}
