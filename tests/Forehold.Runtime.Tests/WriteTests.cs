using System.Net.Sockets;
using Forehold.Connections;
using System.Net;
using Xunit;

namespace Forehold.Runtime.Tests;

public class WriteTests
{
    static readonly string Id = new('a', 64), Image = "sha256:" + new string('b', 64);
    static readonly Uri Endpoint = new("https://fixture.test/");
    sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    sealed class Fixture : HttpMessageHandler
    {
        public string? State = "exited";
        public string Ports = "[]", Warnings = "[]";
        public string Labels = "{}";
        public string Engine = "engine";
        public string ContainerId = Id;
        public string? Body, StreamText, Digest;
        public bool Infra;
        public bool Lose, FailStart, Removed, PullOk;
        public readonly List<string> Requests = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.PathAndQuery;
            string content = "";
            var code = HttpStatusCode.OK;
            if (request.Method == HttpMethod.Get || request.Method == HttpMethod.Head)
            {
                content = path switch
                {
                    "/_ping" => "",
                    "/version" => """{"ApiVersion":"1.47"}""",
                    "/v1.47/info" => $$"""{"ID":"{{Engine}}"}""",
                    "/v5.0.0/libpod/info" => """
                        {"version":{"APIVersion":"5.4.2"},"host":{"hostname":"pod","security":{"rootless":true}},"store":{"graphRoot":"root"}}
                        """,
                    "/v1.47/images/json?all=true" or "/v5.0.0/libpod/images/json?all=true" => Removed ? "[]" :
                        $$"""[{"Id":"{{(path.Contains("libpod") ? Image[7..] : Image)}}","RepoTags":["demo:v1"],"RepoDigests":["{{Digest}}"]}]""",
                    "/v1.47/containers/json?all=true" or "/v5.0.0/libpod/containers/json?all=true" =>
                        State == null ? "[]" : $$"""[{"Id":"{{ContainerId}}","State":"{{State}}","ImageID":"{{Image}}","Labels":{{Labels}},"Ports":{{Ports}},"Pod":"{{Id}}","PodName":"demo","IsInfra":{{(Infra ? "true" : "false")}}}]""",
                    _ => throw new InvalidDataException(path)
                };
            }
            else
            {
                Requests.Add(request.Method + " " + path);
                if (Lose) throw new IOException();
                code = HttpStatusCode.NoContent;
                if (path.EndsWith("/start"))
                {
                    if (FailStart) code = HttpStatusCode.Conflict;
                    else State = "running";
                }
                else if (path.Contains("/stop?")) State = "exited";
                else if (path.Contains("containers/create"))
                {
                    Body = await request.Content!.ReadAsStringAsync(ct);
                    State = "created";
                    code = HttpStatusCode.Created;
                    content = $$"""{"Id":"{{Id}}","Warnings":{{Warnings}}}""";
                }
                else if (path.Contains("images/create") || path.Contains("images/pull"))
                {
                    code = HttpStatusCode.OK;
                    content = StreamText ?? (PullOk ? """{"status":"Status: Downloaded newer image for demo:v1"}""" : "{\"status\":\"pulling\"}\n{\"errorDetail\":{\"message\":\"failed\"}}");
                }
                else if (path.Contains("images/")) Removed = true;
                else if (request.Method == HttpMethod.Delete) State = null;
            }
            return new(code) { Content = new StringContent(content) };
        }
    }

    static SessionLease Activate(Session session, bool pod = false, bool readOnly = false) =>
        session.Activate(Profile.Create("/profile"), Endpoint.AbsoluteUri,
            pod ? "podman/pod/root/True" : "docker/engine", "pin", readOnly);

    static Task<RuntimeClient.Writer> Open(SessionLease lease, Fixture fixture, bool pod = false, Clock? clock = null) =>
        RuntimeClient.OpenWithTransportAsync(lease, pod ? EngineKind.Podman : EngineKind.Docker, fixture, Endpoint, "pin", clock);

    [Fact]
    public async Task LeaseAndToken()
    {
        using var session = new Session();
        using var other = new Session();
        var fixture = new Fixture();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Open(Activate(session, readOnly: true), fixture));
        var lease = Activate(session);
        var clock = new Clock();
        using var writer = await Open(lease, fixture, clock: clock);
        await Assert.ThrowsAsync<InvalidDataException>(() => writer.PlanContainerAsync(RuntimeAction.Start, "abc"));
        var plan = await writer.PlanContainerAsync(RuntimeAction.Start, Id);
        Assert.Equal(WriteState.Rejected, (await writer.ConfirmAsync(plan, Activate(other))).State);
        clock.Now += TimeSpan.FromMinutes(1);
        Assert.Equal(WriteState.Rejected, (await writer.ConfirmAsync(plan, lease)).State);
        plan = await writer.PlanContainerAsync(RuntimeAction.Start, Id);
        session.Invalidate(lease);
        Assert.Equal(WriteState.Rejected, (await writer.ConfirmAsync(plan, lease)).State);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Open(lease, fixture));
        Assert.Empty(fixture.Requests);
    }

    [Theory]
    [InlineData("id")]
    [InlineData("state")]
    [InlineData("engine")]
    public async Task Recheck(string change)
    {
        using var session = new Session();
        var lease = Activate(session);
        var fixture = new Fixture();
        using var writer = await Open(lease, fixture);
        var plan = await writer.PlanContainerAsync(RuntimeAction.Start, Id);
        switch (change)
        {
            case "id": fixture.ContainerId = new('c', 64); break;
            case "state": fixture.State = "created"; break;
            case "engine": fixture.Engine = "changed"; break;
        }
        Assert.Equal(WriteState.Rejected, (await writer.ConfirmAsync(plan, lease)).State);
        Assert.Empty(fixture.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Lifecycle(bool pod)
    {
        using var session = new Session();
        var lease = Activate(session, pod);
        var fixture = new Fixture();
        using var writer = await Open(lease, fixture, pod);
        foreach (var action in new[] { RuntimeAction.Start, RuntimeAction.Restart, RuntimeAction.Stop, RuntimeAction.DeleteExited })
            Assert.Equal(WriteState.Succeeded, (await writer.ConfirmAsync(await writer.PlanContainerAsync(action, Id), lease)).State);
        var path = (pod ? "/v5.0.0/libpod/" : "/v1.47/") + "containers/" + Id;
        Assert.Equal([$"POST {path}/start",$"POST {path}/restart?t=10",
            $"POST {path}/stop?{(pod ? "timeout" : "t")}=10",$"DELETE {path}?force=false&v=false"], fixture.Requests);
    }

    [Fact]
    public async Task UnknownIsConsumed()
    {
        using var session = new Session();
        var lease = Activate(session);
        var fixture = new Fixture { Lose = true };
        using var writer = await Open(lease, fixture);
        var plan = await writer.PlanContainerAsync(RuntimeAction.Start, Id);
        Assert.Equal(WriteState.Unknown, (await writer.ConfirmAsync(plan, lease)).State);
        Assert.Equal(WriteState.Rejected, (await writer.ConfirmAsync(plan, lease)).State);
        Assert.Single(fixture.Requests);
    }

    [Fact]
    public async Task DockerImagesAndCreate()
    {
        using var session = new Session();
        var lease = Activate(session);
        var fixture = new Fixture { FailStart = true };
        using var writer = await Open(lease, fixture);
        await Assert.ThrowsAsync<InvalidOperationException>(() => writer.PlanRemoveImageAsync(Image));
        Assert.Equal(WriteState.Failed, (await writer.ConfirmAsync(writer.PlanPull("demo", "v1"), lease)).State);
        var options = new CreateOptions("demo", Image, ["serve"], new Dictionary<string, string> { { "KEY", "secret" } },
            new Dictionary<int, int> { { 8080, 80 } }, new Dictionary<string, string> { { "data", "/data" } }, "always", 500000000, 10000000, true);
        var plan = await writer.PlanCreateAsync(options);
        options.Command[0] = "changed";
        Assert.Contains("KEY=secret", plan.Preview);
        var result = await writer.ConfirmAsync(plan, lease);
        Assert.Equal(WriteState.Partial, result.State);
        Assert.Equal(Id, result.Id);
        Assert.Contains("KEY=secret", fixture.Body);
        Assert.Contains("127.0.0.1", fixture.Body);
        Assert.Contains("serve", fixture.Body);
        Assert.DoesNotContain("Privileged", fixture.Body);
        fixture.PullOk = true;
        var pulled = await writer.ConfirmAsync(writer.PlanPull("demo", "v1"), lease);
        Assert.Equal(WriteState.Succeeded, pulled.State);
        Assert.Equal(Image, pulled.Id);
        fixture.FailStart = false;
        fixture.State = null;
        fixture.Ports = Published;
        var started = await writer.ConfirmAsync(await writer.PlanCreateAsync(options), lease);
        Assert.Equal(WriteState.Succeeded, started.State);
        Assert.Equal("running", started.Observed?.State);
        fixture.State = null;
        Assert.Equal(WriteState.Succeeded, (await writer.ConfirmAsync(await writer.PlanRemoveImageAsync(Image), lease)).State);
    }

    const string Published = """[{"IP":"127.0.0.1","PublicPort":8080,"PrivatePort":80,"Type":"tcp"}]""";

    [Theory]
    [InlineData("missing")]
    [InlineData("wildcard")]
    [InlineData("protocol")]
    [InlineData("unknown")]
    [InlineData("host")]
    [InlineData("target")]
    [InlineData("extra")]
    [InlineData("warning")]
    [InlineData("warningWithoutStart")]
    public async Task IncompleteCreate(string scenario)
    {
        using var session = new Session();
        var lease = Activate(session);
        var fixture = new Fixture { State = null, Ports = scenario switch
        {
            "missing" => "[]",
            "wildcard" => Published.Replace("127.0.0.1", "0.0.0.0"),
            "protocol" => Published.Replace("tcp", "udp"),
            "unknown" => Published.Replace("tcp", ""),
            "host" => Published.Replace("8080", "8081"),
            "target" => Published.Replace(":80,", ":81,"),
            "extra" => Published[..^1] + "," + Published[1..],
            _ => Published
        }};
        bool warned = scenario.StartsWith("warning", StringComparison.Ordinal);
        if (warned) fixture.Warnings = """["memory limit ignored KEY=secret"]""";
        using var writer = await Open(lease, fixture);
        var plan = await writer.PlanCreateAsync(new("demo", Image, [], new Dictionary<string, string>(),
            new Dictionary<int, int> { [8080] = 80 }, new Dictionary<string, string>(), Start: scenario != "warningWithoutStart"));
        var result = await writer.ConfirmAsync(plan, lease);
        Assert.Equal(WriteState.Partial, result.State);
        Assert.Equal(Id, result.Id);
        if (warned)
        {
            Assert.Contains("limit", result.Warning);
            Assert.DoesNotContain("secret", result.Warning);
        }
        else Assert.Null(result.Warning);
    }

    [Theory]
    [InlineData("pulling", WriteState.Unknown)]
    [InlineData("Pull complete", WriteState.Unknown)]
    [InlineData("Status: Downloaded newer image for demo:v2", WriteState.Unknown)]
    [InlineData("Status: Image is up to date for demo:v1", WriteState.Succeeded)]
    [InlineData("Status: Image is up to date for demo:v1", WriteState.Failed, true)]
    public async Task CachedPull(string progress, WriteState expected, bool error = false)
    {
        using var session = new Session();
        var lease = Activate(session);
        var fixture = new Fixture { StreamText = $$"""{"status":"{{progress}}"}""" +
            (error ? "\n{\"error\":\"failed\"}" : "") };
        using var writer = await Open(lease, fixture);
        var plan = writer.PlanPull("demo", "v1");
        Assert.Equal(expected, (await writer.ConfirmAsync(plan, lease)).State);
        Assert.Equal(WriteState.Rejected, (await writer.ConfirmAsync(plan, lease)).State);
    }

    [Fact]
    public async Task RejectPlaintextIncludingLoopback()
    {
        using var session = new Session();
        var uri = new Uri("http://localhost/");
        var lease = session.Activate(Profile.Create("/profile"), uri.AbsoluteUri, "docker/engine", "pin", false);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            RuntimeClient.OpenWriterAsync(lease, EngineKind.Docker, uri));
    }

    [Fact]
    public async Task TypedLeaseCannotBypassReviewedTransport()
    {
        var uri = new Uri("https://127.0.0.1:1/");
        string path = Path.GetTempPath();
        var profile = Profile.ForTarget(new TlsTarget(uri.AbsoluteUri, path, path, path) { Kind = SocketKind.Podman });
        using var session = new Session();
        var lease = session.Activate(profile, uri.AbsoluteUri, "docker/engine", "pin", false);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            RuntimeClient.OpenWriterAsync(lease, EngineKind.Docker, uri));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            RuntimeClient.OpenWriterAsync(lease, EngineKind.Podman, uri));
        using var fixture = new Fixture();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            RuntimeClient.OpenWithTransportAsync(lease, EngineKind.Docker, fixture, uri, "pin"));
    }

    [Fact]
    public void SocketFingerprintFollowsAliasesAndRejectsNonSockets()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "engine.sock");
            var alias = Path.Combine(dir.FullName, "alias.sock");
            using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listener.Bind(new UnixDomainSocketEndPoint(path));
            File.CreateSymbolicLink(alias, path);
            Assert.Equal(RuntimeClient.SocketFingerprint(path), RuntimeClient.SocketFingerprint(alias));
            File.Delete(alias);
            File.WriteAllText(alias, "");
            Assert.Throws<IOException>(() => RuntimeClient.SocketFingerprint(alias));
            Assert.Throws<ArgumentException>(() => RuntimeClient.SocketFingerprint(path + '\0'));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task ReplacedSocketAfterPreflightNeverReceivesPost()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;
        string path = "/tmp/" + Guid.NewGuid().ToString("N");
        var endpoint = new UnixDomainSocketEndPoint(path);
        using var original = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        using var replacement = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        original.Bind(endpoint);
        original.Listen();
        string pin = RuntimeClient.SocketFingerprint(path);
        using var session = new Session();
        var lease = session.Activate(Profile.Create("/profile"), path, "docker/engine", pin, false);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        async Task Serve()
        {
            for (int i = 0; i < 4; i++)
            {
                using var socket = await original.AcceptAsync(timeout.Token);
                using var stream = new NetworkStream(socket);
                using var reader = new StreamReader(stream);
                while (await reader.ReadLineAsync(timeout.Token) is { Length: > 0 }) { }
                string body = i switch { 0 => "", 1 => """{"ApiVersion":"1.47"}""", _ => """{"ID":"engine"}""" };
                if (i == 3)
                {
                    File.Delete(path);
                    replacement.Bind(endpoint);
                    replacement.Listen();
                }
                await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Length: {body.Length}\r\n\r\n{body}"));
            }
        }
        var server = Serve();
        using var writer = await RuntimeClient.OpenSocketWriterAsync(lease, EngineKind.Docker, path, pin);
        var plan = writer.PlanPull("demo", "v1");
        var result = await writer.ConfirmAsync(plan, lease, timeout.Token);
        await server;
        Assert.Equal(WriteState.Unknown, result.State);
        Assert.False(replacement.Poll(0, SelectMode.SelectRead));
        Assert.Equal(WriteState.Rejected, (await writer.ConfirmAsync(plan, lease)).State);
    }

    [Theory]
    [InlineData("created", false)]
    [InlineData("configured", false)]
    [InlineData("dead", false)]
    [InlineData("stopped", false)]
    [InlineData("exited", false)]
    [InlineData("running", true)]
    [InlineData("paused", true)]
    public async Task DeleteManagedContainers(string state, bool force)
    {
        foreach (bool pod in new[] { true, false })
        {
            using var session = new Session();
            var lease = Activate(session, pod);
            var fixture = new Fixture { State = state, Infra = true,
                Labels = """{"com.docker.compose.project":"demo","custom":"value","io.kubernetes.foo":"x"}""" };
            using var writer = await Open(lease, fixture, pod);
            if (force) await Assert.ThrowsAsync<InvalidOperationException>(() =>
                writer.PlanContainerAsync(RuntimeAction.DeleteExited, Id));
            var plan = await writer.PlanContainerAsync(force ? RuntimeAction.DeleteForce : RuntimeAction.DeleteExited, Id);
            Assert.Contains("retain volumes", plan.Preview);
            if (force) Assert.Contains("termination", plan.Preview);
            fixture.Labels = "null";
            Assert.Equal(WriteState.Succeeded, (await writer.ConfirmAsync(plan, lease)).State);
            Assert.EndsWith(force ? "?force=true&v=false" : "?force=false&v=false", Assert.Single(fixture.Requests));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PrivateDigestPullAndReferencedImageRemoval(bool pod)
    {
        using var session = new Session();
        var lease = Activate(session, pod);
        const string repo = "private.test:5000/team/demo";
        string digest = "sha256:" + new string('f', 64);
        string reference = repo + "@" + digest;
        var fixture = new Fixture { State = "stopped", Digest = reference,
            StreamText = pod ? "{\"stream\":\"progress\"}\n" + $$"""{"images":["{{Image[7..]}}"]}"""
                : $$"""{"status":"Status: Downloaded newer image for {{reference}}"}""" };
        using var writer = await Open(lease, fixture, pod);
        Assert.Contains(reference, writer.PlanPull(reference).Preview);
        Assert.Contains("platform=linux/amd64", writer.PlanPull(reference, platform: "linux/amd64").Preview);
        Assert.Throws<ArgumentException>(() => writer.PlanPull("host:70000/name", "latest"));
        Assert.Contains(repo + ":v1", writer.PlanPull(repo, "v1").Preview);
        Assert.Throws<ArgumentException>(() => writer.PlanPull(repo, "@sha256:abc"));
        Assert.Throws<ArgumentException>(() => writer.PlanPull(repo, "tag", "linux"));
        var pull = writer.PlanPull(repo, "@" + digest, "linux/arm/v7");
        Assert.Contains(reference, pull.Preview);
        var result = await writer.ConfirmAsync(pull, lease);
        Assert.Equal(WriteState.Succeeded, result.State);
        string id = pod ? Image[7..] : Image;
        Assert.Equal(id, result.Id);
        var path = Assert.Single(fixture.Requests);
        Assert.Contains(pod ? "libpod/images/pull?reference=" + Uri.EscapeDataString(reference)
            : "images/create?fromImage=" + Uri.EscapeDataString(repo) + "&tag=" + Uri.EscapeDataString(digest), path);
        Assert.EndsWith(pod ? "&OS=linux&Arch=arm&Variant=v7" : "&platform=linux%2Farm%2Fv7", path);
        fixture.StreamText += "\n{\"error\":\"late\"}";
        Assert.Equal(WriteState.Failed, (await writer.ConfirmAsync(writer.PlanPull(reference), lease)).State);
        await Assert.ThrowsAsync<InvalidOperationException>(() => writer.PlanRemoveImageAsync(id));
        fixture.State = null;
        var removal = await writer.PlanRemoveImageAsync(id);
        fixture.State = "created";
        Assert.Equal(WriteState.Rejected, (await writer.ConfirmAsync(removal, lease)).State);
        Assert.False(fixture.Removed);
        fixture.State = null;
        Assert.Equal(WriteState.Succeeded, (await writer.ConfirmAsync(await writer.PlanRemoveImageAsync(id), lease)).State);
        Assert.EndsWith(pod ? $"images/{id}?force=false" : $"images/{id}?force=false&noprune=true", fixture.Requests.Last());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExtendedCreateAndStart(bool pod)
    {
        using var session = new Session();
        var lease = Activate(session, pod);
        var fixture = new Fixture { State = null, Ports = pod
            ? """[{"host_ip":"0.0.0.0","host_port":5353,"container_port":53,"protocol":"udp"},{"host_port":5353,"container_port":53,"protocol":"tcp"}]"""
            : """[{"IP":"0.0.0.0","PublicPort":5353,"PrivatePort":53,"Type":"udp"},{"IP":"::","PublicPort":5353,"PrivatePort":53,"Type":"tcp"}]""" };
        using var writer = await Open(lease, fixture, pod);
        var options = new CreateOptions("demo", pod ? Image[7..] : Image, ["serve"],
            new Dictionary<string, string> { ["TOKEN"] = "raw=value" }, new Dictionary<int, int>(),
            new Dictionary<string, string> { ["data"] = "/data" }, "always", 500000000, 10000000, true)
        {
            Binds = [new("/host dir", "/inside", true)],
            Ports = [new(5353, 53, "udp", "0.0.0.0"), new(5353, 53)],
            Networks = ["one", "two"],
            Healthcheck = new(["CMD-SHELL", "check\nagain"], TimeSpan.FromSeconds(3), Retries: 2)
        };
        var plan = await writer.PlanCreateAsync(options);
        Assert.Contains("raw=value", plan.Preview);
        options.Healthcheck.Test[1] = "changed";
        Assert.Equal(WriteState.Succeeded, (await writer.ConfirmAsync(plan, lease)).State);
        Assert.EndsWith(pod ? "libpod/containers/create" : "containers/create?name=demo", fixture.Requests[0]);
        using var json = System.Text.Json.JsonDocument.Parse(fixture.Body!);
        var body = json.RootElement;
        var health = body.GetProperty(pod ? "healthconfig" : "Healthcheck");
        Assert.Equal("check\nagain", health.GetProperty("Test")[1].GetString());
        Assert.Equal(3000000000L, health.GetProperty("Interval").GetInt64());
        var networks = pod ? body.GetProperty("Networks") : body.GetProperty("NetworkingConfig").GetProperty("EndpointsConfig");
        Assert.Equal(2, networks.EnumerateObject().Count());
        if (pod)
        {
            Assert.Equal("raw=value", body.GetProperty("env").GetProperty("TOKEN").GetString());
            Assert.Equal("data", body.GetProperty("volumes")[0].GetProperty("Name").GetString());
            Assert.Equal("/host dir", body.GetProperty("mounts")[0].GetProperty("source").GetString());
            Assert.Equal("udp", body.GetProperty("portmappings")[0].GetProperty("protocol").GetString());
            Assert.Equal(50000, body.GetProperty("resource_limits").GetProperty("cpu").GetProperty("quota").GetInt32());
        }
        else
        {
            var host = body.GetProperty("HostConfig");
            Assert.Equal("/host dir", host.GetProperty("Mounts")[1].GetProperty("Source").GetString());
            Assert.Equal("0.0.0.0", host.GetProperty("PortBindings").GetProperty("53/udp")[0].GetProperty("HostIp").GetString());
            Assert.False(host.GetProperty("PortBindings").GetProperty("53/tcp")[0].TryGetProperty("HostIp", out _));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DirectReviewedRouteUsesOneGenerationAndDedicatedTransport(bool readOnly)
    {
        using var session = new Session();
        var lease = session.Activate(Profile.ForTarget(new DockerSshTarget("alias")),
            "ssh://alias", "Docker", "Docker", readOnly);
        var readerHandler = new Fixture();
        var operationHandler = new Fixture { Labels = """{"custom":"managed"}""" };
        string fingerprint = "peer";
        var route = new RuntimeClient.ReviewedRoute(lease, EngineKind.Docker, Endpoint, () => fingerprint,
            (selected, dedicated) =>
            {
                Assert.Same(lease, selected);
                return dedicated ? operationHandler : readerHandler;
            });
        using var other = new Session();
        var sibling = other.Activate(lease.Profile, lease.Endpoint, "docker/engine", fingerprint, readOnly: false);
        Assert.Equal(readOnly, route.Matches(sibling, EngineKind.Docker));
        using var reader = await route.Connect();
        using var writer = await reader.OpenDirectWriterAsync(lease);
        var plan = await writer.PlanContainerAsync(RuntimeAction.Start, Id);
        Assert.Equal(lease.Generation, plan.Generation);
        Assert.Equal(WriteState.Succeeded, (await writer.ConfirmAsync(plan, lease)).State);
        var second = await writer.PlanContainerAsync(RuntimeAction.Stop, Id);
        fingerprint = "replacement";
        Assert.Equal(WriteState.Rejected, (await writer.ConfirmAsync(second, lease)).State);
        Assert.Single(operationHandler.Requests);
        Assert.Empty(readerHandler.Requests);
    }
}
