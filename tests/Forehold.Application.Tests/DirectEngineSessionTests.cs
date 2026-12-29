using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Forehold.Connections;
using Forehold.Diagnostics;
using Forehold.Hosting;
using Forehold.Runtime;
using Xunit;

namespace Forehold.Application.Tests;

public class DirectEngineSessionTests : IDisposable
{
    static readonly string Id = new('a', 64), ImageHex = new('b', 64), Image = "sha256:" + ImageHex, Exec = new('c', 64);
    const string PodmanInfo = """{"version":{"APIVersion":"5.2.0"},"host":{"hostname":"dev","security":{"rootless":true}},"store":{"graphRoot":"/data"}}""";
    const string DockerInfo = """{"ID":"dev"}""";
    const string Labels = """
        {"custom.key":"raw/value","com.docker.compose.project":"demo","com.docker.compose.service":"api","io.kubernetes.pod.name":"pod"}
        """;
    readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("fh-");
    readonly TaskRegistry tasks = new();
    string FilePath(string name) => Path.Combine(directory.FullName, name);
    public void Dispose() => directory.Delete(true);

    string? state = "running";
    Func<string> dockerInfo = () => DockerInfo;
    string inspectImage = Image;
    string? imageDigestField;
    string? createBody, execBody;
    string source = "/home/user/private";
    string env = """["TOKEN=a=b==","EMPTY="]""";
    string mounts => $$"""[{"Type":"bind","Source":"{{source}}","Destination":"/app","RW":true}]""";
    string? otherMounts;
    string Inspect => $$$"""
        {"Id":"{{{Id}}}","Image":"{{{inspectImage}}}",{{{imageDigestField}}}
         "Config":{"Tty":true,"Env":{{{env}}}},
         "Mounts":{{{otherMounts ?? mounts}}},"Extra":{"password":"plain"},
         "State":{"Status":"{{{state}}}","Running":true,"StartedAt":"2026-01-01T00:00:00Z"}}
        """;

