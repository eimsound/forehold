global using Forehold.Connections;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using Forehold.Application;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Xunit;

namespace Forehold.Service.Tests;

public sealed partial class WebAuthTests : IAsyncDisposable
{
    const string Secret = "fixture-password";
    const string Login = "/auth/login", Session = "/auth/session", Logout = "/auth/logout", Profiles = "/workspace/profiles";
    const string Credentials = """{"password":"fixture-password"}""";
    readonly string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
    readonly Clock clock = new();
    readonly Guid tab = Guid.NewGuid();
    WebApplication app = null!;
    HttpClient http = null!;
    X509Certificate2? cert;
    string Site => Path.Combine(root, "site");
    string State => Path.Combine(root, "private");
    string SessionsFile => Path.Combine(State, "sessions.json");
    Workspaces Host => app.Services.GetServices<IHostedService>().OfType<Workspaces>().Single();

    sealed class Clock : TimeProvider
    {
        readonly DateTimeOffset start = DateTimeOffset.UtcNow;
        long ticks;
        public override DateTimeOffset GetUtcNow() => start.AddTicks(Interlocked.Read(ref ticks));
        public override long GetTimestamp() => Interlocked.Read(ref ticks);
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public void Advance(TimeSpan delta) => Interlocked.Add(ref ticks, delta.Ticks);
    }

    static ServiceConfig Fixture() => new([
        Profile.ForTarget(new SocketTarget(SocketKind.Docker), "/fixture/docker"),
        Profile.ForTarget(new SocketTarget(SocketKind.Podman), "/fixture/podman"),
        Profile.ForTarget(new KubeconfigTarget(), "/fixture/config", "dev", preferredNamespace: "test")
    ], TrustLoopback: true, Limit: 3, IdleSeconds: 30);

    public WebAuthTests() => Directory.CreateDirectory(Site);

