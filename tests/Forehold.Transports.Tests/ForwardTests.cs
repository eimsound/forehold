using System.Net.Sockets;
using Forehold.Transports;
using Xunit;

public class ForwardTests
{
    [Fact]
    public void UsesOnlyExplicitSocketForwarding()
    {
        var start = SshStream.Command("vm", "dev", 2222, "fixture", "/tmp/local",
            "/run/user/42/podman/podman.sock", "/keys/my key");
        SshStream.RequireProof(start, null);
        Assert.Contains("-oControlMaster=no", start.ArgumentList);
        Assert.Contains("-oControlPath=none", start.ArgumentList);
        Assert.False(start.UseShellExecute);
        Assert.DoesNotContain("-F", start.ArgumentList);
        Assert.Contains("-oStrictHostKeyChecking=yes", start.ArgumentList);
        Assert.Contains("-oUpdateHostKeys=no", start.ArgumentList);
        Assert.Contains("-oIdentitiesOnly=yes", start.ArgumentList);
        Assert.Contains("/keys/my key", start.ArgumentList);
        Assert.DoesNotContain("-oClearAllForwardings=yes", start.ArgumentList);
        Assert.Equal(["-N", "-oExitOnForwardFailure=yes", "-L", "/tmp/local:/run/user/42/podman/podman.sock", "--", "vm"],
            start.ArgumentList.TakeLast(6));
        foreach (var path in new[] { "/x:9999", "relative", "/x/%h", "/../y", "/x;id", "//remote", "/x y" })
            Assert.Throws<ArgumentException>(() => SshStream.Command("vm", "dev", 22, "fixture", "/tmp/local", path));
        Assert.Throws<ArgumentException>(() =>
            SshStream.Command("vm", "dev", 22, "fixture", "/tmp/local", "/run/p", "/keys/%h"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PrivateForwardDiesWithTransport(bool cancel)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var fixture = Path.Combine(dir.FullName, "fixture");
            File.WriteAllText(fixture, """
                #!/bin/sh
                while [ "$1" != "-L" ]; do shift; done
                echo $$ > "$0.pid"
                echo "${2%%:*}" > "$0.path"
                exec /bin/sleep 30
                """);
            File.SetUnixFileMode(fixture, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var token = timeout.Token;
            string path;
            using (var transport = EngineTransport.Forward("vm", "dev", 22, "/run/p", null, fixture))
            using (var client = new HttpClient(transport) { BaseAddress = transport.BaseAddress })
            {
                Assert.False(File.Exists(fixture + ".pid"));
                var request = client.GetStringAsync("/version", token);
                while (!File.Exists(fixture + ".path") || (path = File.ReadAllText(fixture + ".path").Trim()).Length == 0)
                    await Task.Delay(10, token);
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                    File.GetUnixFileMode(Path.GetDirectoryName(path)!));
                if (cancel)
                {
                    timeout.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
                }
                else
                {
                    using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                    listener.Bind(new UnixDomainSocketEndPoint(path));
                    listener.Listen();
                    using var socket = await listener.AcceptAsync(token);
                    using var stream = new NetworkStream(socket);
                    using var reader = new StreamReader(stream);
                    Assert.Equal("GET /version HTTP/1.1", await reader.ReadLineAsync(token));
                    while (await reader.ReadLineAsync(token) is { Length: > 0 }) { }
                    await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nOK"u8.ToArray(), token);
                    Assert.Equal("OK", await request);
                }
            }
            Assert.False(Directory.Exists(Path.GetDirectoryName(path)));
            var pid = int.Parse(File.ReadAllText(fixture + ".pid"));
            Assert.Throws<ArgumentException>(() => System.Diagnostics.Process.GetProcessById(pid));
        }
        finally { dir.Delete(true); }
    }
}
