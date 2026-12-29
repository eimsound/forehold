using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Forehold.Projects.Tests;

public sealed class NativeComposeTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory().FullName;
    string PathOf(string file) => Path.Combine(root, file);
    static string Digest(string file) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));

    const string Base = """
        x-base: &base
          image: original
          env_file: service.env
          build:
            context: .
            args: { PASSWORD: "${FOREHOLD_TOKEN}" }
          ports: ["8000:80"]
          volumes: ["./data:/app"]
          networks: [private]
        services:
          web:
            <<: *base
            profiles: [debug]
        networks:
          private: {}
        """;
    const string Override = """
        services:
          web:
            image: "demo:${FOREHOLD_TAG}"
        """;

    public NativeComposeTests()
    {
        File.WriteAllText(PathOf("base file.yml"), Base);
        File.WriteAllText(PathOf("override.yml"), Override);
        File.WriteAllText(PathOf("one.env"), "# vars\n\nexport FOREHOLD_TOKEN='private value'\nFOREHOLD_TAG=old\n");
        File.WriteAllText(PathOf("two.env"), "export FOREHOLD_TAG=\"new\"\nOTHER=${FOREHOLD_TOKEN}\n");
        File.WriteAllText(PathOf("service.env"), "SECRET='some text'\n");
    }

    Binding Project(string provider) => new(PathOf(provider), "ssh://user@chosen", provider == "podman"
        ? "chosen/%2Fdata/True" : "engine", root, "sample", ["base file.yml", "override.yml"], Profiles: ["debug", "prod"])
        { EnvironmentFiles = ["one.env", "two.env"], Namespace = "work" };

    Binding WithTls(Binding b) => b with
    {
        Socket = "https://chosen:2376", TlsCaFile = PathOf("ca.pem"),
        TlsCertFile = PathOf("client cert.pem"), TlsKeyFile = PathOf("key.pem")
    };

    // Exercise actual processes and arguments, with no daemon or network.
    Binding Install(string provider, bool tls = false)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var b = Project(provider);
        if (tls)
        {
            b = WithTls(b);
            foreach (var file in new[] { b.TlsCaFile, b.TlsCertFile, b.TlsKeyFile }) File.WriteAllText(file, "fixture");
        }
        File.WriteAllText(b.Docker, """
            #!/bin/sh
            set -eu
            test "$DOCKER_HOST" = "$2"
            test "$CONTAINER_HOST" = "$DOCKER_HOST"
            test -z "${DOCKER_CONTEXT-}${CONTAINER_CONNECTION-}"
            printf '%s\n' "$*" >> log
            case "$1" in
              --address) test "$3 $4" = "--namespace work"; shift 4 ;;
              --host|--url) shift 2 ;;
              *) exit 2 ;;
            esac
            if test "$DOCKER_HOST" = tcp://chosen:2376; then
              test "$1" = --tlsverify
              test "$2" = --tlscacert && test "$3" = "$PWD/ca.pem" || exit 4
              test "$4" = --tlscert && test "$5" = "$PWD/client cert.pem" || exit 4
              test "$6" = --tlskey && test "$7" = "$PWD/key.pem" || exit 4
              shift 7
            fi
            case "$1" in
              info)
                if test "$3" = json; then
                  echo '{"host":{"hostname":"chosen","security":{"rootless":true}},"store":{"graphRoot":"/data"}}'
                else echo engine; fi ;;
              ps) printf '%064d' 1 ;;
              container)
                if test "$2" = inspect; then
                  printf '[{"Id":"%s","State":{"Status":"running"},"Config":{"Labels":{"com.docker.compose.project":"sample","com.docker.compose.service":"web"}}}]' "$3"
                else echo "$*" >> writes; fi ;;
              compose)
                case "$*" in
                  *"config --format json")
                    echo '{"name":"sample","services":{"web":{"image":"demo:new","build":{"context":"https://example.test/repo.git","args":{"PASSWORD":"literal"}}}}}' ;;
                  *"--dry-run"*) echo 'provider-specific preview' ;;
                  *"config --quiet") cat > draft ;;
                  *) echo "$*" >> writes ;;
                esac ;;
              *) exit 3 ;;
            esac
            """);
        File.SetUnixFileMode(b.Docker, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        return b with { ConfigSha256 = Digest(PathOf("base file.yml")) };
    }

    static DeploymentApproval Approval(Binding b) =>
        DeploymentApproval.ApproveLocal(b, DeploymentOrigin.Bound, Digest(b.Docker), "selected");

    [Theory]
    [InlineData("docker", "--host")]
    [InlineData("docker", "--host", true)]
    [InlineData("podman", "--url")]
    [InlineData("nerdctl", "--address")]
    public async Task ProviderUsesTheSameTargetAndOrderForEveryOperation(string provider, string flag, bool tls = false)
    {
        if (!OperatingSystem.IsLinux()) return;
        var b = Install(provider, tls);
        var session = new Projects(Guid.NewGuid(), default, true, socketCurrent: () => true);
        var snapshot = await session.ReadAsync(b, true);
        Assert.Equal(State.Ready, snapshot.State);
        Assert.Equal("web", Assert.Single(snapshot.Value!.Services));
        Assert.Equal(0, await b.CheckAsync("override.yml", Encoding.UTF8.GetBytes(Override)));
        Assert.Equal(Override, File.ReadAllText(PathOf("draft")));
        var preview = await session.PreviewDeploymentAsync(Approval(b), new(DeploymentOperation.Build, DeploymentScope.Project));
        Assert.Equal(State.Ready, preview.State);
        Assert.False(File.Exists(PathOf("writes")));
        Assert.Equal(provider, preview.Value!.Binding!.Provider);
        Assert.Equal(State.Ready, (await session.ConfirmDeploymentAsync(preview.Value.Ticket)).State);
        var action = await session.PreviewAsync(b, Operation.Restart, ["web"], true);
        Assert.Equal(State.Ready, (await session.ConfirmAsync(action.Value!.Ticket)).State);
        var writes = File.ReadAllLines(PathOf("writes"));
        Assert.EndsWith(" build", writes[0]);
        Assert.Equal($"container restart {1:x64}", writes[1]);
        var calls = File.ReadAllLines(PathOf("log"));
        Assert.Equal(b.Socket, preview.Value.Binding.Socket);
        Assert.All(calls, line => Assert.StartsWith(flag + " " + (tls ? "tcp://chosen:2376" : b.Socket) + " ", line));
        var compose = calls.Where(line => line.Contains(" compose ")).ToArray();
        Assert.NotEmpty(compose);
        Assert.All(compose, line =>
        {
            var last = line.EndsWith("--quiet") ? "-" : PathOf("override.yml");
            Assert.Contains($"--env-file {PathOf("one.env")} --env-file {PathOf("two.env")} " +
                $"--file {PathOf("base file.yml")} --file {last} --profile debug --profile prod", line);
        });
    }

    [Theory]
    [InlineData("one.env")]
    [InlineData("two.env")]
    [InlineData("override.yml")]
    [InlineData(".env")]
    public async Task ChangedOrderedOrImplicitInputsInvalidateBothTickets(string file)
    {
        if (!OperatingSystem.IsLinux()) return;
        var b = Install("docker");
        if (file == ".env") b = b with { EnvironmentFiles = [] };
        var session = new Projects(Guid.NewGuid(), default, true, socketCurrent: () => true);
        var plan = await session.PreviewDeploymentAsync(Approval(b), new(DeploymentOperation.Up, DeploymentScope.Project));
        var replicas = await session.PreviewAsync(b, Operation.Stop, ["web"], true);
        File.AppendAllText(PathOf(file), "\n# changed");
        Assert.Equal(State.Stale, (await session.ConfirmDeploymentAsync(plan.Value!.Ticket)).State);
        Assert.Equal(State.Stale, (await session.ConfirmAsync(replicas.Value!.Ticket)).State);
        Assert.False(File.Exists(PathOf("writes")));
    }

    [Theory]
    [InlineData("ca.pem")]
    [InlineData("client cert.pem")]
    [InlineData("key.pem")]
    public async Task TlsDriftRejectsBothTicketsBeforeAnyCliCall(string name)
    {
        if (!OperatingSystem.IsLinux()) return;
        var b = Install("docker", tls: true);
        var session = new Projects(Guid.NewGuid(), default, true, socketCurrent: () => true);
        var deployment = await session.PreviewDeploymentAsync(Approval(b), new(DeploymentOperation.Up, DeploymentScope.Project));
        var unbound = b with { Files = [], ConfigSha256 = null };
        var replicas = await session.PreviewAsync(unbound, Operation.Stop, ["web"], true);
        Assert.Equal(State.Ready, deployment.State);
        Assert.Equal(State.Ready, replicas.State);
        File.Delete(PathOf("log"));
        var path = PathOf(name);
        if (name == "ca.pem") File.WriteAllText(path, "changed");
        else if (name == "key.pem") File.Delete(path);
        else
        {
            File.Move(path, path + ".old");
            File.Copy(path + ".old", path);
        }
        Assert.Equal(State.Stale, (await session.ConfirmDeploymentAsync(deployment.Value!.Ticket)).State);
        Assert.Equal(State.Stale, (await session.ConfirmAsync(replicas.Value!.Ticket)).State);
        Assert.False(File.Exists(PathOf("log")));
    }

    [Fact]
    public async Task TlsRequiresRegularFilesEvenWithoutProjectFiles()
    {
        if (!OperatingSystem.IsLinux()) return;
        var b = Install("docker", tls: true);
        File.Delete(b.TlsKeyFile);
        var session = new Projects(Guid.NewGuid(), default, true);
        var unbound = b with { Files = [], ConfigSha256 = null };
        Assert.Equal(State.Unavailable, (await session.PreviewAsync(unbound, Operation.Stop, ["web"], true)).State);
        File.CreateSymbolicLink(b.TlsKeyFile, b.TlsCertFile);
        Assert.Equal(State.Invalid, (await session.ReadAsync(b, true)).State);
        await Assert.ThrowsAsync<InvalidDataException>(() => b.CheckAsync("override.yml", []));
        Assert.False(File.Exists(PathOf("log")));
    }

    [Fact]
    public void TlsSelectionMustBeCompleteAndSupported()
    {
        var b = WithTls(Project("docker"));
        foreach (var invalid in new[] { b with { TlsCaFile = "" }, b with { TlsCertFile = "" },
            b with { TlsKeyFile = "relative" }, b with { Socket = "tcp://chosen:2376" },
            Project("docker") with { Socket = b.Socket } })
            Assert.Throws<ArgumentException>(() => invalid.Resolve());
        foreach (var provider in new[] { "podman", "nerdctl" })
            Assert.Throws<PlatformNotSupportedException>(() => WithTls(Project(provider)).Resolve());
        Assert.Equal("tcp://[::1]:2376", (b with { Socket = "https://[::1]:2376" }).Resolve().Host[1]);
    }

    [Theory]
    [InlineData("ssh://-oProxyCommand=foo@host")]
    [InlineData("ssh://user@-host")]
    [InlineData("ssh://%2Duser@host")]
    [InlineData("ssh://user@host/run/-bad.sock")]
    [InlineData("ssh://user@host/run/%2dbad.sock")]
    [InlineData("ssh://user@host/run/../-bad")]
    [InlineData("ssh://user@host/run/bad socket")]
    [InlineData("ssh://user@host/invalid%")]
    [InlineData("ssh://user@host?x")]
    [InlineData("tcp://host:1234#x")]
    [InlineData("tcp://user:secret@host:1234")]
    [InlineData("tcp://-host:1234")]
    [InlineData("tcp://host:1234\n")]
    [InlineData("https://user@host:2376")]
    [InlineData("https://host:2376?")]
    [InlineData("https://host:2376#fragment")]
    [InlineData("https://host:2376/path")]
    [InlineData("https://-host:2376")]
    public void RejectUnsafeRemoteEndpoint(string endpoint)
    {
        var b = Project("docker");
        if (endpoint.StartsWith("https://")) b = WithTls(b);
        Assert.Throws<ArgumentException>(() => (b with { Socket = endpoint }).Resolve());
    }

    [Fact]
    public async Task ReorderedBindingSupersedesAnOtherwiseValidTicket()
    {
        if (!OperatingSystem.IsLinux()) return;
        var b = Install("podman");
        var session = new Projects(Guid.NewGuid(), default, true, socketCurrent: () => true);
        var request = new DeploymentRequest(DeploymentOperation.Pull, DeploymentScope.Project);
        var first = await session.PreviewDeploymentAsync(Approval(b), request);
        var reversed = b with
        {
            Files = [.. b.Files.Reverse()], ConfigSha256 = Digest(PathOf("override.yml")),
            EnvironmentFiles = [.. b.EnvironmentFiles.Reverse()], Profiles = ["prod"]
        };
        var second = await session.PreviewDeploymentAsync(Approval(reversed), request);
        Assert.Equal(State.Stale, (await session.ConfirmDeploymentAsync(first.Value!.Ticket)).State);
        Assert.False(File.Exists(PathOf("writes")));
        Assert.Equal(State.Ready, (await session.ConfirmDeploymentAsync(second.Value!.Ticket)).State);
        Assert.Contains($"--file {PathOf("override.yml")} --file {PathOf("base file.yml")} --profile prod pull",
            Assert.Single(File.ReadAllLines(PathOf("writes"))));
    }

    [Fact]
    public void ChildEnvironmentPreservesCredentialsWithoutChangingParent()
    {
        var b = Project("docker").Resolve();
        var previous = Environment.GetEnvironmentVariable("DOCKER_HOST");
        var child = Local.StartInfo(b.Docker, b.Directory, b.Host);
        foreach (var key in new[] { "PATH", "HOME", "USERPROFILE", "DOCKER_CONFIG", "XDG_RUNTIME_DIR",
            "REGISTRY_AUTH_FILE", "HTTPS_PROXY", "HTTP_PROXY", "NO_PROXY", "SSH_AUTH_SOCK" })
            Assert.Equal(Environment.GetEnvironmentVariable(key), child.Environment.TryGetValue(key, out var value) ? value : null);
        Assert.Equal(b.Socket, child.Environment["DOCKER_HOST"]);
        Assert.Equal(b.Socket, child.Environment["CONTAINER_HOST"]);
        Assert.Equal(previous, Environment.GetEnvironmentVariable("DOCKER_HOST"));
    }

    [Fact]
    public async Task RejectTraversalAndSymlinkedAncestorBeforeCli()
    {
        if (!OperatingSystem.IsLinux()) return;
        var b = Install("docker");
        Directory.CreateSymbolicLink(PathOf("link"), root);
        var session = new Projects(Guid.NewGuid(), default);
        foreach (var path in new[] { "../other", "link/override.yml" })
            Assert.Equal(State.Invalid, (await session.ReadAsync(b with { Files = [path] }, true)).State);
        Assert.False(File.Exists(PathOf("log")));
    }

    [Fact]
    public async Task InstalledDockerComposeResolvesOverridesWithoutADaemon()
    {
        if (Environment.GetEnvironmentVariable("FOREHOLD_TEST_DOCKER") is not string docker) return;
        var b = (Project("docker") with { Docker = docker, Socket = PathOf("unused.sock") }).Resolve();
        var output = await Local.Execute(b.Docker, root, b.Compose(["config", "--format", "json"]), null, default);
        Assert.True(output.ExitCode == 0, output.Error);
        using var doc = JsonDocument.Parse(output.Output);
        var web = doc.RootElement.GetProperty("services").GetProperty("web");
        Assert.Equal("demo:new", web.GetProperty("image").GetString());
        Assert.Equal("private value", web.GetProperty("build").GetProperty("args").GetProperty("PASSWORD").GetString());
        Assert.Equal("some text", web.GetProperty("environment").GetProperty("SECRET").GetString());
        Assert.Equal(0, await b.CheckAsync("override.yml", Encoding.UTF8.GetBytes(Override)));
    }

    public void Dispose() => Directory.Delete(root, true);
}