    async Task Start(string password = Secret, bool persist = false, bool tls = false, ServiceConfig? config = null,
        bool useCookies = false)
    {
        app = Program.Build(config ?? Fixture(), clock: clock, webRoot: Site, password: password,
            authDir: persist ? State : null, dataDir: persist ? Path.Combine(root, "data") : null);
        var handler = new HttpClientHandler { UseCookies = useCookies };
        if (tls)
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
            app.Services.GetRequiredService<IOptions<KestrelServerOptions>>().Value.Listen(IPAddress.Loopback, 0, o => o.UseHttps(cert));
            handler.ServerCertificateCustomValidationCallback = (_, presented, _, _) => cert.Equals(presented);
        }
        else app.Urls.Add("http://127.0.0.1:0");
        await app.StartAsync();
        http = new(handler) { BaseAddress = new(app.Urls.Single()), Timeout = TimeSpan.FromSeconds(10) };
    }

    async Task Stop()
    {
        http.Dispose();
        await app.StopAsync();
        await app.DisposeAsync();
        cert?.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (app != null) await Stop();
        Directory.Delete(root, true);
    }

    async Task<HttpResponseMessage> Post(string path, int expected, string? cookie = null, string body = "{}",
        Guid? page = null, Action<HttpRequestMessage>? edit = null)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, path);
        req.Headers.Add("Origin", http.BaseAddress!.GetLeftPart(UriPartial.Authority));
        req.Headers.Add("X-Forehold-Web", "1");
        req.Headers.Add("X-Forehold-Tab", (page ?? tab).ToString());
        if (cookie != null) req.Headers.Add("Cookie", cookie);
        req.Content = new StringContent(body, Encoding.UTF8, "application/json");
        edit?.Invoke(req);
        var res = await http.SendAsync(req);
        Assert.Equal(expected, (int)res.StatusCode);
        if (expected >= 400) Assert.Empty(await res.Content.ReadAsStringAsync());
        else
        {
            Assert.True(res.Headers.CacheControl!.NoStore);
            if (path.StartsWith("/auth/")) Assert.Equal("{}", await res.Content.ReadAsStringAsync());
        }
        return res;
    }

    static string Cookie(HttpResponseMessage res) => res.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
    async Task<string> SignIn() => Cookie(await Post(Login, 200, body: Credentials));

    [Fact]
    public void Configuration()
    {
        Assert.Equal("p=a", Program.Password(["--password=p=a"], "fallback"));
        Assert.Equal("p", Program.Password(["--password", "p"], null));
        Assert.Equal("env", Program.Password([], "env"));
        Assert.Null(Program.Password([], null));
        Assert.Throws<InvalidDataException>(() => Program.Password(["--password"], "fallback"));
        Assert.Throws<InvalidDataException>(() => Program.Password(["--password=x", "--password=y"], null));
        Assert.Throws<InvalidDataException>(() => Program.Build(Fixture(), webRoot: Site));
        Assert.Throws<InvalidDataException>(() => Program.Build(Fixture(), webRoot: Site, password: " "));
        Assert.Throws<InvalidDataException>(() => Program.Build(Fixture(), webRoot: Site, password: Secret, authDir: Path.Combine(Site, "private")));
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(State, Site);
            Assert.Throws<InvalidDataException>(() => Program.Build(Fixture(), webRoot: Site, password: Secret, authDir: State));
        }
    }

    [Fact]
    public async Task TransportAndCsrf()
    {
        await Start(config: Fixture() with { TrustLoopback = false });
        await Post(Login, 403, body: Credentials, edit: r => r.Headers.Add("X-Forwarded-Proto", "https"));
        await Stop();
        await File.WriteAllTextAsync(Path.Combine(Site, "index.html"), "client");
        await Start(tls: true, config: Fixture() with { TrustLoopback = false });
        using var page = await http.GetAsync("/");
        Assert.Equal("client", await page.Content.ReadAsStringAsync());
        Assert.Equal("same-origin", page.Headers.GetValues("Referrer-Policy").Single());
        await Post(Session, 401);
        await Post(Logout, 401);
        await Post(Profiles, 401);
        await Post(Login, 403, body: Credentials, edit: r => r.Headers.Remove("X-Forehold-Web"));
        await Post(Login, 403, body: Credentials, edit: r => r.Headers.Remove("Origin"));
        await Post(Login, 403, body: Credentials, edit: r => { r.Headers.Remove("Origin"); r.Headers.Add("Origin", "https://other.invalid"); });
        await Post(Login, 403, body: Credentials, edit: r => r.Headers.Add("Sec-Fetch-Site", "cross-site"));
        await Post(Login, 400, body: """{"password":"bad","password":"fixture-password"}""");
        await Post(Login, 401, body: """{"password":"bad"}""");
        await Post(Login + "?query=1", 400, body: Credentials);
        await Post(Login, 415, body: Credentials, edit: r => r.Content = new StringContent(Credentials));
        await Post(Session, 401, edit: r => r.Headers.Authorization = new("Bearer", "fixture"));
        var res = await Post(Login, 200, body: Credentials);
        string header = res.Headers.GetValues("Set-Cookie").Single();
        Assert.StartsWith("__Host-", header);
        foreach (var flag in new[] { "secure", "httponly", "samesite=strict", "max-age=604800", "path=/", "expires=" })
            Assert.Contains(flag, header, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("domain=", header, StringComparison.OrdinalIgnoreCase);
        var token = Cookie(res);
        await Post(Session, 403, token, edit: r => r.Headers.Remove("Origin"));
        await Post(Profiles, 403, token, edit: r => r.Headers.Remove("X-Forehold-Web"));
        await Post("/sessions/d", 404, token);
        await Post("/sessions/d", 404, edit: r => r.Headers.Authorization = new("Bearer", "fixture"));
    }

    [Fact]
    public async Task RollingSevenDaysAndRevocation()
    {
        await Start();
        var original = await SignIn();
        clock.Advance(TimeSpan.FromDays(6));
        var next = Cookie(await Post(Session, 200, original));
        Assert.NotEqual(original, next);
        Assert.False((await Post(Session, 200, original)).Headers.Contains("Set-Cookie"));
        clock.Advance(TimeSpan.FromSeconds(5));
        await Post(Session, 401, original);
        clock.Advance(TimeSpan.FromDays(2));
        var current = Cookie(await Post(Session, 200, next));
        Assert.NotEqual(next, current);
        var expired = Cookie(await Post(Logout, 200, next));
        Assert.EndsWith("=", expired);
        await Post(Session, 401, current);
        await Post(Session, 401, next);
        var another = await SignIn();
        clock.Advance(TimeSpan.FromDays(7));
        await Post(Session, 401, another);
    }

    [Fact]
    public async Task RenewalCoalescesAcrossTabsAndRestart()
    {
        await Start(persist: true);
        var first = await SignIn();
        Task<HttpResponseMessage[]> Burst(string cookie) => Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => Post(Profiles, 200, cookie, page: Guid.NewGuid())));

        var initial = MarkSessions();
        Assert.All(await Burst(first), NoCookie);
        clock.Advance(TimeSpan.FromMinutes(15) - TimeSpan.FromSeconds(1));
        NoCookie(await Post(Session, 200, first));
        Assert.Equal(initial, ReadSessions());

        clock.Advance(TimeSpan.FromSeconds(1));
        var responses = await Burst(first);
        var next = Cookie(Assert.Single(responses, r => r.Headers.Contains("Set-Cookie")));
        Assert.NotEqual(first, next);
        Assert.NotEqual(initial.Data, ReadSessions().Data);

        var rotated = MarkSessions();
        Assert.All(await Burst(next), NoCookie);
        clock.Advance(TimeSpan.FromSeconds(4));
        Assert.All(await Burst(first), NoCookie);
        NoCookie(await Post(Session, 200, next));
        clock.Advance(TimeSpan.FromSeconds(1));
        await Post(Session, 401, first);
        Assert.All(await Burst(next), NoCookie);
        await Stop();
        await Start(persist: true);
        Assert.All(await Burst(next), NoCookie);
        Assert.Equal(rotated, ReadSessions());

        clock.Advance(TimeSpan.FromMinutes(15) - TimeSpan.FromSeconds(5));
        Assert.NotEqual(next, Cookie(await Post(Session, 200, next)));
    }

    static void NoCookie(HttpResponseMessage response) => Assert.False(response.Headers.Contains("Set-Cookie"));

    (DateTime Modified, string Data) ReadSessions() =>
        (File.GetLastWriteTimeUtc(SessionsFile), File.ReadAllText(SessionsFile));

    (DateTime Modified, string Data) MarkSessions()
    {
        // Detect even a byte-identical rewrite with the clock frozen.
        File.SetLastWriteTimeUtc(SessionsFile, DateTime.UnixEpoch.AddYears(40));
        return ReadSessions();
    }

    [Theory]
    [InlineData("denied", 403)]
    [InlineData("error", 502)]
    public async Task FailedWorkspaceCallDoesNotRenew(string action, int status)
    {
        await Start(persist: true);
        Register(() => new Owner(0));
        var token = await SignIn();
        var initial = MarkSessions();
        clock.Advance(TimeSpan.FromMinutes(15));
        var response = await Post("/workspace/fixture/" + action, status, token);
        Assert.Equal(initial, ReadSessions());
        NoCookie(response);
        Assert.NotEqual(token, Cookie(await Post(CallRoute, 200, token)));
    }

    [Fact]
    public async Task GraceEndsAtOriginalExpiry()
    {
        await Start();
        var first = await SignIn();
        clock.Advance(TimeSpan.FromDays(7) - TimeSpan.FromSeconds(1));
        var next = Cookie(await Post(Session, 200, first));
        NoCookie(await Post(Session, 200, first));
        clock.Advance(TimeSpan.FromSeconds(1));
        await Post(Session, 401, first);
        NoCookie(await Post(Session, 200, next));
        clock.Advance(TimeSpan.FromDays(7) - TimeSpan.FromSeconds(1));
        await Post(Session, 401, next);
    }

    [Fact]
    public async Task PersistOnlyDigestsAndInvalidateEvenOnPasswordRollback()
    {
        await Start(persist: true);
        var initial = await SignIn();
        clock.Advance(TimeSpan.FromMinutes(15));
        var active = Cookie(await Post(Session, 200, initial));
        await Stop();
        var data = await File.ReadAllTextAsync(SessionsFile);
        var salt = JsonNode.Parse(data)!["Salt"]!.GetValue<string>();
        Assert.DoesNotContain(Secret, data);
        Assert.DoesNotContain(active.Split('=')[1], data);
        await Start(persist: true);
        await Post(Session, 401, initial);
        NoCookie(await Post(Session, 200, active));
        var other = await SignIn();
        await Post(Logout, 200, other);
        await Stop();
        await Start(persist: true);
        await Post(Session, 401, other);
        NoCookie(await Post(Session, 200, active));
        await Stop();
        await Start(password: "changed", persist: true);
        Assert.NotEqual(salt, JsonNode.Parse(ReadSessions().Data)!["Salt"]!.GetValue<string>());
        await Post(Session, 401, active);
        await Post(Login, 401, body: Credentials);
        await Stop();
        await Start(persist: true);
        await Post(Session, 401, active);
    }

    [Fact]
    public async Task BoundedLoginRate()
    {
        await Start();
        for (int i = 0; i < 12; i++) await Post(Login, 401, body: """{"password":"bad"}""");
        await Post(Login, 429, body: Credentials);
        clock.Advance(TimeSpan.FromMinutes(1));
        await SignIn();
    }

    [Fact]
    public async Task ProfilesAreMetadataOnly()
    {
        await Start();
        var token = await SignIn();
        await Post(Profiles, 400, token, edit: r => r.Headers.Remove("X-Forehold-Tab"));
        await Post(Profiles, 400, token, page: Guid.Empty);
        await Post(Profiles, 400, token, """{"path":"/private"}""");
        await Post(Profiles, 413, token, new string(' ', 2 * 1024 * 1024 + 1));
        var data = await (await Post(Profiles, 200, token)).Content.ReadAsStringAsync();
        Assert.DoesNotContain("private", data);
        var rows = JsonNode.Parse(data)!["profiles"]!.AsArray();
        Assert.Equal(new[] { "docker", "podman", "cluster" }, rows.Select(r => r!["kind"]!.ToString()));
        Assert.All(rows, row => Assert.Equal(6, row!.AsObject().Count));
        Assert.Equal("dev", rows[2]!["context"]!.ToString());
        Assert.Equal("test", rows[2]!["namespace"]!.ToString());
        await Post("/workspace/unknown/open", 404, token);
    }

    [Fact]
    public async Task ProfileEditsPersistAndDiscoveryDoesNotSave()
    {
        await Start(persist: true);
        var cookie = await SignIn();
        var p = Profile.ForTarget(new DockerSshTarget("example"), label: "alias");
        await Post(Profiles + "/save", 200, cookie, System.Text.Json.JsonSerializer.Serialize(p, WorkspaceJson.Default.Profile));
        await Post(Profiles + "/discover", 200, cookie);
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var metadata = Path.Combine(root, "context.json");
        await File.WriteAllTextAsync(metadata, $$$$"""
            {"Name":"remote","Endpoints":{"docker":{"Host":"tcp://{{{{listener.LocalEndpoint}}}}"}}}
            """);
        var request = new JsonObject { ["kind"] = "docker", ["path"] = metadata };
        using var discovery = await Post(Profiles + "/discover", 200, cookie, request.ToJsonString());
        var candidate = Assert.Single(JsonNode.Parse(await discovery.Content.ReadAsStringAsync())!["profiles"]!.AsArray());
        Assert.Equal("docker", (string?)candidate!["kind"]);
        Assert.Contains(listener.LocalEndpoint.ToString()!, candidate.ToJsonString());
        Assert.False(listener.Pending());
        await Stop();
        await Start(persist: true);
        var body = JsonNode.Parse(await (await Post(Profiles, 200, cookie)).Content.ReadAsStringAsync())!;
        var rows = body["profiles"]!.AsArray();
        Assert.Equal(4, rows.Count);
        Assert.Equal(p.Id.ToString(), (string?)rows[3]!["key"]);
        await Post(Profiles + "/remove", 200, cookie, new JsonObject { ["key"] = p.Id.ToString() }.ToJsonString());
        Assert.Equal(3, new ProfileStore(Path.Combine(root, "data", "profiles.json")).Load().Length);
    }
}
