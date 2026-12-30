using Forehold.Application;
using Forehold.Connections;
using System.Diagnostics;
using System.Reflection;
using Fuju;
using Fuju.Testing;
using System.IO.Pipes;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Xunit;

namespace Forehold.Desktop.Tests.EngineUI;

public sealed partial class EngineUiTests
{
    sealed class MutualTls : IDisposable
    {
        readonly TcpListener listener = new(IPAddress.Loopback, 0);
        readonly X509Certificate2 client, server, replacement;
        internal volatile bool Rotate;
        internal readonly TlsTarget Target;
        internal string Peer => server.GetCertHashString(HashAlgorithmName.SHA256);

        internal MutualTls(DirectoryInfo directory, SocketKind kind)
        {
            string Save(string name, string pem)
            {
                var file = Path.Combine(directory.FullName, name);
                File.WriteAllText(file, pem);
                return file;
            }
            using var caKey = ECDsa.Create();
            var root = new CertificateRequest("CN=fixture", caKey, HashAlgorithmName.SHA256);
            root.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            var now = DateTimeOffset.UtcNow;
            using var ca = root.CreateSelfSigned(now.AddDays(-1), now.AddDays(1));
            X509Certificate2 Issue(ECDsa key, byte serial)
            {
                var request = new CertificateRequest("CN=fixture-leaf", key, HashAlgorithmName.SHA256);
                var san = new SubjectAlternativeNameBuilder();
                san.AddIpAddress(IPAddress.Loopback);
                request.CertificateExtensions.Add(san.Build());
                using var leaf = request.Create(ca, now.AddHours(-1), now.AddHours(1), [serial]);
                return leaf.CopyWithPrivateKey(key);
            }
            using var clientKey = ECDsa.Create();
            using var serverKey = ECDsa.Create();
            client = Issue(clientKey, 1);
            server = Issue(serverKey, 2);
            replacement = Issue(serverKey, 3);
            listener.Start();
            Target = new($"https://{listener.LocalEndpoint}", Save("ca", ca.ExportCertificatePem()),
                Save("cert", client.ExportCertificatePem()), Save("key", clientKey.ExportPkcs8PrivateKeyPem())) { Kind = kind };
        }

        internal async Task<Stream> Accept(CancellationToken token)
        {
            var socket = await listener.AcceptSocketAsync(token);
            var stream = new SslStream(new NetworkStream(socket, true), false, (_, cert, _, _) => client.Equals(cert));
            try
            {
                await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    { ServerCertificate = Rotate ? replacement : server, ClientCertificateRequired = true }, token);
                return stream;
            }
            catch (Exception e) when (Rotate && e is AuthenticationException or IOException)
            {
                stream.Dispose();
                return Stream.Null;
            }
            catch { stream.Dispose(); throw; }
        }

