using Forehold.Connections;
using Forehold.Runtime;
using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Xunit;

namespace Forehold.Application.Tests;

public class RemoteOperations : IDisposable
{
    readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("fh-test-");
    readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(60));
    CancellationToken Token => timeout.Token;
    string FilePath(string name) => Path.Combine(directory.FullName, name);
    string Save(string name, string data)
    {
        var path = FilePath(name);
        File.WriteAllText(path, data);
        return path;
    }

    public void Dispose()
    {
        timeout.Cancel();
        timeout.Dispose();
        directory.Delete(true);
    }

    static readonly string Id = new('a', 64), Exec = new('b', 64), Image = "sha256:" + new string('c', 64);
    bool drift, drop, dropLogs, removed;
    int restarts, execPosts, pulls, follows, requests;
    readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    async Task Reply(Stream stream, bool native, CancellationToken ct)
    {
        using (stream)
        using (var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true))
        {
            var line = await reader.ReadLineAsync(ct);
            if (line == null) return;
            Interlocked.Increment(ref requests);
            var request = line[..line.LastIndexOf(' ')];
            int length = 0;
            while (await reader.ReadLineAsync(ct) is { Length: > 0 } header)
                if (header.StartsWith("Content-Length: ")) length = int.Parse(header[16..]);
            if (length > 0) await reader.ReadBlockAsync(new char[length], ct);
            var prefix = native ? "/v5.0.0/libpod/" : "/v1.45/";
            var container = prefix + "containers/" + Id;
            var exec = prefix + "exec/" + Exec;
            var status = "200 OK";
            string body;
            if (request == $"POST {exec}/start")
            {
                execPosts++;
                await stream.WriteAsync("HTTP/1.1 101 Switching Protocols\r\nConnection: Upgrade\r\nUpgrade: tcp\r\n\r\n"u8.ToArray(), ct);
                var data = new byte[1];
                await stream.ReadExactlyAsync(data, ct);
                await stream.WriteAsync(data, ct);
                try { Assert.Equal(0, await stream.ReadAsync(data, ct)); }
                catch (IOException) { }
                closed.SetResult();
                return;
            }
            if (request == $"POST {container}/exec")
            {
                execPosts++;
                status = "201 Created";
                body = $$"""{"Id":"{{Exec}}"}""";
            }
            else if (request == $"POST {container}/restart?t=10")
            {
                restarts++;
                if (drop) return;
                status = "204 No Content";
                body = "";
            }
            else if (request == $"GET {container}/logs?stdout=true&stderr=true&follow=true&tail=0")
            {
                follows++;
                if (dropLogs) return;
                body = native ? "\u0001\0\0\0\0\0\0\u0006ready\n" : "ready\n";
            }
            else if (!native && request == $"POST {prefix}images/create?fromImage=demo&tag=v1")
            {
                pulls++;
                body = """{"status":"Status: Downloaded newer image for demo:v1"}""";
            }
            else if (!native && request == $"DELETE {prefix}images/{Image}?force=false&noprune=true")
            {
                Assert.False(removed);
                removed = true;
                body = "[]";
            }
            else body = request switch
            {
                "HEAD /_ping" when !native => "",
                "GET /version" when !native => """{"ApiVersion":"1.45"}""",
                "GET /v1.45/images/json?all=true" when !native => removed ? "[]" : $$"""[{"Id":"{{Image}}","RepoTags":["demo:v1"]}]""",
                _ when request == $"GET {prefix}info" => (native
                    ? """{"version":{"APIVersion":"5.2.0"},"host":{"hostname":"vm","security":{"rootless":true}},"store":{"graphRoot":"/data"}}"""
                    : """{"ID":"vm"}""").Replace("vm", drift ? "changed" : "vm"),
                _ when request == $"GET {prefix}containers/json?all=true" =>
                    $$"""[{"Id":"{{Id}}","State":"running","ImageID":"{{Id}}","Labels":{},"IsInfra":false}]""",
                _ when request == $"GET {container}/json" =>
                    $$$"""{"Id":"{{{Id}}}","State":{"Status":"running","Running":true,"StartedAt":"2026-01-01T00:00:00Z"},"Config":{"Tty":true}}""",
                _ when request == $"GET {exec}/json" => $$"""{"ID":"{{Exec}}","ContainerID":"{{Id}}","Running":false}""",
                _ => throw new InvalidDataException(request)
            };
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                $"HTTP/1.1 {status}\r\nConnection: close\r\nContent-Length: {body.Length}\r\n\r\n{body}"), ct);
        }
    }

    async Task Exercise(EngineReview review, string transport, Func<CancellationToken, Task<Stream>> accept,
        Func<Task>? rotate = null, string? config = null)
    {
        var ct = Token;
        var profile = review.Profile;
        bool native = review.Kind == EngineKind.Podman;
        async Task Serve()
        {
            var replies = new List<Task>();
            try
            {
                while (true)
                {
                    var stream = await accept(ct);
                    if (stream != Stream.Null) replies.Add(Reply(stream, native, ct));
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            finally { await Task.WhenAll(replies); }
        }
        var server = Serve();
        await using var slot = new DesktopSlot(new());
        await using var owner = new DesktopSlot(new());
        var read = await slot.OpenEngineAsync(profile, review, ct);
        Assert.True(read.CanOperate);
        Assert.True(read.Lease.ReadOnly);
        var pin = new EnginePin(await read.EngineIdentityAsync(ct), read.OperationFingerprint());
        Assert.StartsWith(transport + "/", pin.SocketFingerprint);
        Assert.Equal(native ? "podman/vm/%2Fdata/True" : "docker/vm", pin.Identity);
        using (var remoteSession = new Session())
        {
            var lease = remoteSession.Activate(profile, review.Endpoint, pin.Identity, pin.SocketFingerprint, readOnly: false);
            using var client = await review.ConnectRemote(lease);
            Assert.Equal(pin.Identity, await client.EngineIdentityAsync(ct));
        }
        if (review.Target is not TlsTarget || !native)
        {
            var binding = new Projects.Binding(Save(native ? "podman" : "docker", ""), review.Endpoint,
                native ? "vm/%2Fdata/True" : "vm", directory.FullName, "demo", []);
            var endpoint = review.Endpoint;
            if (review.Target is TlsTarget tls)
            {
                binding = binding with { TlsCaFile = tls.CaFile, TlsCertFile = tls.CertificateFile, TlsKeyFile = tls.KeyFile };
                endpoint = "tcp://" + new Uri(tls.Origin).Authority;
            }
            var result = await read.ComposeAsync(binding, true, ct, (_, _, args, _) =>
            {
                Assert.Equal(native ? "--url" : "--host", args[0]);
                Assert.Equal(endpoint, args[1]);
                var info = native
                    ? """{"host":{"hostname":"vm","security":{"rootless":true}},"store":{"graphRoot":"/data"}}"""
                    : "vm";
                return Task.FromResult((0, args.Contains("info") ? info : ""));
            });
            Assert.Equal(Projects.State.Ready, result.State);
        }
        var row = Assert.Single(await read.ListAsync(ct));
        var attempt = (await read.OverviewAsync(row.Source, ct)).Evidence.Source;
        var direct = await read.PreviewContainerAsync(RuntimeAction.Restart, row.Source, ct);
        Assert.Equal(read.Lease.Generation, direct.Generation);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => owner.WritableEngineAsync(read, pin.Identity, "wrong", ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => owner.WritableEngineAsync(read, "wrong", pin.SocketFingerprint, ct));
        await Assert.ThrowsAsync<ContainerIOException>(() => read.FollowLogsAsync(attempt, pin with { Identity = "wrong" }, ct).ToListAsync().AsTask());
        Assert.Equal("ready\n", Assert.Single(await read.FollowLogsAsync(attempt, pin, ct).ToListAsync()).Text);
        Assert.Equal(1, follows);
        dropLogs = true;
        await Assert.ThrowsAsync<ContainerIOException>(() => read.FollowLogsAsync(attempt, pin, ct).ToListAsync().AsTask());
        Assert.Equal(2, follows);

        var writer = await owner.WritableEngineAsync(read, pin.Identity, pin.SocketFingerprint, ct);
        Assert.False(writer.CanOperate);
        Assert.Equal(profile, writer.Lease.Profile);
        Assert.Equal(review.Endpoint, writer.Lease.Endpoint);
        await Assert.ThrowsAsync<ArgumentException>(() => writer.ComposeAsync(
            new("docker", review.Endpoint, "other", "dir", "project", []), true));
        var selection = new StandaloneSelection(row.Source, row.Names, row.State, Managed: false);
        var restart = new EngineOperation.Container(RuntimeAction.Restart, selection);
        var directRestart = await read.PreviewWriteAsync(restart, ct);
        var beforePreview = requests;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            writer.PreviewWriteAsync(restart with { Action = RuntimeAction.Pull }, ct));
        if (!native)
        {
            var options = new CreateOptions("demo", Image, [], new Dictionary<string, string>(),
                new Dictionary<int, int>(), new Dictionary<string, string>());
            foreach (var changed in new[] { options with { Name = "other" },
                options with { ImageId = "sha256:" + Id } })
                await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                    writer.PreviewWriteAsync(new EngineOperation.Create("demo", Image, changed), ct));
        }
        Assert.Equal(beforePreview, requests);

        var selected = await writer.RevalidateStandaloneAsync(selection, ct);
        Assert.NotEqual(row.Source.Generation, selected.Source.Generation);
        Assert.Equal(writer.Lease.Generation, selected.Source.Generation);
        Assert.Equal(row.Source.WorkloadId, selected.Source.WorkloadId);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            writer.PreviewWriteAsync(restart with { Selection = selection with { Names = ["renamed"] } }, ct));
        Task<RuntimePlan> Preview() => writer.PreviewWriteAsync(restart, ct);
        var stale = await Preview();
        Assert.Equal(Id, stale.Target);
        Assert.Equal(writer.Lease.Generation, stale.Generation);
        Assert.Equal(RuntimeAction.Restart, stale.Action);
        drift = true;
        Assert.Equal(WriteState.Rejected, (await writer.ConfirmAsync(stale, ct)).State);
        Assert.Equal(WriteState.Rejected, (await read.ConfirmAsync(direct, ct)).State);
        drift = false;
        Assert.Equal(0, restarts);
        Assert.Equal(WriteState.Succeeded, (await read.ConfirmAsync(directRestart, ct)).State);
        Assert.Equal(WriteState.Rejected, (await read.ConfirmAsync(directRestart, ct)).State);
        drop = true;
        Assert.Equal(WriteState.Unknown, (await writer.ConfirmAsync(await Preview(), ct)).State);
        Assert.Equal(2, restarts);
        if (native) Assert.Equal(RuntimeAction.Pull, (await writer.PreviewPullAsync("demo", "v1", ct)).Action);
        else
        {
            var pull = await writer.PreviewPullAsync("demo", "v1", ct);
            Assert.Equal(WriteState.Succeeded, (await writer.ConfirmAsync(pull, ct)).State);
            Assert.Equal(1, pulls);
            var remove = await writer.PreviewRemoveImageAsync(Image, ct);
            Assert.False(removed);
            Assert.Equal(WriteState.Succeeded, (await writer.ConfirmAsync(remove, ct)).State);
            Assert.True(removed);
        }
        var fresh = (await writer.OverviewAsync(selected.Source, ct)).Evidence.Source;
        using var revoke = new CancellationTokenSource();
        var grant = new ExecAuthorization(writer.Lease, ExecPermission.InteractiveShell, revoke.Token);
        var shell = await writer.PreviewTerminalAsync(fresh, ContainerShell.Sh, grant, ct);
        Assert.Equal(0, execPosts);
        using var terminal = await writer.ConfirmTerminalAsync(shell, ct);
        await Assert.ThrowsAsync<ContainerIOException>(() => writer.ConfirmTerminalAsync(shell, ct));
        await terminal.WriteAsync("x"u8.ToArray(), ct);
        var buffer = new byte[1];
        Assert.Equal(1, await terminal.ReadAsync(buffer, ct));
        Assert.Equal((byte)'x', buffer[0]);
        revoke.Cancel();
        await closed.Task.WaitAsync(ct);
        Assert.True(terminal.Closed.IsCancellationRequested);
        Assert.Equal(2, execPosts);

        var pending = await Preview();
        if (config != null)
        {
            var contents = File.ReadAllText(config);
            File.AppendAllText(config, "\n");
            Assert.Throws<UnauthorizedAccessException>(() => read.OperationFingerprint());
            Assert.Equal(WriteState.Rejected, (await writer.ConfirmAsync(pending, ct)).State);
            File.WriteAllText(config, contents);
        }
        if (rotate != null)
        {
            pending = await Preview();
            var before = requests;
            await rotate();
            Assert.Equal(WriteState.Rejected, (await writer.ConfirmAsync(pending, ct)).State);
            Assert.Equal(before, requests);
        }
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = writer.Lease.Lifetime.Register(ended.SetResult);
        await slot.DisconnectAsync(read.Lease);
        await ended.Task.WaitAsync(ct);
        Assert.False(read.CanOperate);
        Assert.Equal(2, restarts);
        timeout.Cancel();
        await server;
    }

    [Theory]
    [InlineData(SocketKind.Docker)]
    [InlineData(SocketKind.Podman)]
    public async Task MutualTls(SocketKind kind)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var now = DateTimeOffset.UtcNow;
        using var rootKey = ECDsa.Create();
        var root = new CertificateRequest("CN=root", rootKey, HashAlgorithmName.SHA256);
        root.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var ca = root.CreateSelfSigned(now.AddDays(-1), now.AddDays(1));
        using var key = ECDsa.Create();
        var leaf = new CertificateRequest("CN=test", key, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        leaf.CertificateExtensions.Add(san.Build());
        X509Certificate2 Issue(byte serial)
        {
            using var issued = leaf.Create(ca, now.AddHours(-1), now.AddHours(1), [serial]);
            return issued.CopyWithPrivateKey(key);
        }
        using var client = Issue(1);
        using var server = Issue(2);
        using var replacement = Issue(3);
        var current = server;
        var tls = new TlsTarget($"https://{listener.LocalEndpoint}", Save("ca", ca.ExportCertificatePem()),
            Save("cert", client.ExportCertificatePem()), Save("key", key.ExportPkcs8PrivateKeyPem())) { Kind = kind };
        var profile = Profile.ForTarget(kind == SocketKind.Podman ? tls :
            new DiscoveredTarget(EngineSource.DockerContext, "fixture", $"tcp://{listener.LocalEndpoint}",
                EngineProvider.Unknown, EnginePrivilege.Unknown, Tls: tls));
        await Exercise(new(profile), "mtls", async ct =>
        {
            var socket = await listener.AcceptSocketAsync(ct);
            var stream = new SslStream(new NetworkStream(socket, true), false, (_, cert, _, _) => client.Equals(cert));
            try
            {
                await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    { ServerCertificate = current, ClientCertificateRequired = true }, ct);
                return stream;
            }
            catch (Exception e) when (current == replacement && e is AuthenticationException or IOException)
            {
                stream.Dispose();
                return Stream.Null;
            }
        }, () => { current = replacement; return Task.CompletedTask; }, tls.KeyFile);
    }

    [Theory]
    [InlineData(SocketKind.Docker)]
    [InlineData(SocketKind.Podman)]
    public async Task WindowsPipe(SocketKind kind)
    {
        if (!OperatingSystem.IsWindows()) return;
        var name = Guid.NewGuid().ToString("N");
        await Exercise(new(Profile.ForTarget(new PipeTarget(name) { Kind = kind })), "npipe", async ct =>
        {
            var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, -1, PipeTransmissionMode.Byte,
                PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
            try { await pipe.WaitForConnectionAsync(ct); return pipe; }
            catch { pipe.Dispose(); throw; }
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OpenSsh(bool native)
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/ssh")) return;
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        var path = FilePath("engine");
        listener.Bind(new UnixDomainSocketEndPoint(path));
        listener.Listen();
        var fixture = FilePath("server");
        using var build = Process.Start(new ProcessStartInfo("go")
        {
            WorkingDirectory = Path.Combine(AppContext.BaseDirectory, "../../../sshfixture"),
            ArgumentList = { "build", "-p=1", "-mod=readonly", "-o", fixture, "." }
        })!;
        await build.WaitForExitAsync(Token);
        Assert.Equal(0, build.ExitCode);
        using var server = Process.Start(new ProcessStartInfo(fixture)
        {
            WorkingDirectory = directory.FullName, ArgumentList = { path },
            RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false
        })!;
        try
        {
            var port = int.Parse((await server.StandardOutput.ReadLineAsync(Token))!);
            var key = FilePath("client");
            var profile = Profile.ForTarget(new DiscoveredTarget(
                native ? EngineSource.PodmanConnection : EngineSource.DockerContext, "test",
                $"ssh://fixture@127.0.0.1:{port}" + (native ? path : ""),
                native ? EngineProvider.PodmanMachine : EngineProvider.Unknown, EnginePrivilege.Unknown,
                IdentityFile: native ? key : null));
            var review = new EngineReview(profile) { LoopbackSshFiles = (FilePath("known"), native ? null : key) };
            await Exercise(review, "ssh", async ct => new NetworkStream(await listener.AcceptAsync(ct), true),
                async () =>
                {
                    // Both keys are trusted by OpenSSH. Only one was approved.
                    await server.StandardInput.WriteAsync("r");
                    await server.StandardInput.FlushAsync();
                    Assert.Equal("rotated", await server.StandardOutput.ReadLineAsync(Token));
                }, native ? key : null);
        }
        finally
        {
            server.StandardInput.Close();
            await server.WaitForExitAsync();
        }
    }
}
