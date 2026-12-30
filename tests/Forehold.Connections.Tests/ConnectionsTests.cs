using Forehold.Connections;
using Xunit;

public class ConnectionsTests
{
    [Fact]
    public void PassiveReferencesRoundTrip()
    {
        using var session = new Session();
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            var store = new ProfileStore(path);
            Assert.Empty(store.Load());
            Assert.False(File.Exists(path));
            var profiles = Enumerable.Range(0, 10).Select(i => Profile.Create("/missing", i == 0 ? "A" : "a")).ToArray();
            store.Save(profiles);
            Assert.Equal(profiles, store.Load());
            var json = File.ReadAllText(path);
            File.WriteAllText(path, json.Replace("\"Id\":", "\"Production\":true,\"Id\":"));
            Assert.Equal(profiles, store.Load());
            store.Save(store.Load());
            Assert.DoesNotContain("\"Production\"", File.ReadAllText(path));
            Assert.Null(session.Current);
            Assert.Throws<InvalidDataException>(() => store.Save([profiles[0], profiles[0]]));
            Assert.Throws<ArgumentException>(() => Profile.Create("relative"));
            File.WriteAllText(path, """[{"token":"unexpected"}]""");
            Assert.Throws<System.Text.Json.JsonException>(() => store.Load());
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void OnlyMatchingGenerationExpires()
    {
        using var a = new Session();
        using var b = new Session();
        var p = Profile.Create("/missing");
        var old = a.Activate(p, "endpoint", "user", "hash");
        var other = b.Activate(p, "endpoint", "user", "hash");
        var next = a.Reconnect(old, "endpoint", "user", "hash");
        Assert.NotEqual(old.Generation, next.Generation);
        Assert.Throws<OperationCanceledException>(old.ThrowIfExpired);
        Assert.False(a.Invalidate(old));
        next.ThrowIfExpired();
        int wins = 0;
        Parallel.For(0, 100, _ => { if (a.Invalidate(next)) Interlocked.Increment(ref wins); });
        Assert.Equal(1, wins);
        other.ThrowIfExpired();
    }
}
