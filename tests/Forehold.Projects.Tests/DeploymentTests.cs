using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Xunit;
using static Forehold.Projects.DeploymentOperation;
using static Forehold.Projects.DeploymentScope;

namespace Forehold.Projects.Tests;

public sealed class DeploymentTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory().FullName;
    readonly Socket socket = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
    readonly Clock clock = new();
    readonly Binding binding;
    readonly Projects session;
    bool current = true;
    string PathOf(string file) => Path.Combine(root, file);
    void Write(string file, string text = "") => File.WriteAllText(PathOf(file), text);
    string[] Writes => File.Exists(PathOf("writes")) ? File.ReadAllLines(PathOf("writes")) : [];
    static string Digest(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    sealed class Clock : TimeProvider
    {
        public long Ticks;
        public override long GetTimestamp() => Ticks;
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    struct Stat
    {
        [FieldOffset(32)] public ulong Inode;
        [FieldOffset(136)] public uint Major;
        [FieldOffset(140)] public uint Minor;
    }

    [DllImport("libc")]
    static extern int statx(int fd, string path, int flags, uint mask, out Stat stat);

    DeploymentApproval Approve(DeploymentOrigin origin = DeploymentOrigin.Bound, bool builds = true, string project = "sample")
    {
        Assert.Equal(0, statx(-100, binding.Socket, 0, 0x101, out var s));
        return DeploymentApproval.ApproveLocal(binding with { Project = project, ConfigSha256 = Digest(binding.Files[0]) },
            origin, Digest(binding.Docker), $"unix/{s.Major}/{s.Minor}/{s.Inode}", builds);
    }

    public DeploymentTests()
    {
        binding = new(PathOf("docker"), PathOf("socket"), "engine", root, "sample",
            [PathOf("approved file.yaml")], PathOf("empty"), []);
        session = new(Guid.NewGuid(), default, true, clock: clock, socketCurrent: () => current);
        if (!OperatingSystem.IsLinux()) return;
        socket.Bind(new UnixDomainSocketEndPoint(binding.Socket));
        Write("empty");
        Write("engine", "engine");
        Write("id", new string('a', 64));
        Directory.CreateDirectory(PathOf("app"));
        Write("app/Dockerfile", "FROM scratch");
        Write("approved file.yaml", """
            services:
              web:
                image: example/web
                build: ./app
              db:
                image: example/db
            """);
        Write("docker", """
            #!/bin/sh
            set -eu
            test "$1" = --host
            test -S "${2#unix://}"
            test "$DOCKER_HOST" = "$2"
            test "$CONTAINER_HOST" = "$2"
            test -z "${DOCKER_CONTEXT-}${COMPOSE_FILE-}"
            shift 2
            echo "$*" >> calls
            case "$1" in
              info) cat engine;;
              ps) cat id;;
              container)
                test "$2" = inspect
                service=web
                if test -f conflict; then service=rogue; fi
                printf '['
                for id in "$3" "${4-}"; do
                  if test -z "$id"; then break; fi
                  if test "$id" != "$3"; then printf ','; service=db; fi
                  printf '{"Id":"%s","Name":"/sample-%s-1","State":{"Status":"running"},"Config":{"Labels":{"com.docker.compose.project":"sample","com.docker.compose.service":"%s","com.docker.compose.container-number":"1","com.docker.compose.oneoff":"False","com.docker.compose.project.config_files":"%s/approved file.yaml","com.docker.compose.project.working_dir":"%s"}}}' "$id" "$service" "$service" "$PWD" "$PWD"
                done
                printf ']';;
              compose)
                shift
                if test "$1" = version; then cat version 2>/dev/null || echo 2.40.0; exit; fi
                test "$1 $2 $3 $4" = "--ansi never --progress plain"
                shift 4
                test "$1 $3" = "--project-name --project-directory"
                test "$2" = sample || test "$2" = demo
                test "$4" = "$PWD"
                test "$5" = --env-file && test "$6" = "$PWD/empty"
                test "$7" = --file && test "$8" = "$PWD/approved file.yaml"
                shift 8
                case "$1" in
                  config)
                    if test -f config; then cat config; exit; fi
                    printf '{"name":"sample","services":{"web":{"image":"example/web","build":{"context":"%s/app","dockerfile":"Dockerfile"}},"db":{"image":"example/db"}}}' "$PWD";;
                  --dry-run)
                    if test -f dry; then cat dry >&2; exit; fi
                    case "$2" in
                      pull) echo 'DRY-RUN MODE - Image web Pulled' >&2
                        if test "$#" = 2; then echo 'DRY-RUN MODE - Image db Pulled' >&2; fi;;
                      build) echo 'DRY-RUN MODE - Image sample-web Built' >&2;;
                      up) case "$*" in
                          *--force-recreate*) echo 'DRY-RUN MODE - Container sample-web-1 Recreated' >&2;;
                        esac
                        echo 'DRY-RUN MODE - Container sample-web-1 Started' >&2
                        case "$*" in
                          *--no-deps*) ;;
                          *) echo 'DRY-RUN MODE - Container sample-db-1 Started' >&2;;
                        esac;;
                      down) echo 'DRY-RUN MODE - Container sample-web-1 Removed' >&2;;
                    esac;;
                  *)
                    echo "$*" >> writes
                    if test -f result; then cat result >&2; exit; fi
                    if test -f oversized; then head -c 4200000 /dev/zero; exit; fi
                    if test -f silent; then exit 0; fi
                    if test -f hang; then exec sleep 30; fi
                    if test -f fail; then echo 'private-token' >&2; exit 2; fi
                    if test -f ambiguous; then echo 'error: private-token' >&2; exit; fi
                    case "$1" in
                      down) : > id;;
                      up) printf '%064d' 1 > id
                        if test -f both; then printf '\n%064d' 2 >> id; fi;;
                      pull) echo 'Image web Pulled' >&2
                        if test "$#" = 1; then echo 'Image db Pulled' >&2; fi;;
                      build) echo 'Image sample-web Built' >&2;;
                    esac;;
                esac;;
              *) exit 3;;
            esac
            """);
        File.SetUnixFileMode(binding.Docker, UnixFileMode.UserRead | UnixFileMode.UserExecute);
    }

    public void Dispose()
    {
        socket.Dispose();
        Directory.Delete(root, true);
    }

    static readonly DeploymentRequest Launch = new(Up, Service, "web");

    [Theory]
    [InlineData(Pull, Service, "pull web")]
    [InlineData(Pull, Project, "pull")]
    [InlineData(Build, Service, "build web")]
    [InlineData(Build, Project, "build")]
    [InlineData(Up, Service, "up -d --no-deps web")]
    [InlineData(Up, Project, "up -d")]
    [InlineData(ForceRecreate, Service, "up -d --force-recreate --no-deps web")]
    [InlineData(ForceRecreate, Project, "up -d --force-recreate")]
    [InlineData(Down, Project, "down")]
    public async Task ExactCommandAndScope(DeploymentOperation operation, DeploymentScope scope, string command)
    {
        if (!OperatingSystem.IsLinux()) return;
        var result = await session.PreviewDeploymentAsync(Approve(), new(operation, scope, scope == Project ? null : "web"));
        Assert.Equal(State.Ready, result.State);
        var preview = result.Value!;
        Assert.Equal("sample", preview.Project);
        Assert.Equal(["db", "web"], preview.ProjectServices.ToArray());
        Assert.Equal(scope == Project && operation != Build ? ["db", "web"] : ["web"], preview.TargetServices.ToArray());
        Assert.Equal("sample-web-1", Assert.Single(preview.ProjectMembers).Name);
        Assert.NotEmpty(preview.Warnings);
        Assert.NotEmpty(preview.Changes);
        Assert.Empty(Writes);
        var outcome = await session.ConfirmDeploymentAsync(preview.Ticket);
        // The fake only starts web. A project launch cannot claim that db started.
        Assert.Equal(scope == Project && operation is Up or ForceRecreate ? State.Unknown : State.Ready, outcome.State);
        Assert.Equal(0, outcome.Value!.ExitCode);
        Assert.Equal(State.Stale, (await session.ConfirmDeploymentAsync(preview.Ticket)).State);
        Assert.Equal(command, Assert.Single(Writes));
        Assert.Equal(2, File.ReadLines(PathOf("calls")).Count(l => l.EndsWith("--dry-run " + command)));
    }

    [Fact]
    public async Task ExplicitImportAndEmptyMembership()
    {
        if (!OperatingSystem.IsLinux()) return;
        var import = Approve(DeploymentOrigin.Import);
        Assert.Equal(State.Stale, (await session.PreviewDeploymentAsync(import, Launch)).State);
        Write("id");
        Assert.Equal(State.Stale, (await session.PreviewDeploymentAsync(Approve(), Launch)).State);
        Assert.Equal(State.Unsupported, (await session.PreviewDeploymentAsync(import, new(Down, Project))).State);
        var plan = (await session.PreviewDeploymentAsync(import, Launch)).Value!;
        Assert.Empty(plan.ProjectMembers);
        var result = await session.ConfirmDeploymentAsync(plan.Ticket);
        Assert.Equal(State.Ready, result.State);
        Assert.Equal("sample-web-1", Assert.Single(result.Value!.Observed).Name);
        Assert.Single(Writes);
    }

    [Fact]
    public async Task LaunchEntireNewProject()
    {
        if (!OperatingSystem.IsLinux()) return;
        Write("id");
        Write("both");
        var result = await session.PreviewDeploymentAsync(Approve(DeploymentOrigin.Import), new(Up, Project));
        var plan = result.Value!;
        Assert.Empty(plan.ProjectMembers);
        Assert.Equal(2, plan.Changes.Length);
        var after = await session.ConfirmDeploymentAsync(plan.Ticket);
        Assert.Equal(State.Ready, after.State);
        Assert.Equal(["sample-web-1", "sample-db-1"], after.Value!.Observed.Select(m => m.Name));
        Assert.Equal("up -d", Assert.Single(Writes));
    }

    [Fact]
    public async Task IndependentPinsBeforeCli()
    {
        if (!OperatingSystem.IsLinux()) return;
        var approval = Approve();
        Assert.True(approval.Matches(binding.Socket, "docker/engine", approval.SocketFingerprint));
        Assert.False(approval.Matches(binding.Socket, "docker/other", approval.SocketFingerprint));
        Assert.Throws<ArgumentException>(() => DeploymentApproval.ApproveLocal(binding,
            DeploymentOrigin.Bound, Digest(binding.Docker), approval.SocketFingerprint));
        File.AppendAllText(binding.Files[0], "\n# changed before preview");
        Assert.Equal(State.Stale, (await session.PreviewDeploymentAsync(approval, Launch)).State);
        var changed = Approve();
        File.Delete(binding.Socket);
        using var replacement = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        replacement.Bind(new UnixDomainSocketEndPoint(binding.Socket));
        Assert.Equal(State.Stale, (await session.PreviewDeploymentAsync(changed, Launch)).State);
        Assert.False(File.Exists(PathOf("calls")));
    }

    [Theory]
    [InlineData("file")]
    [InlineData("env")]
    [InlineData("socket")]
    [InlineData("pin")]
    [InlineData("engine")]
    [InlineData("id")]
    [InlineData("owner")]
    [InlineData("cli")]
    [InlineData("build")]
    [InlineData("time")]
    [InlineData("config")]
    [InlineData("discard")]
    public async Task Stale(string change)
    {
        if (!OperatingSystem.IsLinux()) return;
        var ticket = (await session.PreviewDeploymentAsync(Approve(), Launch)).Value!.Ticket;
        switch (change)
        {
            case "file": File.AppendAllText(binding.Files[0], "\n# changed"); break;
            case "env": Write("empty", "DOCKER_HOST=tcp://other"); break;
            case "socket": File.Delete(binding.Socket); Write("socket"); break;
            case "pin": current = false; break;
            case "engine": Write("engine", "replacement"); break;
            case "id": Write("id", new string('b', 64)); break;
            case "owner": Write("conflict"); break;
            case "cli": File.Move(binding.Docker, PathOf("old")); Write("docker", "changed"); break;
            case "build": Write("app/Dockerfile", "FROM other"); break;
            case "time": clock.Ticks += clock.TimestampFrequency * 60; break;
            case "config": Write("config", """{"name":"sample","services":{"web":{"image":"different"}}}"""); break;
            case "discard": session.DiscardDeployment(ticket); break;
        }
        Assert.Equal(State.Stale, (await session.ConfirmDeploymentAsync(ticket)).State);
        Assert.Equal(State.Stale, (await session.ConfirmDeploymentAsync(ticket)).State);
        Assert.Empty(Writes);
    }

    [Fact]
    public async Task NoImplicitCallsOrGrantExpansion()
    {
        if (!OperatingSystem.IsLinux()) return;
        Assert.Equal(["Start", "Stop", "Restart"], Enum.GetNames<Operation>());
        var approval = Approve();
        Assert.Equal(State.ReadOnly, (await new Projects(Guid.NewGuid(), default).PreviewDeploymentAsync(approval, Launch)).State);

        foreach (var request in new DeploymentRequest[] { new(Down, Service, "web"), new(Pull, Project, "web"),
            new(Build, Service, "--help"), new((DeploymentOperation)99, Project), new(Up, Service, "missing") })
            Assert.Equal(State.Invalid, (await session.PreviewDeploymentAsync(approval, request)).State);
        Assert.Empty(Writes);
    }

    [Theory]
    [InlineData("include: https://invalid")]
    [InlineData("services: {web: {build: https://invalid}}")]
    [InlineData("services: {web: {image: test, secrets: [key]}}")]
    [InlineData("services: {web: {image: test, env_file: private}}")]
    [InlineData("services: {web: {image: '$TOKEN'}}")]
    [InlineData("services: {web: {image: test, volumes: ['./data:/data']}}")]
    public async Task ProviderOwnsExpansion(string text)
    {
        if (!OperatingSystem.IsLinux()) return;
        Write("approved file.yaml", text);
        Assert.Equal(State.Ready, (await session.PreviewDeploymentAsync(Approve(builds: false), Launch)).State);
        Assert.Contains(File.ReadLines(PathOf("calls")), x => x.EndsWith("config --format json"));
        Assert.Empty(Writes);
    }

    [Theory]
    [InlineData("")]
    [InlineData("DRY-RUN MODE - Container sample-db-1 Started")]
    [InlineData("DRY-RUN MODE - Network sample_default Created")]
    [InlineData("DRY-RUN MODE - Volume sample_data Removed")]
    [InlineData("warning: private-token")]
    public async Task NativeDryRunIsReportedWithoutParsingProgress(string output)
    {
        if (!OperatingSystem.IsLinux()) return;
        Write("dry", output);
        var result = await session.PreviewDeploymentAsync(Approve(), Launch);
        Assert.Equal(State.Ready, result.State);
        Assert.Contains(output.Length == 0 ? "up -d --no-deps web" : output, result.Value!.Changes);
        Assert.Empty(Writes);
    }

    [Theory]
    [InlineData("fail")]
    [InlineData("ambiguous")]
    [InlineData("oversized")]
    public async Task UnknownDoesNotLeakOrRetry(string problem)
    {
        if (!OperatingSystem.IsLinux()) return;
        var ticket = (await session.PreviewDeploymentAsync(Approve(), Launch)).Value!.Ticket;
        Write(problem);
        var result = await session.ConfirmDeploymentAsync(ticket);
        Assert.Equal(State.Unknown, result.State);
        Assert.DoesNotContain("private-token", result.ToString());
        Assert.Equal(State.Stale, (await session.ConfirmDeploymentAsync(ticket)).State);
        Assert.Single(Writes);
    }

    [Theory]
    [InlineData(Pull)]
    [InlineData(Build)]
    public async Task SuccessfulImageCommandsNeedNoProviderSpecificProgress(DeploymentOperation operation)
    {
        if (!OperatingSystem.IsLinux()) return;
        Write("silent");
        var ticket = (await session.PreviewDeploymentAsync(Approve(), new(operation, Service, "web"))).Value!.Ticket;
        var result = await session.ConfirmDeploymentAsync(ticket);
        Assert.Equal(State.Ready, result.State);
        Assert.Equal(0, result.Value!.ExitCode);
        Assert.Single(Writes);
    }

    sealed class Progress(Action<DeploymentStage> action) : IProgress<DeploymentStage>
    {
        public void Report(DeploymentStage stage) => action(stage);
    }

    [Theory]
    [InlineData("members")]
    [InlineData("dockerfile")]
    [InlineData("environment")]
    public async Task ChangeAfterDryRun(string change)
    {
        if (!OperatingSystem.IsLinux()) return;
        var ticket = (await session.PreviewDeploymentAsync(Approve(), Launch)).Value!.Ticket;
        var stages = new List<DeploymentStage>();
        var progress = new Progress(stage =>
        {
            stages.Add(stage);
            if (stage != DeploymentStage.Dispatching) return;
            if (change == "members") Write("id", new string('c', 64));
            if (change == "dockerfile") Write("app/Dockerfile", "FROM replacement");
            if (change == "environment") Write("empty", "export VALUE=changed");
        });
        Assert.Equal(State.Stale, (await session.ConfirmDeploymentAsync(ticket, progress)).State);
        Assert.Equal([DeploymentStage.Checking, DeploymentStage.DryRun, DeploymentStage.Dispatching], stages);
        Assert.Empty(Writes);
    }

    [Fact]
    public async Task CancellationAndConcurrentWriters()
    {
        if (!OperatingSystem.IsLinux()) return;
        var approval = Approve();
        var first = (await session.PreviewDeploymentAsync(approval, Launch)).Value!;
        Assert.Equal(State.Cancelled, (await session.ConfirmDeploymentAsync(first.Ticket, token: new(true))).State);
        Assert.Equal(State.Stale, (await session.ConfirmDeploymentAsync(first.Ticket)).State);
        Assert.Empty(Writes);
        var other = new Projects(Guid.NewGuid(), default, true, socketCurrent: () => true);
        var a = (await session.PreviewDeploymentAsync(approval, Launch)).Value!;
        var b = (await other.PreviewDeploymentAsync(approval, Launch)).Value!;
        Write("hang");
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var running = session.ConfirmDeploymentAsync(a.Ticket, token: cancel.Token);
        while (Writes.Length == 0) await Task.Delay(10, cancel.Token);
        Assert.Equal(State.Stale, (await other.ConfirmDeploymentAsync(b.Ticket)).State);
        cancel.Cancel();
        Assert.Equal(State.Unknown, (await running).State);
        Assert.Equal(State.Stale, (await other.ConfirmDeploymentAsync(b.Ticket)).State);
        Assert.Single(Writes);
    }

    [Fact]
    public async Task NativeProgressAppearsInReview()
    {
        if (!OperatingSystem.IsLinux()) return;
        Write("dry", "Network private-net Created\nService web updated\nwarning: test");
        Write("result", "image exported");
        var preview = await session.PreviewDeploymentAsync(Approve(), new(Build, Service, "web"));
        Assert.Equal(State.Ready, preview.State);
        Assert.Equal(["Network private-net Created", "Service web updated", "warning: test"], preview.Value!.Changes.ToArray());
        Assert.Equal(State.Ready, (await session.ConfirmDeploymentAsync(preview.Value.Ticket)).State);
    }

    [Fact]
    public async Task SharedImagePullExcludesBuildOnlyServices()
    {
        if (!OperatingSystem.IsLinux()) return;
        Write("approved file.yaml", "services: {web: {image: busybox}, errors: {image: busybox}, worker: {build: ./app}}");
        Write("config", $$$"""
            {"name":"sample","services":{"web":{"image":"busybox"},"errors":{"image":"busybox"},"worker":{"build":{"context":"{{{root}}}/app"} } } }
            """);
        Write("dry", "DRY-RUN MODE - Image docker.io/library/busybox:latest Pulled");
        Write("result", "Image busybox Pulled");
        var plan = await session.PreviewDeploymentAsync(Approve(), new(Pull, Project));
        Assert.Equal(State.Ready, plan.State);
        Assert.Equal(["errors", "web"], plan.Value!.TargetServices.ToArray());
        Assert.Equal(State.Ready, (await session.ConfirmDeploymentAsync(plan.Value.Ticket)).State);
        Assert.Equal("pull errors web", Assert.Single(Writes));
        Assert.Equal(2, File.ReadLines(PathOf("calls")).Count(l => l.EndsWith("--dry-run pull errors web")));
        Write("dry", "DRY-RUN MODE - Image errors Pulled");
        Write("result", "Image errors Pulled");
        var single = await session.PreviewDeploymentAsync(Approve(), new(Pull, Service, "errors"));
        Assert.Equal(State.Ready, (await session.ConfirmDeploymentAsync(single.Value!.Ticket)).State);
    }

    [Theory]
    [InlineData("environment", """{"PASSWORD":"hidden"}""")]
    [InlineData("secrets", """[{"source":"key"}]""")]
    [InlineData("configs", """[{"source":"key"}]""")]
    [InlineData("networks", """{"other":null}""")]
    [InlineData("volumes", """[{"type":"bind","source":"/","target":"/data"}]""")]
    public async Task AcceptProviderResolvedFields(string key, string value)
    {
        if (!OperatingSystem.IsLinux()) return;
        Write("approved file.yaml", "services: {web: {image: test}}");
        Write("config", $$$"""
            {"name":"sample","services":{"web":{"image":"test","{{{key}}}":{{{value}}} }} }
            """);
        Assert.Equal(State.Ready, (await session.PreviewDeploymentAsync(Approve(), Launch)).State);
        Assert.Contains(File.ReadLines(PathOf("calls")), l => l.Contains("--dry-run"));
    }

    [Fact]
    public async Task BuildOnlyDefaultTagAndDiagnosticWordsInNames()
    {
        if (!OperatingSystem.IsLinux()) return;
        Write("id");
        Write("approved file.yaml", "services: {error-handler: {build: ./app}}");
        Write("config", $$$"""
            {"name":"sample","services":{"error-handler":{"build":{"context":"{{{root}}}/app"} } } }
            """);
        Write("dry", """
            DRY-RUN MODE - build service error-handler
            DRY-RUN MODE - ==> ==> naming to docker.io/library/sample-error-handler:latest
            """);
        Write("result", """
            #3 [error-handler] exporting to image
            #3 naming to docker.io/library/sample-error-handler:latest done
            #3 DONE 0.0s
            """);
        var plan = await session.PreviewDeploymentAsync(Approve(DeploymentOrigin.Import), new(Build, Project));
        Assert.Equal(State.Ready, plan.State);
        Assert.Equal(State.Ready, (await session.ConfirmDeploymentAsync(plan.Value!.Ticket)).State);
    }

    [Fact]
    public async Task NextPreviewInvalidatesPriorBinding()
    {
        if (!OperatingSystem.IsLinux()) return;
        var original = await session.PreviewDeploymentAsync(Approve(), Launch);
        Write("empty", "export PASSWORD='new value'\n");
        var fresh = await session.PreviewDeploymentAsync(Approve(), Launch);
        Assert.Equal(State.Stale, (await session.ConfirmDeploymentAsync(original.Value!.Ticket)).State);
        Assert.Empty(Writes);
        Assert.Equal(State.Ready, (await session.ConfirmDeploymentAsync(fresh.Value!.Ticket)).State);
    }
}