    async Task Exercise(EngineKind kind, Func<EngineSession, Task> test)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;
        var path = FilePath("engine.sock");
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(path));
        listener.Listen();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var native = kind == EngineKind.Podman;
        inspectImage = native ? ImageHex : Image;
        async Task Serve()
        {
            var replies = new List<Task>();
            try
            {
                while (true) replies.Add(Reply(await listener.AcceptAsync(ct), native, ct));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            finally { await Task.WhenAll(replies); }
        }
        var server = Serve();
        try
        {
            await using var slot = new DesktopSlot(tasks);
            var profile = Profile.ForTarget(new SocketTarget(native ? SocketKind.Podman : SocketKind.Docker), path);
            var engine = await slot.SocketAsync(profile, kind, ct);
            await test(engine).WaitAsync(ct);
            await slot.DisconnectAsync(engine.Lease);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.PreviewPullAsync("demo", "v1"));
        }
        finally
        {
            timeout.Cancel();
            await server;
        }
    }

    static async Task<string> Body(StreamReader reader, CancellationToken ct)
    {
        int length = 0;
        bool chunked = false;
        while (await reader.ReadLineAsync(ct) is { Length: > 0 } header)
        {
            if (header.StartsWith("Content-Length: ")) length = int.Parse(header[16..]);
            if (header == "Transfer-Encoding: chunked") chunked = true;
        }
        var body = new StringBuilder();
        do
        {
            if (chunked) length = Convert.ToInt32(await reader.ReadLineAsync(ct), 16);
            if (length == 0) break;
            var buffer = new char[length];
            await reader.ReadBlockAsync(buffer, ct);
            body.Append(buffer);
            if (chunked) await reader.ReadLineAsync(ct);
        } while (chunked && length != 0);
        return body.ToString();
    }

    async Task Reply(Socket socket, bool native, CancellationToken ct)
    {
        using var stream = new NetworkStream(socket, ownsSocket: true);
        using var reader = new StreamReader(stream, Encoding.ASCII);
        var line = await reader.ReadLineAsync(ct);
        if (line == null) return;
        var request = line[..line.LastIndexOf(' ')].Replace(native ? "/v5.0.0/libpod/" : "/v1.45/", "/");
        var body = await Body(reader, ct);
        var status = "200 OK";
        string response;
        if (request == $"POST /exec/{Exec}/start")
        {
            await stream.WriteAsync("HTTP/1.1 101 Switching Protocols\r\nConnection: Upgrade\r\nUpgrade: tcp\r\n\r\n"u8.ToArray(), ct);
            if (body.Contains("\"Tty\":true"))
                await stream.WriteAsync("shell"u8.ToArray(), ct);
            else
                await stream.WriteAsync("\u0001\0\0\0\0\0\0\u0003out\u0002\0\0\0\0\0\0\u0003err"u8.ToArray(), ct);
            return;
        }
        if (request == $"POST /containers/{Id}/exec")
        {
            execBody = body;
            status = "201 Created";
            response = $$"""{"Id":"{{Exec}}"}""";
        }
        else if (request == (native ? "POST /containers/create" : "POST /containers/create?name=demo"))
        {
            createBody = body;
            state = native ? "configured" : "created";
            status = "201 Created";
            response = $$"""{"Id":"{{Id}}"}""";
        }
        else if (request.StartsWith($"POST /containers/{Id}/") || request.StartsWith($"DELETE /containers/{Id}?"))
        {
            state = request.Split(Id)[1] switch
            {
                "/stop?t=10" or "/stop?timeout=10" => "stopped",
                "/start" or "/restart?t=10" => "running",
                "?force=true&v=false" when state == "running" => null,
                "?force=false&v=false" when state != "running" => null,
                _ => throw new InvalidDataException(request)
            };
            status = "204 No Content";
            response = "";
        }
        else
        {
            var port = native ? """{"host_port":5053,"container_port":53,"protocol":"udp"}"""
                : """{"PublicPort":5053,"PrivatePort":53,"Type":"udp"}""";
            const string volumes = """[{"Name":"data","Mountpoint":"/var/lib/vol","Labels":{"private":"value"}}]""";
            response = request switch
            {
                "HEAD /_ping" when !native => "",
                "GET /version" when !native => """{"ApiVersion":"1.45"}""",
                "GET /info" => native ? PodmanInfo : dockerInfo(),
                "GET /containers/json?all=true" => state == null ? "[]" : $$"""
                    [{"Id":"{{Id}}","State":"{{state}}","ImageID":"{{Image}}","Names":["demo"],"Labels":{{Labels}},"Ports":[{{port}}]}]
                    """,
                _ when request == $"GET /containers/{Id}/json" => Inspect,
                _ when request == $"GET /exec/{Exec}/json" =>
                    $$"""{"ID":"{{Exec}}","ContainerID":"{{Id}}","Running":false,"ExitCode":7}""",
                "GET /networks" or "GET /networks/json" =>
                    $$$"""[{"Id":"{{{Id}}}","Labels":{"custom":"data"}}]""",
                "GET /volumes" => $$"""{"Volumes":{{volumes}}}""",
                "GET /volumes/json" => volumes,
                "GET /images/json?all=true" => $$"""[{"Id":"{{Image}}","RepoTags":["registry.dev:5000/acme/app:v1"]}]""",
                "POST /images/pull?reference=registry.dev%3A5000%2Facme%2Fapp%3Av1&OS=linux&Arch=arm&Variant=v7" when native =>
                    $$"""{"id":"{{Image}}"}""",
                "POST /images/create?fromImage=registry.dev%3A5000%2Facme%2Fapp&tag=v1&platform=linux%2Farm%2Fv7" when !native =>
                    """{"status":"Status: Downloaded newer image for registry.dev:5000/acme/app:v1"}""",
                _ => throw new InvalidDataException(request)
            };
        }
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status}\r\nConnection: close\r\nContent-Length: {response.Length}\r\n\r\n{response}"), ct);
    }

    [Theory]
    [InlineData(EngineKind.Docker)]
    [InlineData(EngineKind.Podman)]
    public Task ManagedLifecycleAndCreate(EngineKind kind) => Exercise(kind, async engine =>
    {
        var row = Assert.Single(await engine.ListAsync());
        Assert.Equal(ContainerManager.Compose | ContainerManager.Cluster, row.ManagedBy);
        Assert.Equal("demo", row.Project);
        Assert.Equal("api", row.Service);
        var mapped = ContainerItem.From(row).ToRow(row.Source);
        Assert.Equal("raw/value", mapped.Labels!["custom.key"]);
        Assert.Equal(Image, mapped.ImageId);
        var execution = (await engine.OverviewAsync(row.Source)).Evidence.Source.ContainerInstanceId;
        var selection = new StandaloneSelection(row.Source, row.Names, row.State, true, execution);
        await Assert.ThrowsAsync<InvalidOperationException>(() => engine.RevalidateContainerAsync(selection with { Execution = "old" }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => engine.RevalidateContainerAsync(selection with { State = "paused" }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => engine.RevalidateContainerAsync(selection with { Names = ["other"] }));

        async Task Run(EngineOperation operation)
        {
            var plan = await engine.PreviewWriteAsync(operation, default);
            Assert.Equal(engine.Lease.Generation, plan.Generation);
            Assert.Equal(WriteState.Succeeded, (await engine.ConfirmAsync(plan)).State);
            Assert.Equal(WriteState.Rejected, (await engine.ConfirmAsync(plan)).State);
        }
        await Run(new EngineOperation.Container(RuntimeAction.Restart, selection));
        await Run(new EngineOperation.Container(RuntimeAction.Stop, selection));
        await Run(new EngineOperation.Container(RuntimeAction.Start, selection with { State = "stopped", Execution = null }));
        await Run(new EngineOperation.Container(RuntimeAction.DeleteForce, selection));
        Assert.Null(state);
        foreach (var initial in new[] { "created", "configured", "stopped", "dead", "exited" })
        {
            state = initial;
            await Run(new EngineOperation.Container(RuntimeAction.DeleteExited, selection with { State = initial, Execution = null }));
            Assert.Null(state);
        }
        await Run(new EngineOperation.Pull("registry.dev:5000/acme/app", "v1", "linux/arm/v7"));
        var options = new CreateOptions("demo", Image, [], new Dictionary<string, string>(),
            new Dictionary<int, int>(), new Dictionary<string, string>(), Start: true)
        {
            Binds = [new("/host/data", "/data", true)], Ports = [new(5053, 53, "udp")]
        };
        await Run(new EngineOperation.Create("demo", Image, options));
        Assert.Equal("running", state);
        Assert.Contains("/host/data", createBody);
        Assert.Contains("udp", createBody);
    });

    [Theory]
    [InlineData(EngineKind.Docker)]
    [InlineData(EngineKind.Podman)]
    public Task RawEvidenceAndInventory(EngineKind kind) => Exercise(kind, async engine =>
    {
        var row = Assert.Single(await engine.ListAsync());
        async Task<Evidence> Read() => (await engine.OverviewAsync(row.Source)).Evidence;
        var first = await Read();
        Assert.Equal(EvidenceState.Known, first.EnvironmentState);
        Assert.Equal("a=b==", first.Environment!["TOKEN"]);
        Assert.Equal("", first.Environment["EMPTY"]);
        Assert.True(first.EnvironmentKeys!.SetEquals(["TOKEN", "EMPTY"]));
        Assert.Equal(EvidenceState.Known, first.RawJsonState);
        Assert.Equal(Inspect, first.RawJson);
        Assert.Equal(new ImageDigest(DigestKind.Configuration, "sha256:" + ImageHex, null), first.Digest);
        var bind = Assert.Single(first.Mounts!);
        Assert.Equal(source, bind.Source);
        Assert.Equal(EvidenceState.Known, bind.SourceState);
        source = "/home/other/private";
        Assert.Equal(Match.Different, first.Compare(await Read()).MountsMatch);
        otherMounts = """
            [{"Type":"volume","Name":"","Source":"/host/vol","Destination":"/vol","RW":true},
             {"Type":"tmpfs","Destination":"/tmp","RW":true},
             {"Type":"npipe","Source":"pipe","Destination":"target","RW":false},
             {"Type":"bind","Destination":"/unknown","RW":true}]
            """;
        env = "null";
        var partial = await Read();
        Assert.Equal(EvidenceState.Unread, partial.EnvironmentState);
        Assert.Equal(Match.Unknown, first.Compare(partial).MountsMatch);
        var mountsByType = partial.Mounts!.ToDictionary(m => m.Kind);
        Assert.Equal("/host/vol", mountsByType["volume"].Source);
        Assert.Equal("pipe", mountsByType["npipe"].Source);
        Assert.Equal("", mountsByType["tmpfs"].Source);
        Assert.Equal(EvidenceState.Unread, mountsByType["bind"].SourceState);
        env = """["NAME=first","NAME=second"]""";
        Assert.Equal(EvidenceState.Truncated, (await Read()).EnvironmentState);
        var longValue = new string('x', 10000);
        env = $$"""["KEY={{longValue}}"]""";
        Assert.Equal(longValue, (await Read()).Environment!["KEY"]);
        IEngineInventoryReads inventory = engine;
        Assert.Equal("data", (await inventory.NetworksAsync(default))[Id].Labels!["custom"]);
        var volume = (await inventory.VolumesAsync(default))["data"];
        Assert.Equal("value", volume.Labels!["private"]);
        Assert.Equal("/var/lib/vol", volume.Mountpoint);
    });

    [Theory]
    [InlineData(EngineKind.Docker)]
    [InlineData(EngineKind.Podman)]
    public Task InspectConfigurationIds(EngineKind kind) => Exercise(kind, async engine =>
    {
        var row = Assert.Single(await engine.ListAsync());
        async Task<ImageDigest?> Read() => (await engine.OverviewAsync(row.Source)).Evidence.Digest;
        var config = new ImageDigest(DigestKind.Configuration, Image, null);
        if (kind == EngineKind.Podman)
        {
            imageDigestField = $"\"ImageDigest\":\"sha256:{Id}\",";
            Assert.Equal(config, await Read());
            imageDigestField = $"\"ImageDigest\":\"{Image}\",";
            Assert.Equal(config, await Read());
            imageDigestField = null;
        }
        else
        {
            inspectImage = ImageHex;
            Assert.Null(await Read());
        }
        inspectImage = ImageHex.ToUpperInvariant();
        Assert.Null(await Read());
        inspectImage = ImageHex[..63];
        Assert.Null(await Read());
        inspectImage = Image;
        Assert.Equal(config, await Read());
    });

    sealed class PodmanFixture : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal("/v5.0.0/libpod/info", request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage { Content = new StringContent(PodmanInfo) });
        }
    }

    static async Task<Instance> Attempt(EngineSession session) =>
        (await session.OverviewAsync(Assert.Single(await session.ListAsync()).Source)).Evidence.Source;

    static ExecAuthorization Grant(EngineSession session) =>
        new(session.Lease, ExecPermission.InteractiveShell, session.Lease.Lifetime);

    [Fact]
    public Task UnpinnedExecDeniedBeforeTracking() => Exercise(EngineKind.Podman, async engine =>
    {
        var review = await engine.PreviewExecAsync(await Attempt(engine), ["id"], Grant(engine));
        await using var slot = new DesktopSlot(tasks);
        var fixture = await slot.SocketAsync(engine.Lease.Profile, engine.Kind, fixture: () => new PodmanFixture());
        Assert.False(fixture.CanOperate);
        var before = tasks.Snapshot();
        var error = await Assert.ThrowsAsync<ContainerIOException>(() =>
            fixture.ConfirmExecAsync(review, Stream.Null, Stream.Null));
        Assert.Equal(ContainerIOFailure.Denied, error.Reason);
        Assert.Equal(before, tasks.Snapshot());
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task LazyWriterRejectsChangedPeer(bool terminal) => Exercise(EngineKind.Docker, async engine =>
    {
        // A review from another slot leaves this session's writer unopened until confirmation.
        await using var slot = new DesktopSlot(tasks);
        var other = await slot.SocketAsync(engine.Lease.Profile, engine.Kind);
        var review = terminal
            ? await other.PreviewTerminalAsync(await Attempt(other), ContainerShell.Sh, Grant(other))
            : await other.PreviewExecAsync(await Attempt(other), ["id"], Grant(other));
        var attempt = await Attempt(engine);
        // The reader pins dev, then each writer handshake sees a different peer.
        int reads = 0;
        dockerInfo = () => ++reads == 1 ? DockerInfo : """{"ID":"replacement"}""";

        async Task Denied(string label, Func<Task> run)
        {
            var error = await Assert.ThrowsAsync<ContainerIOException>(run);
            Assert.Equal(ContainerIOFailure.Denied, error.Reason);
            var task = Assert.Single(tasks.Snapshot(), t => t.Generation == engine.Lease.Generation && t.Target == label);
            Assert.Equal(Outcome.Rejected, task.State);
        }
        if (terminal)
        {
            await Denied("container terminal", () => engine.ConfirmTerminalAsync(review));
            await Denied("preview terminal", () => engine.PreviewTerminalAsync(attempt, ContainerShell.Sh, Grant(engine)));
        }
        else
        {
            await Denied("container exec", () => engine.ConfirmExecAsync(review, Stream.Null, Stream.Null));
            await Denied("preview exec", () => engine.PreviewExecAsync(attempt, ["id"], Grant(engine)));
        }
        Assert.Equal(3, reads);
        Assert.Null(execBody);
    });

    [Theory]
    [InlineData(EngineKind.Docker)]
    [InlineData(EngineKind.Podman)]
    public Task ConcurrentTerminalAndExec(EngineKind kind) => Exercise(kind, async engine =>
    {
        var attempt = await Attempt(engine);
        var grant = Grant(engine);
        var shell = engine.PreviewTerminalAsync(attempt, ["/bin/fish", "-i"], grant, "dev", "/src");
        var command = engine.PreviewExecAsync(attempt, ["printenv", "SECRET"], grant, "1000", "/work");
        await Task.WhenAll(shell, command);
        using var terminal = await engine.ConfirmTerminalAsync(await shell);
        Assert.Contains("/bin/fish", execBody);
        Assert.Contains("/src", execBody);
        Assert.Contains("dev", execBody);
        var buffer = new byte[32];
        Assert.Equal("shell", Encoding.ASCII.GetString(buffer, 0, await terminal.ReadAsync(buffer)));
        Assert.Equal(0, await terminal.ReadAsync(buffer));
        using var stdout = new MemoryStream();
        using var stderr = new MemoryStream();
        var review = await command;
        Assert.False(review.Tty);
        Assert.Equal(7, await engine.ConfirmExecAsync(review, stdout, stderr));
        Assert.Contains("1000", execBody);
        Assert.Contains("/work", execBody);
        Assert.Equal("out", Encoding.ASCII.GetString(stdout.ToArray()));
        Assert.Equal("err", Encoding.ASCII.GetString(stderr.ToArray()));
        await Assert.ThrowsAsync<ContainerIOException>(() => engine.ConfirmExecAsync(review, stdout, stderr));
        Assert.Contains(tasks.Snapshot(), t => t.Target == "container exec" && t.State == Outcome.Confirmed);
        Assert.Contains(tasks.Snapshot(), t => t.Target == "container exec" && t.State == Outcome.Rejected);
        Assert.DoesNotContain(tasks.Snapshot(), t => t.Target.Contains("SECRET") || t.State == Outcome.Running);
    });

    [Theory]
    [InlineData(EngineKind.Docker)]
    [InlineData(EngineKind.Podman)]
    public Task ComposeUsesSessionTargetAndOrderedInputs(EngineKind kind) => Exercise(kind, async engine =>
    {
        if (OperatingSystem.IsWindows()) return;
        string Save(string name, string text)
        {
            var path = FilePath(name);
            File.WriteAllText(path, text);
            return path;
        }
        static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
        var native = kind == EngineKind.Podman;
        var tool = Save(native ? "podman" : "docker", $$"""
            #!/bin/sh
            echo "$*" >> commands
            case "$3 $4" in
              "info --format") echo '{{(native ? PodmanInfo : "dev")}}' ;;
              "ps --all") if [ ! -f removed ]; then echo '{{Id}}'; fi ;;
              "container inspect") echo '[{"Id":"{{Id}}","State":{"Status":"running"},"Config":{"Labels":{{Labels}}} }]' ;;
              "container restart") test "$5" = '{{Id}}' && touch restarted ;;
              "compose "*)
                case " $* " in
                  *" config --format json "*) echo '{"name":"demo","services":{"api":{"image":"demo","build":"."} } }' ;;
                  *" --dry-run "*) echo preview ;;
                  *" down "*) touch removed ;;
                  *" pull "*|*" build "*|*" up -d "*) echo "$*" >> deployed ;;
                  *) exit 2 ;;
                esac ;;
              *) exit 3 ;;
            esac
            """);
        File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var main = Save("compose.yml", "services:\n  api:\n    image: ${IMAGE}\n");
        var extra = Save("dev.yml", "services:\n  api:\n    build: .\n");
        var envFile = Save(".env", "IMAGE=demo\n");
        var binding = new Projects.Binding(tool, engine.Lease.Endpoint, native ? "dev/%2Fdata/True" : "dev",
            directory.FullName, "demo", [main, extra], envFile, ["dev"]) { ConfigSha256 = Hash(main) };
        var approval = Projects.DeploymentApproval.ApproveLocal(binding, Projects.DeploymentOrigin.Bound,
            Hash(tool), engine.OperationFingerprint());
        await Assert.ThrowsAsync<ArgumentException>(() => engine.ComposeAsync(binding with { EngineId = "other" }, true));
        await Assert.ThrowsAsync<ArgumentException>(() => engine.PreviewComposeAsync(
            binding with { Socket = FilePath("other") }, Projects.Operation.Start, ["api"], true));
        var read = await engine.ComposeAsync(binding, true);
        Assert.Equal(Projects.State.Ready, read.State);
        Assert.Equal("api", Assert.Single(read.Value!.Services));
        Assert.Equal(Id, Assert.Single(read.Value.Instances).Id);

        async Task<Guid> PreviewReplica()
        {
            var result = await engine.PreviewComposeAsync(binding, Projects.Operation.Restart, ["api"], true);
            Assert.Equal(Projects.State.Ready, result.State);
            Assert.Equal(engine.Lease.Generation, result.Generation);
            Assert.Equal(Id, Assert.Single(result.Value!.Targets).Id);
            return result.Value.Ticket;
        }
        var stale = await PreviewReplica();
        File.AppendAllText(envFile, "DEBUG=1\n");
        Assert.Equal(Projects.State.Stale, (await engine.ConfirmComposeAsync(stale)).State);
        Assert.False(File.Exists(FilePath("restarted")));
        var ticket = await PreviewReplica();
        Assert.Equal(Projects.State.Ready, (await engine.ConfirmComposeAsync(ticket)).State);
        Assert.True(File.Exists(FilePath("restarted")));
        Assert.Equal(Projects.State.Stale, (await engine.ConfirmComposeAsync(ticket)).State);

        foreach (var operation in new[] { Projects.DeploymentOperation.Pull, Projects.DeploymentOperation.Build,
            Projects.DeploymentOperation.Up, Projects.DeploymentOperation.Down })
        {
            var preview = await engine.PreviewDeploymentAsync(approval, new(operation, Projects.DeploymentScope.Project));
            Assert.Equal(Projects.State.Ready, preview.State);
            Assert.Equal(engine.Lease.Generation, preview.Generation);
            var deployment = preview.Value!.Ticket;
            Assert.Equal(Projects.State.Ready, (await engine.ConfirmDeploymentAsync(deployment)).State);
            Assert.Equal(Projects.State.Stale, (await engine.ConfirmDeploymentAsync(deployment)).State);
        }
        Assert.True(File.Exists(FilePath("removed")));
        var deployed = File.ReadAllLines(FilePath("deployed"));
        Assert.Equal(3, deployed.Length);
        Assert.All(deployed, args =>
        {
            Assert.StartsWith((native ? "--url" : "--host") + " unix://" + engine.Lease.Endpoint + " compose ", args);
            Assert.Contains($"--env-file {envFile} --file {main} --file {extra} --profile dev", args);
        });
        var before = File.ReadAllText(FilePath("commands"));
        File.Delete(engine.Lease.Endpoint);
        using var replacement = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        replacement.Bind(new UnixDomainSocketEndPoint(engine.Lease.Endpoint));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => engine.ComposeAsync(binding, true));
        Assert.Equal(before, File.ReadAllText(FilePath("commands")));
    });
}
