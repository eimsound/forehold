using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Forehold.Connections;
using Forehold.Runtime;
using Forehold.Transports;
using Xunit;

namespace Forehold.Application.Tests;

public class EngineReviews
{
    sealed class Api(EngineKind kind, string origin) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.True(request.Method == HttpMethod.Get || request.Method == HttpMethod.Head);
            Assert.Equal(origin, request.RequestUri!.GetLeftPart(UriPartial.Authority));
            var body = (kind, request.RequestUri.AbsolutePath) switch
            {
                (EngineKind.Docker, "/_ping") => "",
                (EngineKind.Docker, "/version") => """{"ApiVersion":"1.44"}""",
                (EngineKind.Docker, "/v1.44/containers/json") => "[]",
                (EngineKind.Podman, "/v5.0.0/libpod/info") => """{"version":{"APIVersion":"5.2.0"}}""",
                (EngineKind.Podman, "/v5.0.0/libpod/containers/json") => "[]",
                _ => throw new InvalidDataException()
            };
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }

    static async Task AssertUnpinned(EngineSession engine)
    {
        var profile = engine.Lease.Profile;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => engine.ComposeAsync(new("docker", engine.Lease.Endpoint,
            "engine", "dir", "project", [], "env", []), true));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => engine.PreviewPullAsync("test", "latest"));
        var id = new string('a', 64);
        var source = new Diagnostics.Instance(profile.Id.ToString(), engine.Lease.Generation, id,
            $"{id}/2026-01-01T00:00:00Z");
        var grant = new ExecAuthorization(engine.Lease, ExecPermission.InteractiveShell, engine.Lease.Lifetime);
        var terminal = await Assert.ThrowsAsync<ContainerIOException>(() =>
            engine.PreviewTerminalAsync(source, ContainerShell.Sh, grant));
        Assert.Equal(ContainerIOFailure.Denied, terminal.Reason);
        var follow = await Assert.ThrowsAsync<ContainerIOException>(() =>
            engine.FollowLogsAsync(source, new("fixture", "fixture")).ToListAsync().AsTask());
        Assert.Equal(ContainerIOFailure.Denied, follow.Reason);
    }

    [Theory]
    [InlineData("ssh://devbox")]
    [InlineData("ssh://alice@devbox")]
    [InlineData("ssh://devbox:2200")]
    [InlineData("ssh://alice@devbox:2200")]
    public void SshOverridesRoundTrip(string endpoint)
    {
        foreach (var source in new[] { EngineSource.DockerContext, EngineSource.PodmanConnection })
        {
            var address = source == EngineSource.DockerContext ? endpoint : endpoint + "/run/podman/podman.sock";
            var entry = new DiscoveredTarget(source, "dev", address, EngineProvider.Unknown, EnginePrivilege.Unknown);
            var review = new EngineReview(Profile.ForTarget(entry));
            Assert.Equal(address, review.Endpoint);
            Assert.Equal(entry.Resolve().Target, review.Target);
        }
    }

    [Fact]
    public async Task ApprovedReadersStayRemoteAndExpire()
    {
        var key = Path.Combine(Path.GetTempPath(), "missing");
        var tls = new TlsTarget("https://test:2376", key, key, key);
        using var doc = JsonDocument.Parse("""
            {"Connection":{"Connections":{"dev":{"URI":"ssh://dev@vm:2222/run/user/42/podman/podman.sock","IsMachine":true}}}}
            """);
        var machine = EngineReview.Reference(Discovery.PodmanConnections(doc.RootElement).Single());
        Assert.Equal(EngineProvider.PodmanMachine, machine.Provider);
        Assert.Equal(EnginePrivilege.Rootless, machine.Privilege);
        Assert.Equal(42u, machine.Uid);
        await using var slot = new DesktopSlot(new());
        foreach (var kind in new[] { EngineKind.Docker, EngineKind.Podman })
        {
            var docker = kind == EngineKind.Docker;
            var socketKind = docker ? SocketKind.Docker : SocketKind.Podman;
            ProfileTarget[] targets = [
                new PipeTarget("test") { Kind = socketKind },
                tls with { Kind = socketKind },
                docker ? new DockerSshTarget("vm", "dev", 2222) : machine
            ];
            foreach (var target in targets)
            {
                var profile = Profile.ForTarget(target);
                var review = new EngineReview(profile);
                Assert.Equal(kind, review.Kind);
                if (target == machine)
                {
                    Assert.Equal(machine.Endpoint, review.Endpoint);
                    Assert.Equal(new PodmanSshTarget("vm", "dev", 2222, "/run/user/42/podman/podman.sock"), review.Target);
                }
                var engine = await slot.OpenEngineAsync(profile, review, fixture: () =>
                    new Api(kind, target is TlsTarget ? tls.Origin : "http://localhost"));
                Assert.True(engine.Lease.ReadOnly);
                Assert.False(engine.CanOperate);
                Assert.Throws<UnauthorizedAccessException>(() => engine.OperationFingerprint());
                Assert.Same(profile, engine.Lease.Profile);
                Assert.Equal(review.Endpoint, engine.Lease.Endpoint);
                Assert.Empty(await engine.ListAsync());
                await AssertUnpinned(engine);
                await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                    slot.OpenEngineAsync(profile, review, fixture: () => throw new Exception()));
                Assert.Null(slot.Current);
                Assert.Throws<OperationCanceledException>(engine.Lease.ThrowIfExpired);
            }
        }
    }

    [Fact]
    public async Task FixturesCannotAuthorizeSocketAccess()
    {
        var path = Path.Combine(Path.GetTempPath(), "fixture.sock");
        var direct = Profile.ForTarget(new SocketTarget(SocketKind.Docker), path);
        var forwarded = Profile.ForTarget(new DiscoveredTarget(EngineSource.LocalDocker, "desktop",
            "unix:///fixture.sock", EngineProvider.DockerDesktop, EnginePrivilege.Unknown));
        await using var slot = new DesktopSlot(new());
        await using var owner = new DesktopSlot(new());
        static Api Fixture() => new(EngineKind.Docker, "http://localhost");
        foreach (var profile in new[] { direct, forwarded, Profile.Create(path) })
        {
            var engine = profile == forwarded
                ? await slot.OpenEngineAsync(profile, new(profile), fixture: Fixture)
                : await slot.SocketAsync(profile, EngineKind.Docker, fixture: Fixture);
            Assert.False(engine.CanOperate);
            Assert.Throws<UnauthorizedAccessException>(() => engine.OperationFingerprint());
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                owner.WritableEngineAsync(engine, "docker/engine", "pin"));
            Assert.Null(owner.Current);
        }
    }

    [Fact]
    public async Task RejectChangesBeforeAnyTransport()
    {
        await using var slot = new DesktopSlot(new());
        var original = Profile.ForTarget(new PodmanSshTarget("vm", "dev", 22, "/run/podman/podman.sock"));
        var changed = new Profile(original.Id, "", null,
            new PodmanSshTarget("vm", "dev", 22, "/run/user/42/podman/podman.sock"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            slot.OpenEngineAsync(changed, new(original), fixture: () => throw new Exception()));
        var canceled = new EngineReview(original);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            slot.OpenEngineAsync(original, canceled, new CancellationToken(true), () => throw new Exception()));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            slot.OpenEngineAsync(original, canceled, fixture: () => throw new Exception()));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            slot.SocketAsync(original, EngineKind.Podman, fixture: () => throw new Exception()));
        var p = Path.GetTempPath();
        var tls = new TlsTarget("https://engine", p, p, p);
        await Assert.ThrowsAsync<ArgumentException>(() => slot.TlsAsync(
            Profile.ForTarget(tls with { Kind = SocketKind.Podman }), EngineKind.Docker, new(tls.Origin), p, p, p));
        Assert.Throws<ArgumentException>(() => new EngineReview(Profile.ForTarget(tls)));
        Assert.Throws<ArgumentException>(() => new EngineReview(Profile.ForTarget(new KubeconfigTarget(), p, "dev")));
        Assert.Throws<ArgumentException>(() => new EngineReview(Profile.ForTarget(new SocketTarget(SocketKind.Node), p)));
        Assert.Throws<ArgumentException>(() => new EngineReview(Profile.Create(p)));
        Assert.Null(slot.Current);
    }

    [Fact]
    public void ImportedTcpNeedsExplicitTls()
    {
        using var doc = JsonDocument.Parse("""
            {"Name":"kiri","Endpoints":{"docker":{"Host":"tcp://vm:2376","SkipTLSVerify":false}}}
            """);
        var entry = EngineReview.Reference(Discovery.DockerContexts(doc.RootElement).Single());
        Assert.Equal(EngineProvider.Kiri, entry.Provider);
        Assert.Throws<ArgumentException>(() => new EngineReview(Profile.ForTarget(entry)));
        var path = Path.GetTempPath();
        var tls = new TlsTarget("https://vm:2376", path, path, path) { Kind = SocketKind.Docker };
        Assert.Equal(tls, new EngineReview(Profile.ForTarget(entry with { Tls = tls })).Target);
    }

    static async Task Respond(StreamReader reader, CancellationToken token, string request, string body)
    {
        Assert.Equal(request + " HTTP/1.1", await reader.ReadLineAsync(token));
        while (await reader.ReadLineAsync(token) is { Length: > 0 }) { }
        await reader.BaseStream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(
            $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\n\r\n{body}"), token);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LibpodOverMutualTls(bool mutual)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string Save(string file, string pem)
            {
                var path = Path.Combine(dir.FullName, file);
                File.WriteAllText(path, pem);
                return path;
            }

            var now = DateTimeOffset.UtcNow;
            using var rootKey = RSA.Create(2048);
            var root = new CertificateRequest("CN=root", rootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            root.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            using var ca = root.CreateSelfSigned(now.AddDays(-1), now.AddDays(1));
            using var key = RSA.Create(2048);
            var leaf = new CertificateRequest("CN=test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var san = new SubjectAlternativeNameBuilder();
            san.AddIpAddress(IPAddress.Loopback);
            leaf.CertificateExtensions.Add(san.Build());
            using var issued = leaf.Create(ca, now.AddHours(-1), now.AddHours(1), [1]);
            using var server = issued.CopyWithPrivateKey(key);
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var tls = new TlsTarget($"https://{listener.LocalEndpoint}", Save("ca", ca.ExportCertificatePem()),
                Save("cert", issued.ExportCertificatePem()), Save("key", key.ExportPkcs8PrivateKeyPem()))
                { Kind = SocketKind.Podman };
            var profile = Profile.ForTarget(tls);
            await using var slot = new DesktopSlot(new());
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var token = timeout.Token;
            var open = slot.OpenEngineAsync(profile, new(profile), token);
            using var connection = await listener.AcceptTcpClientAsync(token);
            using var stream = new SslStream(connection.GetStream(), false, (_, cert, _, _) => !mutual || issued.Equals(cert));
            await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                { ServerCertificate = server, ClientCertificateRequired = mutual }, token);
            if (!mutual)
            {
                await Assert.ThrowsAsync<HttpRequestException>(() => open);
                Assert.Null(slot.Current);
                Assert.Equal(0, await stream.ReadAsync(new byte[1], token));
                return;
            }
            using var reader = new StreamReader(stream);
            await Respond(reader, token, "GET /v5.0.0/libpod/info", """{"version":{"APIVersion":"5.1.0"}}""");
            var engine = await open;
            Assert.Equal(tls.Origin, engine.Lease.Endpoint);
            Assert.True(engine.CanOperate);
            Assert.StartsWith("mtls/" + server.GetCertHashString(HashAlgorithmName.SHA256) + "/", engine.OperationFingerprint());
            var list = engine.ListAsync(token);
            await Respond(reader, token, "GET /v5.0.0/libpod/containers/json?all=true", "[]");
            Assert.Empty(await list);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task ContextReadsSelectedSocketOnly()
    {
        if (OperatingSystem.IsWindows()) return;
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "a b.sock");
            using var server = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            server.Bind(new UnixDomainSocketEndPoint(path));
            server.Listen();
            using var doc = JsonDocument.Parse($$$$"""
                {"Name":"colima-work","Endpoints":{"docker":{"Host":"unix://{{{{new Uri(path).AbsolutePath}}}}"}}}
                """);
            var entry = EngineReview.Reference(Discovery.DockerContexts(doc.RootElement).Single());
            Assert.Equal(EngineProvider.Colima, entry.Provider);
            var profile = Profile.ForTarget(entry);
            var review = new EngineReview(profile);
            Assert.Equal(path, review.Endpoint);
            await using var slot = new DesktopSlot(new());
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var token = timeout.Token;
            var opening = slot.OpenEngineAsync(profile, review, token);
            using var connection = await server.AcceptAsync(token);
            using var stream = new NetworkStream(connection);
            using var reader = new StreamReader(stream);
            await Respond(reader, token, "HEAD /_ping", "");
            await Respond(reader, token, "GET /version", """{"ApiVersion":"1.45"}""");
            var session = await opening;
            var list = session.ListAsync(token);
            await Respond(reader, token, "GET /v1.45/containers/json?all=true", "[]");
            Assert.Empty(await list);
            Assert.Equal(entry, session.Lease.Profile.Target);
            Assert.True(session.CanOperate);
            Assert.Equal(RuntimeClient.SocketFingerprint(path), session.OperationFingerprint());
            await slot.DisconnectAsync(session.Lease);
            Assert.Null(slot.Current);
        }
        finally { dir.Delete(true); }
    }
}
