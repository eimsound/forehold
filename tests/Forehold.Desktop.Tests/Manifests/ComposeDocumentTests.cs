using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Forehold.Connections;
using Forehold.Desktop.Manifests;
using Forehold.Projects;
using Xunit;

namespace Forehold.Desktop.Tests.Manifests;

[SupportedOSPlatform("linux")]
public sealed class ComposeDocumentTests : IDisposable
{
    sealed class LinuxFactAttribute : FactAttribute
    {
        public LinuxFactAttribute()
        {
            if (!OperatingSystem.IsLinux()) Skip = "Requires the Linux document adapter.";
        }
    }

    sealed class LinuxTheoryAttribute : TheoryAttribute
    {
        public LinuxTheoryAttribute()
        {
            if (!OperatingSystem.IsLinux()) Skip = "Requires the Linux document adapter.";
        }
    }

    readonly Session session = new();
    readonly DirectoryInfo root = Directory.CreateTempSubdirectory("forehold-");
    readonly Binding binding;
    readonly SessionLease lease;
    string FilePath => binding.Files[0];
    string Local(string name) => Path.Combine(binding.Directory, name);
    const string Original = "services:\n  web: {}\n";

    public ComposeDocumentTests()
    {
        string dir = root.CreateSubdirectory("本地 $name; space").FullName;
        binding = new(Path.Combine(root.FullName, "docker"), Path.Combine(root.FullName, "fake.sock"),
            "engine", dir, "site-1", [Path.Combine(dir, "selected file.yaml")], Path.Combine(dir, "test.env"), ["web", "dev"]);
        lease = session.Activate(Profile.ForTarget(new SocketTarget(SocketKind.Docker), binding.Socket),
            binding.Socket, "docker/engine", "fixture", readOnly: false);
        File.WriteAllText(FilePath, Original);
    }

    [LinuxTheory]
    [InlineData("alias", null, null, "ssh://alias")]
    [InlineData("::1", "dev", null, "ssh://dev@[::1]")]
    [InlineData("alias", null, 2222, "ssh://alias:2222")]
    public async Task DirectSshLease(string host, string? user, int? port, string endpoint)
    {
        var profile = Profile.ForTarget(new DockerSshTarget(host, user, port));
        var active = session.Activate(profile, endpoint, "Docker", "Docker");
        var doc = await ComposeDocument.OpenAsync(active, binding with { Socket = endpoint }, FilePath, true);
        Assert.Equal(Original, doc.Text);
    }

    public void Dispose()
    {
        session.Dispose();
        root.Delete(true);
    }

    Task<ComposeDocument> Open() => ComposeDocument.OpenAsync(lease, binding, FilePath, approved: true);