        public void Dispose()
        {
            listener.Dispose();
            client.Dispose();
            server.Dispose();
            replacement.Dispose();
        }
    }

    static void OpenReviewed(UITest ui, Shell shell, SocketFixture server)
    {
        ViewContainers(ui, shell);
        ui.RunUntil(() => shell.Page.Length == 1 || shell.Error != "");
        ui.RunUntilIdle();
        Assert.Empty(shell.Error);
        Assert.True(shell.Engine!.CanOperate);
        Assert.True(shell.Engine.Lease.ReadOnly);
        ui.Click(ui.FindByText("api-gateway"));
    }

    void ExerciseTransport(Profile profile, SocketFixture server, string transport, string peer)
    {
        Files.Change(null, profile);
        var review = new EngineReview(profile);
        var podman = review.Kind == Forehold.Runtime.EngineKind.Podman;
        void Configure(EngineReview target)
        {
            if (transport != "SSH") return;
            // Use the application's loopback-only test hook. Never consult personal SSH credentials.
            typeof(EngineReview).GetProperty("LoopbackSshFiles", BindingFlags.NonPublic | BindingFlags.Instance)!
                .SetValue(target, (Path.Combine(root.FullName, "known"), podman ? null : Path.Combine(root.FullName, "client")));
        }
        var shell = new Shell(Files, null, null, Language) { ConfigureEngineFixture = Configure };
        using var ui = UITest.Mount(new Window("Fixture", new Size(800, 560), () => shell));
        ui.RunUntil(() => shell.Ready);
        OpenReviewed(ui, shell, server);
        ui.Expect("engine-caption").HasText($"{review.Kind} · {transport}");
        Assert.False(ui.FindByTestId<TextNode>("engine-caption").IsTrimmed);
        var reader = shell.Engine!;
        var pin = reader.OperationFingerprint();
        Assert.Contains(peer, pin);
        Assert.Equal(podman ? 2 : 3, server.Requests.Count);
        Assert.Empty(server.Writes);
        ui.Click("open-log");
        ui.RunUntil(() => shell.ActiveLog is { } tab && !tab.Busy.Value);
        WaitFor(ui, "log-live");
        var prefix = podman ? "/v5.0.0/libpod" : "/v1.45";
        ConfirmReviewedStreams(ui, shell, server, $"{prefix}/containers/{SocketFixture.Id}", capture: transport == "mTLS");
        ui.Click("write-Stop");
        WaitFor(ui, "write-confirm");
        if (transport == "mTLS") Capture(ui, "transport-write");
        ui.Expect("write-evidence").ContainsText(reader.Lease.Endpoint);
        ui.Expect("write-evidence").ContainsText(pin);
        Assert.Empty(ui.FindAllContainingText(UiText.Words.FileFingerprint));
        Assert.Empty(ui.FindAllContainingText(Path.Combine(root.FullName, "key")));
        Assert.Empty(ui.FindAllContainingText(Path.Combine(root.FullName, "client")));
        WaitFor(ui, "write-confirm");
        if (transport == "mTLS") Capture(ui, "transport-confirm");
        Assert.DoesNotContain(server.Writes, r => r.Contains("/stop?"));
        ui.Click("write-confirm");
        ui.RunUntil(() => !shell.EngineSubmitting && !shell.Loading && !shell.Filtering);
        WaitFor(ui, "write-result");
        Assert.Single(server.Writes, r => r.EndsWith(podman ? "/stop?timeout=10" : "/stop?t=10"));
        Assert.Equal("exited", Assert.Single(shell.Page).Container!.State);
        Assert.Same(reader, shell.Engine);
        Assert.True(reader.Lease.ReadOnly);
        Assert.True(ui.Await(shell.CloseAsync()));
    }

    [Fact]
    public void ImportedTlsReviewsExecuteIndependently()
    {
        using var tls = new MutualTls(root, SocketKind.Docker);
        using var server = new SocketFixture(tls.Accept);
        var profile = Profile.ForTarget(new DiscoveredTarget(EngineSource.DockerContext, "dev",
            tls.Target.Origin.Replace("https:", "tcp:"), EngineProvider.Unknown, EnginePrivilege.Unknown, Tls: tls.Target));
        ExerciseTransport(profile, server, "mTLS", "mtls/" + tls.Peer);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LoopbackSshReviewsExecuteIndependently(bool podman)
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/ssh")) return;
        var path = Path.Combine(root.FullName, "engine");
        var fixture = Path.Combine(root.FullName, "sshfixture");
        using var engine = new SocketFixture(path);
        using var build = Process.Start(new ProcessStartInfo("go")
        {
            WorkingDirectory = Path.Combine(AppContext.BaseDirectory, "../../../../Forehold.Application.Tests/sshfixture"),
            ArgumentList = { "build", "-p=1", "-mod=readonly", "-o", fixture, "." },
            RedirectStandardError = true
        })!;
        var stderr = build.StandardError.ReadToEndAsync();
        if (!build.WaitForExit(60000))
        {
            build.Kill(entireProcessTree: true);
            Assert.Fail($"SSH fixture go build timed out after 60 seconds. {await stderr}");
        }
        Assert.True(build.ExitCode == 0, $"SSH fixture go build exited with code {build.ExitCode}. {await stderr}");
        using var ssh = Process.Start(new ProcessStartInfo(fixture)
        {
            WorkingDirectory = root.FullName, ArgumentList = { path },
            RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false
        })!;
        try
        {
            var port = int.Parse(ssh.StandardOutput.ReadLine()!);
            var entry = new DiscoveredTarget(podman ? EngineSource.PodmanConnection : EngineSource.DockerContext,
                podman ? "podman-machine-test" : "dev", $"ssh://fixture@127.0.0.1:{port}" + (podman ? path : ""),
                podman ? EngineProvider.PodmanMachine : EngineProvider.Unknown, EnginePrivilege.Unknown,
                IdentityFile: podman ? Path.Combine(root.FullName, "client") : null);
            ExerciseTransport(Profile.ForTarget(entry), engine, "SSH", "ssh/SHA256:");
        }
        finally
        {
            ssh.StandardInput.Close();
            ssh.WaitForExit();
        }
    }

    [Fact]
    public void PipeOperationsRequireWindows()
    {
        var name = Guid.NewGuid().ToString("N");
        var profile = Profile.ForTarget(new PipeTarget(name));
        if (!OperatingSystem.IsWindows())
        {
            Files.Change(null, profile);
            using var ui = Mount(out var shell);
            ui.Expect("engine-caption").HasText($"Docker · {UiText.Words.Unsupported}");
            ui.Click("retry-connection");
            Assert.Equal(UiText.Words.Unsupported, shell.Error);
            Assert.Null(shell.Engine);
            Assert.False(shell.Connecting);
            return;
        }
        using var server = new SocketFixture(async token =>
        {
            var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, -1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try { await pipe.WaitForConnectionAsync(token); return pipe; }
            catch { pipe.Dispose(); throw; }
        });
        ExerciseTransport(profile, server, Expected("Named pipe", "命名管道"), "npipe/");
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("file")]
    [InlineData("certificate")]
    [InlineData("tab")]
    [InlineData("execution")]
    [InlineData("selection")]
    [InlineData("live")]
    [InlineData("terminal")]
    public void PodmanTlsReviewCannotBeReused(string change)
    {
        using var tls = new MutualTls(root, SocketKind.Podman);
        using var server = new SocketFixture(tls.Accept);
        Files.Change(null, Profile.ForTarget(tls.Target));
        using var ui = Mount(out var shell);
        OpenReviewed(ui, shell, server);
        var lease = shell.Engine!.Lease;
        if (change == "live")
        {
            ui.Press('l');
            WaitFor(ui, "log-live");
            ui.RunUntil(() => shell.ActiveLog?.Snapshot.Value != null);
            server.StartedAt = "2026-02-02T00:00:00Z";
            ui.Click("log-live");
            ui.RunUntil(() => shell.ActiveLog!.Error.Value.Length > 0 || shell.ActiveLog.Ended.Value);
            Assert.DoesNotContain(server.Requests, r => r.Contains("follow=true"));
        }
        else if (change == "terminal")
        {
            ui.Click("open-terminal");
            PreviewShell(ui, server);
            server.Engine = "replacement";
            ConfirmShell(ui);
            ui.RunUntil(() => shell.Notice.Length > 0);
            Assert.Empty(shell.LogTabs);
        }
        else
        {
            ui.Click("write-Stop");
            {
                WaitFor(ui, "write-confirm");
                if (change == "expired")
                {
                    Assert.True(ui.Await(shell.CloseAsync()));
                    Assert.True(lease.Lifetime.IsCancellationRequested);
                    Assert.Empty(server.Writes);
                    return;
                }
                if (change == "file") File.AppendAllText(tls.Target.KeyFile, "\n");
                if (change == "certificate") tls.Rotate = true;
                if (change == "tab") shell.Tab = DetailTab.Logs;
                if (change == "execution") server.StartedAt = "2026-02-02T00:00:00Z";
                if (change == "selection") shell.Selected = null;
                ui.RunUntilIdle();
                if (change is "selection" or "tab") Assert.False(ui.FindByTestId("write-confirm").IsEffectivelyEnabled);
                ui.Click("write-confirm");
            }
            if (change is not ("selection" or "tab")) WaitFor(ui, "write-result");
            else Dismiss(ui);
        }
        ui.RunUntil(() => !shell.EngineSubmitting);
        Assert.True(ui.Await(shell.CloseAsync()));
        Assert.Empty(server.Writes);
    }
}
