using Forehold.Connections;
using Xunit;

public sealed class ProfileTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
    private string FileName => Path.Combine(directory, "profiles.json");

    public void Dispose()
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, true);
    }

    [Theory]
    [InlineData(@"\/server/share/key.pem")]
    [InlineData(@"/\server/share/key.pem")]
    [InlineData(@"\\server\share\key.pem")]
    [InlineData("//server/share/key.pem")]
    public void RejectsNetworkPaths(string path)
    {
        Assert.Throws<ArgumentException>(() => Profile.Create(path));
        Assert.Throws<ArgumentException>(() => Profile.Create(path, "dev"));
        Assert.Throws<ArgumentException>(() => Profile.ForTarget(new KubeconfigTarget(), path, "dev"));
        Assert.Throws<ArgumentException>(() => Profile.ForTarget(new SocketTarget(SocketKind.Node), path));
        Assert.Throws<ArgumentException>(() => Profile.ForTarget(new TlsTarget("https://host", directory, directory, path)));
        Assert.Throws<ArgumentException>(() => new ProfileStore(FileName).ImportContexts(path, ["dev"]));
        Assert.False(Directory.Exists(directory));
    }

    [Fact]
    public void TargetsArePassiveAndUpdatesKeepIdentity()
    {
        var store = new ProfileStore(FileName);
        Assert.Empty(store.Load());
        Assert.False(Directory.Exists(directory));
        var path = Path.Combine(directory, "missing");
        Profile[] data = [
            .. Enum.GetValues<SocketKind>().Select(k => Profile.ForTarget(new SocketTarget(k), path)),
            Profile.ForTarget(new PipeTarget("docker_engine")),
            Profile.ForTarget(new DockerSshTarget("host", "user", 22)),
            Profile.ForTarget(new TlsTarget("https://host:2376/", path, path, path)),
            Profile.ForTarget(new KubeconfigTarget(), path, "dev", "cluster", true, "ns")
        ];
        store.Save(data);
        var before = File.ReadAllBytes(FileName);
        Assert.Equal(data, store.Load());
        Assert.Equal(before, File.ReadAllBytes(FileName));
        Assert.False(File.Exists(path));
        data[0] = new Profile(data[0].Id, path, null, new SocketTarget(SocketKind.Podman), "changed");
        store.Update(data[0]);
        Assert.Equal(data, store.Load());
        Assert.Throws<KeyNotFoundException>(() => store.Update(Profile.Create(path)));
    }

    [Fact]
    public void RejectsUnsafeAndIncompleteReferences()
    {
        Assert.Throws<ArgumentException>(() => Profile.ForTarget(new PipeTarget("../remote")));
        Assert.Throws<ArgumentException>(() => Profile.ForTarget(new DockerSshTarget("-oProxyCommand", "user", 22)));
        Assert.Throws<ArgumentException>(() => Profile.ForTarget(new KubeconfigTarget(), directory));
        Assert.Throws<ArgumentException>(() => Profile.ForTarget(new SocketTarget(SocketKind.Node), "//remote/share"));
        Assert.Throws<ArgumentException>(() => Profile.ForTarget(new TlsTarget("https://host", directory, directory, "key")));
        foreach (var origin in new[] { "http://host", "https://a:b@host", "https://host/..", "https://host?token" })
            Assert.Throws<ArgumentException>(() => Profile.ForTarget(new TlsTarget(origin, directory, directory, directory)));
    }

    [Fact]
    public void BatchIsOrderedExactAndAtomic()
    {
        var store = new ProfileStore(FileName);
        var id = Guid.NewGuid();
        Directory.CreateDirectory(directory);
        File.WriteAllText(FileName, $$"""[{"Id":"{{id}}","LocalPath":"{{directory.Replace(@"\", @"\\")}}","Context":"A"}]""");
        var added = store.ImportContexts(directory, ["A", "a", "a", "B"]);
        Assert.Equal(["a", "B"], added.Select(p => p.Context));
        Assert.Empty(store.ImportContexts(directory, ["B", "A", "a"]));
        Assert.Throws<ArgumentException>(() => store.ImportContexts(directory, ["C", " "]));
        Assert.Equal([id, added[0].Id, added[1].Id], store.Load().Select(p => p.Id));
        Assert.Single(store.ImportContexts(FileName, ["A"]));
    }
}
