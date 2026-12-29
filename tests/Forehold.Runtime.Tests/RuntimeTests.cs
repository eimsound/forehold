using System.Net;
using System.Net.Sockets;
using System.Text;
using Xunit;

namespace Forehold.Runtime.Tests;

public class RuntimeTests
{
    static readonly string A = new('a', 64), B = new('b', 64);
    const string VersionJson = """{"ApiVersion":"1.50","MinAPIVersion":"1.40"}""";
    static readonly Uri Address = new("https://fixture.test/base/");
    sealed class Handler(Func<string, HttpContent> route) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Assert.True(request.Method == HttpMethod.Get || request.Method == HttpMethod.Head);
            Assert.StartsWith(Address.AbsoluteUri, request.RequestUri!.AbsoluteUri);
            var path = Address.MakeRelativeUri(request.RequestUri).ToString();
            var body = path switch
            {
                "_ping" => new StringContent(""),
                "version" => new StringContent(VersionJson),
                "v5.0.0/libpod/info" => new StringContent("""{"version":{"APIVersion":"5.4.2"}}"""),
                _ => route(path)
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = body });
        }
    }

    [Theory]
    [InlineData("1.50", "1.40", true)]
    [InlineData("1.50", "1.48", false)]
    [InlineData("1.9", "1.1", false)]
    public async Task SocketNegotiation(string max, string min, bool supported)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var path = $"/tmp/forehold-{Guid.NewGuid():N}.sock";
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(path));
        listener.Listen();
        async Task Serve()
        {
            foreach (var expected in new[] { "HEAD /_ping", "GET /version", "GET /v1.47/containers/json?all=true" }.Take(supported ? 3 : 2))
            {
                using var socket = await listener.AcceptAsync(limit.Token);
                using var stream = new NetworkStream(socket);
                using var reader = new StreamReader(stream);
                Assert.Equal(expected + " HTTP/1.1", await reader.ReadLineAsync(limit.Token));
                while (await reader.ReadLineAsync(limit.Token) is { Length: > 0 }) { }
                var body = expected.Contains("version") ? $$"""{"ApiVersion":"{{max}}","MinAPIVersion":"{{min}}"}""" :
                    expected.StartsWith("HEAD") ? "" : "[]";
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Length: {body.Length}\r\n\r\n{body}"), limit.Token);
            }
        }
        var serving = Serve();
        var open = RuntimeClient.OpenAsync(path, EngineKind.Docker, limit.Token);
        if (supported)
        {
            using var client = await open;
            Assert.Empty(await client.ListContainersAsync());
        }
        else await Assert.ThrowsAsync<NotSupportedException>(() => open);
        await serving;
    }

    [Fact]
    public async Task EventsReconcileOnActivityAndEof()
    {
        int lists = 0;
        using var life = new CancellationTokenSource();
        using var client = await RuntimeClient.OpenAsync(new Handler(path => new StringContent(path switch
        {
            "v1.47/events" => """{"id":"stale"}""",
            "v1.47/containers/json?all=true" => $$"""[{"Id":"{{(++lists == 1 ? A : B)}}","Names":["/same"]}]""",
            "v1.47/images/json?all=true" or "v1.47/networks" => "[]",
            "v1.47/volumes" => """{"Volumes":null}""",
            _ => throw new Exception(path)
        })), Address, EngineKind.Docker, life.Token);
        await using var events = client.WatchAsync().GetAsyncEnumerator();
        foreach (var expected in new[] { RefreshReason.Connected, RefreshReason.Activity, RefreshReason.Disconnected })
        {
            Assert.True(await events.MoveNextAsync());
            Assert.Equal(expected, events.Current.Reason);
            Assert.Equal(lists == 1 ? A : B, Assert.Single(events.Current.Snapshot.Containers).Key);
        }
        life.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => events.MoveNextAsync().AsTask());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ListContainersAsync());
    }

    [Fact]
    public async Task RefreshRetainsComposeEvidenceAfterLastContainerIsRemoved()
    {
        const string project = "com.docker.compose.project";
        bool removed = false;
        using var client = await RuntimeClient.OpenAsync(new Handler(path => new StringContent(path switch
        {
            "v1.47/events" => """{"Action":"destroy"}""",
            "v1.47/containers/json?all=true" => removed ? "[]" :
                $$$"""[{"Id":"{{{A}}}","Labels":{"com.docker.compose.project":"app"}}]""",
            "v1.47/images/json?all=true" => "[]",
            "v1.47/networks" => """[{"Id":"net","Labels":{"com.docker.compose.project":"app"}}]""",
            "v1.47/volumes" => """{"Volumes":[{"Name":"data","Labels":{"com.docker.compose.project":"app"}}]}""",
            _ => throw new Exception(path)
        })), Address, EngineKind.Docker, default);
        await using var events = client.WatchAsync().GetAsyncEnumerator();
        Assert.True(await events.MoveNextAsync());
        Assert.Equal("app", events.Current.Snapshot.Containers[A].Project);
        removed = true;
        Assert.True(await events.MoveNextAsync());
        var snapshot = events.Current.Snapshot;
        Assert.Empty(snapshot.Containers);
        Assert.Equal("app", snapshot.Networks["net"].Project);
        Assert.Equal("app", snapshot.Volumes["data"].Project);
        Assert.Equal("app", snapshot.Networks["net"].Labels![project]);
        Assert.Equal("app", snapshot.Volumes["data"].Labels![project]);
    }

    [Fact]
    public async Task NativeInventoryAndStats()
    {
        using var client = await RuntimeClient.OpenAsync(new Handler(path => new StringContent(path switch
        {
            "v5.0.0/libpod/containers/json?all=true" => $$"""[{"Id":"{{A}}","Pod":"{{B}}","Ports":[{"host_port":8000,"range":3}]}]""",
            "v5.0.0/libpod/images/json?all=true" => $$"""[{"Id":"{{B}}","Size":123}]""",
            "v5.0.0/libpod/networks/json" => $$$"""[{"id":"{{{A}}}","name":"default","labels":{"custom":"net"}}]""",
            "v5.0.0/libpod/volumes/json" => """[{"Name":"vol","Labels":{"custom":"data"}}]""",
            "v5.0.0/libpod/pods/json" => $$"""[{"Id":"{{B}}"}]""",
            _ when path.Contains("/stats?") => $$"""{"Stats":[{"ContainerID":"{{A}}","CPU":42}]}""",
            _ => throw new Exception(path)
        })), Address, EngineKind.Podman, default);
        var inventory = await client.InventoryAsync();
        Assert.Equal(inventory.Pods![B].Id, Assert.Single(inventory.FindHostPort(8002)).PodId);
        Assert.Equal(123, inventory.Images[B].Bytes);
        Assert.Equal("default", inventory.Networks[A].Name);
        Assert.Equal("net", inventory.Networks[A].Labels!["custom"]);
        Assert.Equal("data", inventory.Volumes["vol"].Labels!["custom"]);
        Assert.Equal(42, (await client.MetricsAsync(A)).CpuPercent);
    }

    [Theory]
    [InlineData(EngineKind.Docker)]
    [InlineData(EngineKind.Podman)]
    public async Task ExposuresNeverPublishOrTriggerReads(EngineKind kind)
    {
        int calls = 0;
        var body = kind == EngineKind.Docker
            ? $$"""
                [{"Id":"{{A}}","Ports":[{"PrivatePort":81,"Type":"udp"},{"PrivatePort":82,"PublicPort":0,"Type":"tcp"},
                  {"PrivatePort":80,"PublicPort":8080,"Type":"tcp"}]}]
                """
            : $$"""
                [{"Id":"{{A}}","Pod":"{{B}}","PodName":"group","IsInfra":true,
                  "Ports":[{"container_port":82,"host_port":0,"range":2},
                           {"container_port":80,"host_port":8080,"range":2,"protocol":"tcp,sctp"}],
                  "ExposedPorts":{"81":["tcp","udp"]} }]
                """;
        using var client = await RuntimeClient.OpenAsync(new Handler(path =>
        {
            Assert.EndsWith("/containers/json?all=true", path);
            calls++;
            return new StringContent(body);
        }), Address, kind, default);
        var inventory = new Inventory(await client.ListContainersAsync(), [], [], [], null);
        var row = Assert.Single(inventory.FindHostPort(8080));
        Assert.Single(row.Ports);
        Assert.Equal(2, row.ExposedPorts.Length);
        Assert.Contains(new ExposedPort(81, "udp", 1), row.ExposedPorts);
        Assert.Contains(new ExposedPort(82, "tcp", kind == EngineKind.Docker ? 1 : 2), row.ExposedPorts);
        Assert.Empty(inventory.FindHostPort(81, "udp"));
        Assert.Empty(inventory.FindHostPort(82));
        Assert.Empty(inventory.FindHostPort(83));
        if (kind == EngineKind.Podman)
        {
            Assert.Equal(B, Assert.Single(inventory.FindHostPort(8081, "sctp")).PodId);
            Assert.True(row.Infrastructure);
        }
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task RejectsExcessRowsAndNestedValuesBeforeDecoding()
    {
        string body = "";
        using var client = await RuntimeClient.OpenAsync(new Handler(_ => new StringContent(body)), Address,
            EngineKind.Docker, default);
        string Many(int n) => "[" + string.Join(',', Enumerable.Repeat("{}", n)) + "]";
        body = Many(100_001);
        await Assert.ThrowsAsync<EngineDataLimitException>(() => client.ListNetworksAsync());
        body = $$"""{"Volumes":{{body}} }""";
        await Assert.ThrowsAsync<EngineDataLimitException>(() => client.ListVolumesAsync());
        body = $$"""[{"Id":"{{A}}","Ports":{{Many(1025)}} }]""";
        await Assert.ThrowsAsync<EngineDataLimitException>(() => client.ListContainersAsync());
        body = $$"""[{"RepoTags":{{Many(4097)}} }]""";
        await Assert.ThrowsAsync<EngineDataLimitException>(() => client.ListImagesAsync());
        body = $$"""[{"Id":"{{A}}","Names":["{{string.Concat(Enumerable.Repeat("\\u0061",8193))}}"]}]""";
        await Assert.ThrowsAsync<EngineDataLimitException>(() => client.ListContainersAsync());
        body = $$"""[{"Id":"{{A}}","Ports":[{"PrivatePort":65536}]}]""";
        await Assert.ThrowsAsync<InvalidDataException>(() => client.ListContainersAsync());
    }

    sealed class Chunked(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
        public long BytesRead { get; private set; }
        protected override void Dispose(bool disposing)
        {
            if (CanRead) BytesRead = Position;
            base.Dispose(disposing);
        }
    }

    [Fact]
    public async Task RejectsOversizedChunkedInventoryBeforeReadingTheTail()
    {
        // No Content-Length, no terminating JSON, and no need to drain the stream.
        var bytes = Encoding.UTF8.GetBytes("[" + string.Concat(Enumerable.Repeat("{},", 200_000)));
        var stream = new Chunked(bytes);
        using var client = await RuntimeClient.OpenAsync(new Handler(_ => new StreamContent(stream)), Address,
            EngineKind.Podman, default);
        await Assert.ThrowsAsync<EngineDataLimitException>(() => client.ListPodsAsync());
        Assert.InRange(stream.BytesRead, 300_000, bytes.Length - 1);
    }

    static byte[] Frame(byte channel, params byte[] payload) => [channel, 0, 0, 0, 0, 0, 0, (byte)payload.Length, .. payload];

    [Theory]
    [InlineData(EngineKind.Docker, false)]
    [InlineData(EngineKind.Docker, true)]
    [InlineData(EngineKind.Podman, true)]
    public async Task ComposeTails(EngineKind kind, bool tty)
    {
        string Row(string id, string service) => $$$"""{"Id":"{{{id}}}","Labels":{"com.docker.compose.project":"p","com.docker.compose.service":"{{{service}}}"}}""";
        byte[] mux = [.. Frame(1, 0xc3), .. Frame(2, 33), .. Frame(1, 0xa9, 13, 10, 65)];
        if (tty) mux = [.. Frame(1, 0xc3), .. Frame(1, 0xa9, 13, 10, 65)];
        using var client = await RuntimeClient.OpenAsync(new Handler(path =>
        {
            if (path.Contains("all=true")) return new StringContent($"[{Row(A, "api")},{Row(B, "db")}]");
            if (path.Contains("/logs?")) return new ByteArrayContent(tty && kind == EngineKind.Docker ? "é\r\nA"u8.ToArray() : mux);
            return new StringContent($$$"""{"Id":"{{{(path.Contains(A) ? A : B)}}}","Config":{"Tty":{{{tty.ToString().ToLowerInvariant()}}}}}""");
        }), Address, kind, default);
        var logs = await client.ComposeLogsAsync("p", ["api", "db"]);
        Assert.Equal(2, logs.Count);
        Assert.Equal("é\r\nA", logs[A].Output);
        Assert.Equal(tty ? "" : "!", logs[B].Error);
        Assert.True((await client.LogsAsync(A, maxBytes: 2)).Truncated);
    }

    [Fact]
    public async Task InvalidIdentityAndPartialFrameFail()
    {
        using var client = await RuntimeClient.OpenAsync(new Handler(path => path.Contains("logs?")
            ? new ByteArrayContent([1, 0]) : new StringContent($$$"""{"Id":"{{{A}}}","Config":{"Tty":false}}""")), Address, EngineKind.Docker, default);
        await Assert.ThrowsAsync<InvalidDataException>(() => client.InspectAsync("short"));
        await Assert.ThrowsAsync<InvalidDataException>(() => client.InspectAsync(B));
        await Assert.ThrowsAsync<EndOfStreamException>(() => client.LogsAsync(A));
    }

    [Fact]
    public async Task MetricsAndOwnership()
    {
        using var client = await RuntimeClient.OpenAsync(new Handler(path => new StringContent(path switch
        {
            "v1.47/containers/json?all=true" => $$$"""[{"Id":"{{{A}}}","Ports":[{"PublicPort":9000,"PrivatePort":80,"Type":"tcp"}],"Labels":{"com.docker.swarm.service.id":"svc","io.kubernetes.pod.name":"pod"}}]""",
            _ when path.Contains("/stats?") => """
                {"cpu_stats":{"cpu_usage":{"total_usage":15},"system_cpu_usage":200,"online_cpus":2},
                 "precpu_stats":{"cpu_usage":{"total_usage":5},"system_cpu_usage":100},
                 "memory_stats":{"usage":500}}
                """,
            _ => throw new Exception(path)
        })), Address, EngineKind.Docker, default);
        var row = (await client.ListContainersAsync())[A];
        Assert.True(row.ClusterManaged);
        Assert.Equal("svc", row.SwarmService);
        Assert.Equal(9000, Assert.Single(row.Ports).Host);
        var sample = await client.MetricsAsync(A);
        Assert.Equal(20, sample.CpuPercent);
        Assert.Equal(500UL, sample.MemoryBytes);
        Assert.Null(sample.Processes);
    }

    sealed class Forbidden : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(HttpMethod.Head, request.Method);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
        }
    }

    [Fact]
    public async Task DeniedPingIsTerminal()
    {
        var failure = await Assert.ThrowsAsync<HttpRequestException>(() =>
            RuntimeClient.OpenAsync(new Forbidden(), Address, EngineKind.Docker, default));
        Assert.Equal(HttpStatusCode.Forbidden, failure.StatusCode);
    }
}