    void Fake(string script)
    {
        File.WriteAllText(binding.Docker, "#!/bin/sh\nset -eu\n" + script + "\n");
        File.SetUnixFileMode(binding.Docker, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.WriteAllText(binding.EnvironmentFile, "# explicit\nFOO=1.0/abc:-_\n");
    }

    [LinuxFact]
    public void SharedDocumentUsesTheSuppliedDesktopSnapshot()
    {
        Assert.Equal("Forehold.Compose", typeof(ComposeDocument).Assembly.GetName().Name);
        Assert.Null(typeof(Shell).Assembly.GetType(typeof(ComposeDocument).FullName!));
        var en = Messages.For(new("en-US"));
        var zh = Messages.For(new("zh-CN"));
        var empty = binding with { Profiles = [] };
        foreach (var words in new[] { en, zh, en })
        {
            var review = ComposeDocument.Review(lease, empty, FilePath, Shell.ReviewLabels(words));
            Assert.Equal($"""
                {words.LocalDockerCompose} · {binding.Project}
                {words.File}  "{FilePath}"
                {words.Directory}  "{binding.Directory}"
                {words.EnvironmentFile}  "{binding.EnvironmentFile}"
                {words.Profiles}  {words.NoProfiles}
                Docker  "{binding.Docker}"
                {words.Socket}  "{binding.Socket}"
                {words.EngineID}  {binding.EngineId}
                {words.Connection}  {lease.ProfileId} · {lease.Generation}
                {words.SaveScope}
                {words.TestInput}
                {words.ComposeTrustWarning}
                """, review);
        }
    }

    [LinuxFact]
    public async Task RequiresApprovalSelectionAndMatchingLeaseBeforeIo()
    {
        File.Delete(FilePath);
        var review = ComposeDocument.Review(lease, binding, FilePath, Shell.ReviewLabels(UiText.Words));
        foreach (string field in new[] { binding.Docker, binding.Socket, binding.Project, binding.Directory,
            FilePath, binding.EngineId, binding.EnvironmentFile, "web, dev", UiText.Words.ComposeTrustWarning })
            Assert.Contains(field, review);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            ComposeDocument.OpenAsync(lease, binding, FilePath, approved: false));
        await Assert.ThrowsAsync<ArgumentException>(() => ComposeDocument.OpenAsync(lease, binding, Local("other.yaml"), true));
        foreach (var b in new[]
        {
            binding with { Files = [FilePath, FilePath] }, binding with { Files = [Local("../other.yml")] },
            binding with { Files = [binding.EnvironmentFile] }, binding with { Docker = "docker" },
            binding with { Project = "--bad" }, binding with { Profiles = ["--bad"] },
            binding with { EnvironmentFile = "../env" }
        })
            await Assert.ThrowsAsync<ArgumentException>(() => ComposeDocument.OpenAsync(lease, b, b.Files[0], true));
        foreach (var b in new[] { binding with { Socket = "/elsewhere" }, binding with { EngineId = "other" } })
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => ComposeDocument.OpenAsync(lease, b, FilePath, true));
        var podman = session.Activate(Profile.ForTarget(new SocketTarget(SocketKind.Podman), binding.Socket),
            binding.Socket, lease.Identity, "fixture");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => ComposeDocument.OpenAsync(podman, binding, FilePath, true));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(Open);
    }

    [LinuxTheory]
    [InlineData(EngineSource.LocalDocker, "unix:///run/docker.sock", "/run/docker.sock", "docker")]
    [InlineData(EngineSource.LocalPodman, "unix:///run/podman.sock", "/run/podman.sock", "podman")]
    [InlineData(EngineSource.DockerContext, "ssh://dev@host", "ssh://dev@host", "docker")]
    [InlineData(EngineSource.PodmanConnection, "ssh://dev@host:2200/run/podman.sock", "ssh://dev@host:2200/run/podman.sock", "podman")]
    [InlineData(EngineSource.DockerContext, "npipe:////./pipe/docker_engine", "npipe:////./pipe/docker_engine", "docker")]
    public async Task DiscoveredLeaseRequiresResolvedEndpoint(EngineSource source, string reference,
        string endpoint, string provider)
    {
        var profile = Profile.ForTarget(new DiscoveredTarget(source, "test", reference,
            EngineProvider.Unknown, EnginePrivilege.Unknown));
        Assert.Empty(profile.LocalPath);
        var b = binding with { Docker = Path.Combine(root.FullName, provider), Socket = endpoint };
        var active = session.Activate(profile, endpoint, provider + "/engine", "fixture");
        Assert.Equal(Original, (await ComposeDocument.OpenAsync(active, b, FilePath, true)).Text);
        var other = endpoint + "1";
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            ComposeDocument.OpenAsync(active, b with { Socket = other }, FilePath, true));
        var wrong = session.Activate(profile, other, provider + "/engine", "fixture");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            ComposeDocument.OpenAsync(wrong, b with { Socket = other }, FilePath, true));
    }

    [LinuxTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MutualTlsRequiresExactOriginAndFilesBeforeConfig(bool discovered)
    {
        var tls = new TlsTarget("https://chosen:2376", Local("ca.pem"), Local("cert.pem"), Local("key.pem"))
            { Kind = SocketKind.Docker };
        ProfileTarget target = discovered
            ? new DiscoveredTarget(EngineSource.DockerContext, "context", "tcp://chosen:2376",
                EngineProvider.Unknown, EnginePrivilege.Unknown, Tls: tls)
            : tls;
        var profile = Profile.ForTarget(target);
        var active = session.Activate(profile, tls.Origin, lease.Identity, "fixture");
        var b = binding with
        {
            Socket = tls.Origin, TlsCaFile = tls.CaFile, TlsCertFile = tls.CertificateFile, TlsKeyFile = tls.KeyFile
        };
        var other = b with { Socket = "https://other:2376" };
        foreach (var mismatch in new[] { other, b with { TlsCaFile = tls.KeyFile },
            b with { TlsCertFile = tls.CaFile }, b with { TlsKeyFile = tls.CertificateFile } })
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                ComposeDocument.OpenAsync(active, mismatch, FilePath, true));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            ComposeDocument.OpenAsync(active, b with { TlsKeyFile = "" }, FilePath, true));
        Assert.Contains(tls.Origin, ComposeDocument.Review(active, b, FilePath, Shell.ReviewLabels(UiText.Words)));
        Fake("printf '%s\\n' \"$@\" > args\ncat > stdin");
        foreach (var file in new[] { tls.CaFile, tls.CertificateFile, tls.KeyFile }) File.WriteAllText(file, "fixture");
        var doc = await ComposeDocument.OpenAsync(active, b, FilePath, true);
        Assert.Equal(0, await doc.TestAsync(Original, true));
        Assert.Equal(["--host", "tcp://chosen:2376", "--tlsverify", "--tlscacert", tls.CaFile,
            "--tlscert", tls.CertificateFile, "--tlskey", tls.KeyFile, "compose"], File.ReadAllLines(Local("args"))[..10]);
        Assert.Equal(Original, File.ReadAllText(Local("stdin")));
        var wrong = session.Activate(profile, other.Socket, lease.Identity, "fixture");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            ComposeDocument.OpenAsync(wrong, other, FilePath, true));
    }

    [LinuxFact]
    public async Task BoundedStrictUtf8OnReadSaveAndTest()
    {
        foreach (byte[] bytes in new byte[][] { [0xff, 0xfe, 0, 0], [0xc0, 0x80], [65, 0], new byte[ComposeDocument.MaxBytes + 1] })
        {
            File.WriteAllBytes(FilePath, bytes);
            await Assert.ThrowsAsync<InvalidDataException>(Open);
        }
        string limit = new('a', ComposeDocument.MaxBytes);
        File.WriteAllText(FilePath, limit);
        var doc = await Open();
        Assert.Equal(limit, doc.Text);
        foreach (var edit in new[] { limit + "a", limit[..^1] + "好", "\ud800", "a\0b" })
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => doc.TestAsync(edit, true));
            await Assert.ThrowsAsync<InvalidDataException>(() => doc.SaveAsync(edit));
        }
        Assert.Equal(limit, File.ReadAllText(FilePath));
    }

    [LinuxTheory]
    [InlineData("\r\n", true)]
    [InlineData("\n", false)]
    [InlineData("\r", false)]
    public async Task DirectSavePreservesEncodingModeAndLineEndings(string newline, bool bom)
    {
        File.WriteAllText(FilePath, Original.Replace("\n", newline), new UTF8Encoding(bom));
        const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead;
        File.SetUnixFileMode(FilePath, mode);
        var doc = await Open();
        Assert.Same(lease, doc.Lease);
        Assert.Equal(binding, doc.Binding);
        Assert.Equal(Original, doc.Text);
        Assert.Same(doc, await doc.SaveAsync(doc.Text));
        string edit = Original + "# 你好\u2028👋\n";
        var next = await doc.SaveAsync(edit);
        Assert.Equal(edit, next.Text);
        byte[] expected = [.. new UTF8Encoding(bom).GetPreamble(), .. Encoding.UTF8.GetBytes(edit.Replace("\n", newline))];
        Assert.Equal(expected, File.ReadAllBytes(FilePath));
        Assert.Equal(mode, File.GetUnixFileMode(FilePath));
        await Assert.ThrowsAsync<ManifestConflictException>(() => doc.SaveAsync("stale"));
        await next.SaveAsync("unfinished: [");
        Assert.Equal("unfinished: [", File.ReadAllText(FilePath));
        Assert.Single(Directory.GetFiles(binding.Directory));
    }

    [LinuxFact]
    public async Task MixedTerminatorsAndFinalNewlineFollowEditor()
    {
        File.WriteAllText(FilePath, "a\r\nb\nc\rd");
        var doc = await Open();
        Assert.Equal("a\nb\nc\nd", doc.Text);
        await doc.SaveAsync("a\nb\nC\nd\n");
        Assert.Equal("a\r\nb\nC\rd\r\n", File.ReadAllText(FilePath));
    }

    [LinuxFact]
    public async Task TwoEditorsHaveOnlyOneWinner()
    {
        var first = await Open();
        var second = await Open();
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.SaveAsync("cancelled", stop.Token));
        var a = first.SaveAsync("a");
        var b = second.SaveAsync("b");
        await Assert.ThrowsAsync<ManifestConflictException>(() => Task.WhenAll(a, b));
        var saved = Assert.Single(new[] { a, b }, task => task.IsCompletedSuccessfully);
        Assert.Equal((await saved).Text, File.ReadAllText(FilePath));
        Assert.Single(Directory.GetFiles(binding.Directory));
    }

    [LinuxFact]
    public async Task RejectsReplacementsChangesAndUnsafeMetadata()
    {
        var doc = await Open();
        string old = Local("old");
        File.Move(FilePath, old);
        File.Copy(old, FilePath);
        await Assert.ThrowsAsync<ManifestConflictException>(() => doc.SaveAsync("x"));
        doc = await Open();
        var modified = File.GetLastWriteTimeUtc(FilePath);
        File.WriteAllText(FilePath, Original.Replace("web", "api"));
        File.SetLastWriteTimeUtc(FilePath, modified);
        await Assert.ThrowsAsync<ManifestConflictException>(() => doc.SaveAsync("x"));
        doc = await Open();
        File.SetUnixFileMode(FilePath, UnixFileMode.UserRead);
        await Assert.ThrowsAsync<ManifestConflictException>(() => doc.SaveAsync("x"));
        doc = await Open();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => doc.SaveAsync("x"));
        File.SetUnixFileMode(FilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        Assert.Equal(0, setxattr(FilePath, "user.note", "x", 1, 0));
        doc = await Open();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => doc.SaveAsync("x"));
        Assert.Equal(Original.Replace("web", "api"), File.ReadAllText(FilePath));
        Assert.Empty(Directory.GetFiles(binding.Directory, "*.tmp"));
    }

    [LinuxTheory]
    [InlineData(UnixFileMode.SetUser)]
    [InlineData(UnixFileMode.SetGroup)]
    [InlineData(UnixFileMode.StickyBit)]
    public async Task SaveRefusesSpecialBits(UnixFileMode special)
    {
        File.SetUnixFileMode(FilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite | special);
        var doc = await Open();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => doc.SaveAsync("changed"));
        Assert.Equal(Original, File.ReadAllText(FilePath));
    }

    [DllImport("libc")] static extern int setxattr(string path, string name, string value, nuint size, int flags);
    [DllImport("libc")] static extern int mkfifo(string path, uint mode);

    [LinuxFact]
    public async Task RefusesLinkFifoAndLinkedAncestors()
    {
        var doc = await Open();
        string target = Local("target");
        File.Move(FilePath, target);
        File.CreateSymbolicLink(FilePath, target);
        await Assert.ThrowsAsync<InvalidDataException>(Open);
        await Assert.ThrowsAsync<ManifestConflictException>(() => doc.SaveAsync("x"));
        Assert.Equal(Original, File.ReadAllText(target));
        File.Delete(FilePath);
        File.CreateHardLink(FilePath, target);
        await Assert.ThrowsAsync<InvalidDataException>(Open);
        File.Delete(FilePath);
        Assert.Equal(0, mkfifo(FilePath, 0x180));
        await Assert.ThrowsAsync<InvalidDataException>(Open);
        File.Delete(FilePath);
        File.Move(target, FilePath);
        doc = await Open();
        string moved = Path.Combine(root.FullName, "moved");
        Directory.Move(binding.Directory, moved);
        Directory.CreateSymbolicLink(binding.Directory, moved);
        await Assert.ThrowsAsync<IOException>(Open);
        await Assert.ThrowsAsync<ManifestConflictException>(() => doc.SaveAsync("x"));
        Assert.Equal(Original, File.ReadAllText(FilePath));
    }

    [LinuxFact]
    public async Task ExpiryPreventsWritesButActiveLeaseAllowsSave()
    {
        var doc = await Open();
        var read = session.Activate(lease.Profile, lease.Endpoint, lease.Identity, lease.Fingerprint);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => doc.TestAsync("draft", true));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => doc.SaveAsync("draft"));
        doc = await ComposeDocument.OpenAsync(read, binding, FilePath, true);
        await doc.SaveAsync("draft");
        Assert.Equal("draft", File.ReadAllText(FilePath));
    }

    [LinuxFact]
    public async Task ConfigUsesOnlyApprovedArgumentsEnvironmentAndEditedStdin()
    {
        Fake("""
            printf '%s\n' "$@" > args
            /usr/bin/env > environment
            /bin/cat > stdin
            /usr/bin/head -c 200000 /dev/zero
            /usr/bin/head -c 200000 /dev/zero >&2
            exit 17
            """);
        var doc = await Open();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => doc.TestAsync("x", false));
        Assert.False(File.Exists(Local("args")));
        string edit = Original + "# 🚢" + new string('b', 180000);
        Assert.Equal(17, await doc.TestAsync(edit, true));
        Assert.Equal(edit, File.ReadAllText(Local("stdin")));
        Assert.Equal(new[] { "--host", "unix://" + binding.Socket, "compose", "--project-name", binding.Project,
            "--project-directory", binding.Directory, "--env-file", binding.EnvironmentFile, "--file", "-",
            "--profile", "web", "--profile", "dev", "config", "--quiet" }, File.ReadAllLines(Local("args")));
        var environment = File.ReadAllLines(Local("environment"));
        Assert.Contains("PATH=" + Environment.GetEnvironmentVariable("PATH"), environment);
        Assert.Contains("HOME=" + Environment.GetEnvironmentVariable("HOME"), environment);
        Assert.Contains("DOCKER_HOST=unix://" + binding.Socket, environment);
        Assert.DoesNotContain(environment, line => line.StartsWith("DOCKER_CONTEXT="));
        Assert.Equal(Original, File.ReadAllText(FilePath));
        Fake("exit 0");
        Assert.Equal(0, await doc.TestAsync(edit, true));
    }

    [LinuxFact]
    public async Task DelegatesEnvironmentAndRejectsMissingOrLinkedToolsAndStaleFiles()
    {
        var doc = await Open();
        await Assert.ThrowsAnyAsync<IOException>(() => doc.TestAsync(Original, true));
        Fake("touch ran");
        foreach (string env in new[] { "Docker_HOST=tcp://local", "COMPOSE_FILE=file", "# comment\rCOMPOSE_FILE=other", "KEY=${AMB}" })
        {
            File.WriteAllText(binding.EnvironmentFile, env);
            Assert.Equal(0, await doc.TestAsync(Original, true));
        }
        File.WriteAllText(binding.EnvironmentFile, "");
        File.Delete(Local("ran"));
        File.Move(binding.Docker, Local("tool"));
        File.CreateSymbolicLink(binding.Docker, Local("tool"));
        await Assert.ThrowsAsync<InvalidDataException>(() => doc.TestAsync(Original, true));
        File.WriteAllText(FilePath, "changed");
        await Assert.ThrowsAsync<ManifestConflictException>(() => doc.TestAsync(Original, true));
        Assert.False(File.Exists(Local("ran")));
    }

    [LinuxTheory]
    [InlineData("docker", SocketKind.Docker)]
    [InlineData("podman", SocketKind.Podman)]
    [InlineData("nerdctl", SocketKind.Containerd)]
    public async Task OrderedOverridesUseSelectedDraftAndDetectSiblingDrift(string provider, SocketKind kind)
    {
        var b = binding with
        {
            Files = [FilePath, "override.yml", "last.yml"], EnvironmentFile = "",
            Docker = Path.Combine(root.FullName, provider), Namespace = "dev"
        };
        var active = session.Activate(Profile.ForTarget(new SocketTarget(kind), b.Socket), b.Socket,
            provider + "/engine", "fixture");
        File.WriteAllText(Local("override.yml"), "services: {}\r\n", new UTF8Encoding(true));
        File.WriteAllText(Local("last.yml"), Original);
        File.WriteAllText(b.Docker, "#!/bin/sh\ncat > stdin\nprintf '%s\\n' \"$@\" > args\n");
        File.SetUnixFileMode(b.Docker, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var doc = await ComposeDocument.OpenAsync(active, b, "override.yml", true);
        const string text = """
            x-default: &base
              build: {context: ., args: {TOKEN: "${PASSWORD}"}}
              env_file: .env
              volumes: ["./src:/app"]
            services:
              web:
                <<: *base
                ports: ["8080:80"]
            """ + "\n";
        ComposeDocument.ValidateYaml(text);
        Assert.Throws<InvalidDataException>(() => ComposeDocument.ValidateYaml("services: ["));
        Assert.Throws<InvalidDataException>(() => ComposeDocument.ValidateYaml("- one"));
        Assert.Equal(0, await doc.TestAsync(text, true));
        var args = File.ReadAllLines(Local("args"));
        var first = Array.IndexOf(args, "--file");
        Assert.Equal(["--file", FilePath, "--file", "-", "--file", Local("last.yml"),
            "--profile", "web", "--profile", "dev", "config", "--quiet"], args[first..]);
        Assert.DoesNotContain("--env-file", args);
        Assert.Equal("unix://" + b.Socket, args[1]);
        var next = await doc.SaveAsync(text);
        Assert.Equal(Local("override.yml"), next.FilePath);
        Assert.Equal(File.ReadAllBytes(Local("stdin")), File.ReadAllBytes(next.FilePath));
        Assert.Equal(text.Replace("\n", "\r\n"), File.ReadAllText(next.FilePath));
        Assert.Equal(Original, File.ReadAllText(FilePath));
        File.AppendAllText(Local("last.yml"), "# drift");
        await Assert.ThrowsAsync<ManifestConflictException>(() => next.SaveAsync("other"));
        await Assert.ThrowsAsync<ManifestConflictException>(() => next.TestAsync(text, true));
    }

    [LinuxTheory]
    [InlineData("timeout")]
    [InlineData("cancel")]
    [InlineData("expire")]
    public async Task InterruptedCheckReapsProcess(string mode)
    {
        Fake("echo $$ > pid\nexec /bin/sleep 30");
        var doc = await Open();
        using var stop = new CancellationTokenSource();
        var operation = doc.TestAsync(Original, true, stop.Token, TimeSpan.FromSeconds(mode == "timeout" ? 1 : 10));
        for (int i = 0; i < 300 && !operation.IsCompleted && !File.Exists(Local("pid")); i++)
            await Task.Delay(10);
        if (mode == "expire") session.Invalidate(lease);
        if (mode == "cancel") stop.Cancel();
        if (mode == "timeout") await Assert.ThrowsAsync<TimeoutException>(() => operation);
        else await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
        int pid = int.Parse(File.ReadAllText(Local("pid")));
        Assert.False(Directory.Exists($"/proc/{pid}"));
        Assert.Equal(Original, File.ReadAllText(FilePath));
    }
}
