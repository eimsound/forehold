using System.IO.Pipes;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Forehold.Transports;
using Xunit;

public class TransportTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory();
    public void Dispose() => directory.Delete(true);

    [Fact]
    public void LocalPathsOnly()
    {
        Assert.Equal(Presence.Unchecked, Discovery.Local("", null, true, _ => throw new Exception()).Single().Presence);
        if (OperatingSystem.IsWindows()) return;
        var paths = Discovery.Local("/home/a", "/run/user/42", false, p => p == "/run/user/42/docker.sock").ToList();
        Assert.Equal(5, paths.Count);
        Assert.Equal("unix:///run/user/42/docker.sock", paths.Single(p => p.Presence == Presence.Present).Endpoint);
    }

    [Theory]
    [InlineData("kiri", ProviderHint.Kiri)]
    [InlineData("colima-dev", ProviderHint.Colima)]
    [InlineData("lima-test", ProviderHint.Lima)]
    [InlineData("orbstack", ProviderHint.OrbStack)]
    [InlineData("rancher-desktop", ProviderHint.RancherDesktop)]
    [InlineData("wsl-ubuntu", ProviderHint.Wsl)]
    [InlineData("desktop-linux", ProviderHint.DockerDesktop)]
    [InlineData("prod", ProviderHint.Unknown)]
    public void Context(string name, ProviderHint expected)
    {
        using var doc = JsonDocument.Parse("""
            [{"Name":"NAME","Endpoints":{"docker":{"Host":"unix:///run/docker.sock","SkipTLSVerify":true}}}]
            """.Replace("NAME", name));
        var item = Discovery.DockerContexts(doc.RootElement).Single();
        Assert.Equal(expected, item.Provider);
        Assert.True(item.SkipTlsVerify);
    }

    [Fact]
    public void Connections()
    {
        using var doc = JsonDocument.Parse("""
            {"Connection":{"Connections":{"dev":{"URI":"ssh://user@localhost:2222/run/user/42/podman/podman.sock","Identity":"/missing","IsMachine":true}}}}
            """);
        var item = Discovery.PodmanConnections(doc.RootElement).Single();
        Assert.Equal(ProviderHint.PodmanMachine, item.Provider);
        Assert.Equal(42u, item.Uid);
        Assert.Equal("/missing", item.IdentityFile);
        Assert.Equal(PrivilegeHint.Rootless, item.Privilege);
        using var bad = JsonDocument.Parse("""[{"Name":"a","URI":"ssh://user:pw@host"}]""");
        Assert.Throws<JsonException>(() => Discovery.PodmanConnections(bad.RootElement).Single());
    }

    [Theory]
    [InlineData("-oProxyCommand=x")]
    [InlineData("x\0")]
    [InlineData("x\u007f")]
    [InlineData("a b")]
    public void RejectArguments(string arg)
    {
        Assert.Throws<ArgumentException>(() => EngineTransport.DockerSsh(arg, "user", 22));
        Assert.Throws<ArgumentException>(() => EngineTransport.DockerSsh("host", arg, 22));
    }

    [Fact]
    public async Task FixedDestination()
    {
        Assert.Throws<ArgumentException>(() => EngineTransport.NamedPipe("npipe:////server/pipe/docker_engine"));
        var args = SshStream.Command("target", "user", 22, "/usr/bin/ssh").ArgumentList;
        Assert.Contains("-oStrictHostKeyChecking=yes", args);
        Assert.Equal(["target", "docker", "system", "dial-stdio"], args.TakeLast(4));
        using var transport = EngineTransport.DockerSsh("target", "user", 22);
        using var client = new HttpClient(transport.Handler) { BaseAddress = transport.BaseAddress };
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetAsync("http://another/"));
        client.DefaultRequestHeaders.Host = "another";
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetAsync("/"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stdio(bool hang)
    {
        if (OperatingSystem.IsWindows()) return;
        var path = Path.Combine(directory.FullName, "fixture");
        File.WriteAllText(path, "#!/bin/sh\nread line\necho $$ > '" + path + ".pid'\n" +
            (hang ? "exec /bin/sleep 30" : "printf 'HTTP/1.1 302 Found\\r\\nLocation: /next\\r\\nContent-Length: 0\\r\\n\\r\\n'"));
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        using var transport = EngineTransport.Ssh("host", "user", 22, path);
        using var client = new HttpClient(transport) { BaseAddress = transport.BaseAddress };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var request = client.GetAsync("/version", timeout.Token);
        if (!hang)
        {
            Assert.Equal(HttpStatusCode.Redirect, (await request).StatusCode);
            return;
        }
        while (!File.Exists(path + ".pid")) await Task.Delay(10, timeout.Token);
        timeout.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        var pid = int.Parse(File.ReadAllText(path + ".pid"));
        Assert.Throws<ArgumentException>(() => System.Diagnostics.Process.GetProcessById(pid));
    }

    [Fact]
    public async Task WindowsPipe()
    {
        if (!OperatingSystem.IsWindows()) return;
        var name = Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var transport = EngineTransport.NamedPipe("npipe:////./pipe/" + name);
        using var client = new HttpClient(transport) { BaseAddress = transport.BaseAddress };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var request = client.GetStringAsync("/", timeout.Token);
        await server.WaitForConnectionAsync(timeout.Token);
        await Respond(server, timeout.Token);
        Assert.Equal("OK", await request);
    }

    private static async Task Respond(Stream stream, CancellationToken token)
    {
        using var reader = new StreamReader(stream, leaveOpen: true);
        while (await reader.ReadLineAsync(token) is { Length: > 0 }) { }
        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nOK"u8.ToArray(), token);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task MutualTls(bool trusted, bool matching)
    {
        var now = DateTimeOffset.UtcNow;
        using var key = RSA.Create(2048);
        var root = new CertificateRequest("CN=root", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        root.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var ca = root.CreateSelfSigned(now.AddDays(-1), now.AddDays(2));
        using var leafKey = RSA.Create(2048);
        var leaf = new CertificateRequest("CN=fixture", leafKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(matching ? IPAddress.Loopback : IPAddress.Parse("127.0.0.2"));
        leaf.CertificateExtensions.Add(san.Build());
        using var issued = leaf.Create(ca, now.AddHours(-1), now.AddDays(1), [1]);
        using var server = issued.CopyWithPrivateKey(leafKey);
        using var other = new CertificateRequest("CN=other", leafKey, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1).CreateSelfSigned(now.AddHours(-1), now.AddDays(1));
        string Save(string name, string pem)
        {
            var path = Path.Combine(directory.FullName, name);
            File.WriteAllText(path, pem);
            return path;
        }

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var transport = EngineTransport.MutualTls(new Uri($"https://{listener.LocalEndpoint}/"),
            Save("ca", (trusted ? ca : other).ExportCertificatePem()), Save("cert", issued.ExportCertificatePem()),
            Save("key", leafKey.ExportPkcs8PrivateKeyPem()));
        using var client = new HttpClient(transport) { BaseAddress = transport.BaseAddress };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var request = client.GetStringAsync("/", timeout.Token);
        using var socket = await listener.AcceptTcpClientAsync(timeout.Token);
        using var tls = new SslStream(socket.GetStream(), false, (_, cert, _, _) => issued.Equals(cert));
        try
        {
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                { ServerCertificate = server, ClientCertificateRequired = true }, timeout.Token);
            Assert.True(trusted && matching);
            await Respond(tls, timeout.Token);
            Assert.Equal("OK", await request);
        }
        catch (Exception e) when ((!trusted || !matching) && e is IOException or AuthenticationException)
        {
            var failure = await Assert.ThrowsAsync<HttpRequestException>(() => request);
            Assert.IsType<AuthenticationException>(failure.InnerException);
        }
    }

    [Fact]
    public void NativeAndIsolatedConfiguration()
    {
        foreach (string alias in new[] { "a@host", "host;echo", "vm:local", new string('a', 253) })
            Assert.Equal(alias, SshStream.Command(alias, null, null, "ssh").ArgumentList[^4]);
        var command = SshStream.Command("_dev+%1", null, null, "ssh");
        SshStream.RequireProof(command, null);
        Assert.Contains("_dev+%1", command.ArgumentList);
        Assert.Contains("-oControlMaster=no", command.ArgumentList);
        Assert.Contains("-oControlPath=none", command.ArgumentList);
        foreach (var option in new[] { "-F", "-oProxyCommand=none", "-oProxyJump=none", "-l", "-p", "-oIdentityAgent=none",
            "-oIdentitiesOnly=yes", "-oIdentityFile=none", "-oCertificateFile=none" })
            Assert.DoesNotContain(option, command.ArgumentList);
        Assert.Equal(Environment.GetEnvironmentVariable("PATH"), command.Environment["PATH"]);
        command.Environment.TryGetValue("SSH_AUTH_SOCK", out var agent);
        Assert.Equal(Environment.GetEnvironmentVariable("SSH_AUTH_SOCK"), agent);
        var fixture = SshStream.Command("vm", "user", 2222, "ssh");
        SshStream.RequireProof(fixture, new("known-hosts", "key"));
        foreach (var option in new[] { "-F", "none", "-oControlMaster=no", "-oControlPath=none", "-oProxyCommand=none", "-l", "user",
            "-p", "2222", "-oIdentityAgent=none", "-oGlobalKnownHostsFile=none", "-oUserKnownHostsFile=known-hosts" })
            Assert.Contains(option, fixture.ArgumentList);
    }

    [Fact]
    public async Task DisposeDuringEofDoesNotReadDisposedProcess()
    {
        if (OperatingSystem.IsWindows()) return;
        var start = SshStream.Command("alias", null, null, "/bin/sh");
        start.ArgumentList.Clear();
        start.ArgumentList.Add("-c");
        // Finish stdout before the second read, keeping the diagnostic pipe open.
        start.ArgumentList.Add("printf x; exec 1>&-; echo 'debug1: Server host key: ssh-ed25519 SHA256:" +
            new string('a', 43) + "' >&2; exec /bin/sleep 30");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var ssh = new SshStream(start, timeout.Token, new PeerProof("alias"));
        await ssh.Verified.WaitAsync(timeout.Token);
        byte[] buffer = new byte[1];
        Assert.Equal(1, await ssh.ReadAsync(buffer, timeout.Token));
        var pending = ssh.ReadAsync(buffer, timeout.Token);
        ssh.Dispose();
        Assert.Equal(0, await pending);
    }

    [Theory]
    [InlineData("key")]
    [InlineData("certificate")]
    public async Task HostProof(string type)
    {
        if (OperatingSystem.IsWindows()) return;
        string key = "SHA256:" + new string('a', 43);
        var start = SshStream.Command("alias", null, null, "/bin/sh");
        start.ArgumentList.Clear();
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add($"echo 'debug1: Server host {type}: ssh-ed25519 {key}" +
            (type == "key" ? "" : ", serial 3 ID test") + "' >&2");
        var proof = new PeerProof("alias");
        using var ssh = new SshStream(start, default, proof);
        await ssh.Verified;
        Assert.StartsWith("ssh/" + key, proof.Fingerprint());
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task BoundedSshDiagnostics(bool forward, bool verify)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var fixture = Path.Combine(dir.FullName, "ssh");
            File.WriteAllText(fixture, "#!/bin/sh\nprintf '%20000sTOKEN=raw: permission denied' x >&2\nexit 255\n");
            File.SetUnixFileMode(fixture, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            var proof = verify ? new PeerProof("alias") : null;
            using var transport = forward ? EngineTransport.Forward("alias", null, null, "/run/p", null, fixture, proof)
                : EngineTransport.Ssh("alias", null, null, fixture, proof);
            using var client = new HttpClient(transport) { BaseAddress = transport.BaseAddress };
            var error = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("/"));
            Assert.Contains("TOKEN=raw: permission denied", error.ToString());
            Assert.True(error.Message.Length < 9000);
        }
        finally { dir.Delete(true); }
    }
}
