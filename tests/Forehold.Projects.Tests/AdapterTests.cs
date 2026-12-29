using Xunit;

namespace Forehold.Projects.Tests;

public class AdapterTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory().FullName;
    readonly string id = new('a', 64);
    readonly List<string> calls = [];
    readonly Binding binding;
    readonly CancellationTokenSource cancel = new();
    string engine = "engine";
    bool interrupt;
    string? conflict;
    bool switchEngine;
    sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }
    readonly Clock clock = new();

    public AdapterTests()
    {
        binding = new(root + "/docker", "/run/test.sock", "engine", root, "example",
            [root + "/base", root + "/extra file"], root + "/env", ["dev"]);
        foreach (var path in binding.Files.Append(binding.EnvironmentFile).Append(binding.Docker))
            File.WriteAllText(path, "X=1");
    }

    Projects Session(bool write = true) => new(Guid.NewGuid(), default, write, Fixture, clock);

    Task<(int, string)> Fixture(string exe, string cwd, IReadOnlyList<string> args, CancellationToken ct)
    {
        calls.Add(string.Join(" ", args));
        string output = args[2] switch
        {
            "info" => engine,
            "compose" when args[3] == "version" => "2.40",
            "compose" => """{"name":"example","services":{"web":{},"db":{}}}""",
            "ps" => id,
            "container" when args[3] == "inspect" =>
                """[{"Id":"ID","State":{"Status":"running"},"Config":{"Labels":{"com.docker.compose.project":"example","com.docker.compose.service":"web","com.docker.compose.oneoff":"False","com.docker.compose.project.config_files":"FILES","com.docker.compose.project.working_dir":"ROOT","MARKER":"yes"}}}]"""
                    .Replace("ID", id).Replace("FILES", conflict == "files" ? "/never/read" : string.Join(",", binding.Files))
                    .Replace("ROOT", conflict == "directory" ? "/never/read" : root).Replace("MARKER", conflict ?? "custom"),
            "--namespace" when args[4] == "ps" => id,
            "--namespace" => """[{"Id":"ID","State":{"Status":"running"},"Config":{"Labels":{"com.docker.compose.project":"test"}}}]""".Replace("ID", id),
            "--format" => """[{"configuration":{"id":"demo"},"status":"running"}]""",
            _ => ""
        };
        if (interrupt && args[2] == "container" && args[3] != "inspect")
        {
            File.Delete(binding.EnvironmentFile);
            if (switchEngine) engine = "replacement";
            cancel.Cancel();
            ct.ThrowIfCancellationRequested();
        }
        return Task.FromResult((0, output));
    }

    [Fact]
    public async Task Guardrails()
    {
        var session = Session(false);
        Assert.Equal(State.TrustRequired, (await session.ReadAsync(binding)).State);
        Assert.Equal(State.ReadOnly, (await session.PreviewAsync(binding, Operation.Stop, ["web"], true)).State);
        Assert.Equal(State.Invalid, (await session.ReadAsync(binding with { Socket = "" }, true)).State);
        Assert.Empty(calls);
        File.WriteAllText(binding.EnvironmentFile, "COMPOSE_PROFILES=extra");
        Assert.Equal(State.Ready, (await session.ReadAsync(binding, true)).State);
    }

    [Theory]
    [InlineData(Operation.Start)]
    [InlineData(Operation.Stop)]
    [InlineData(Operation.Restart)]
    public async Task ExactTargets(Operation operation)
    {
        var session = Session();
        Assert.Equal(State.Ready, (await session.ReadAsync(binding, true)).State);
        Assert.Contains($"--host unix:///run/test.sock compose --project-name example --project-directory {root} --env-file {root}/env --file {root}/base --file {root}/extra file --profile dev config --format json", calls);
        calls.Clear();
        var ticket = (await session.PreviewAsync(binding, operation, ["web"], true)).Value!.Ticket;
        Assert.Equal(State.Ready, (await session.ConfirmAsync(ticket)).State);
        Assert.DoesNotContain(calls, c => c.Contains(" compose "));
        Assert.Contains($"--host unix:///run/test.sock container {operation.ToString().ToLowerInvariant()} {id}", calls);
        Assert.Equal(State.Stale, (await session.ConfirmAsync(ticket)).State);
    }

    [Theory]
    [InlineData("file")]
    [InlineData("engine")]
    [InlineData("time")]
    public async Task RejectDrift(string change)
    {
        var session = Session();
        var plan = await session.PreviewAsync(binding, Operation.Stop, ["web"], true);
        if (change == "file") File.AppendAllText(binding.Files[0], "changed");
        if (change == "engine") engine = "other";
        if (change == "time") clock.Now = clock.Now.AddMinutes(2);
        Assert.Equal(State.Stale, (await session.ConfirmAsync(plan.Value!.Ticket)).State);
        Assert.DoesNotContain(calls, x => x.Contains("container stop"));
    }

    [Theory]
    [InlineData("files")]
    [InlineData("directory")]
    [InlineData("com.docker.swarm.task.id")]
    [InlineData("io.kubernetes.pod.name")]
    [InlineData("io.x-k8s.kind.cluster")]
    [InlineData("k3d.cluster")]
    public async Task ReplicaActionsIgnoreManagementMarkersAndFileHints(string marker)
    {
        var session = Session();
        conflict = marker;
        var plan = await session.PreviewAsync(binding, Operation.Stop, ["web"], true);
        Assert.Equal(State.Ready, plan.State);
        Assert.Equal(State.Ready, (await session.ConfirmAsync(plan.Value!.Ticket)).State);
        Assert.Contains(calls, x => x.EndsWith("container stop " + id));
    }

    [Theory]
    [InlineData("added")]
    [InlineData("renamed")]
    [InlineData("socket")]
    public async Task WholeProjectIsExplicitAndRejectsChangedMembership(string change)
    {
        var second = new string('b', 64);
        bool changed = false;
        async Task<(int, string)> Observe(string exe, string cwd, IReadOnlyList<string> args, CancellationToken ct)
        {
            var result = await Fixture(exe, cwd, args, ct);
            if (!changed) return result;
            if (change == "added" && args[2] == "ps") return (0, id + "\n" + second);
            if (args[2] == "container" && args[3] == "inspect")
            {
                var first = result.Item2[1..^1];
                if (change == "added")
                    return (0, "[" + first + "," + first.Replace(id, second).Replace("web", "db") + "]");
                if (change == "renamed")
                    return (0, result.Item2.Replace("\"Id\"", "\"Name\":\"/new-name\",\"Id\""));
            }
            return result;
        }

        var session = new Projects(Guid.NewGuid(), default, true, Observe, clock,
            () => !changed || change != "socket");
        Assert.Equal(State.Invalid, (await session.PreviewAsync(binding, Operation.Restart, [], true)).State);
        Assert.Equal(State.Invalid, (await session.PreviewAsync(binding, Operation.Restart, ["web"], true,
            wholeProject: true)).State);
        Assert.Empty(calls);
        var plan = await session.PreviewAsync(binding, Operation.Restart, [], true, wholeProject: true);
        Assert.Equal(id, Assert.Single(plan.Value!.Targets).Id);
        changed = true;
        Assert.Equal(State.Stale, (await session.ConfirmAsync(plan.Value.Ticket)).State);
        Assert.DoesNotContain(calls, x => x.Contains("container restart"));
    }

    [Fact]
    public async Task SocketLostAfterRevalidationConsumesTicketWithoutDispatch()
    {
        var session = new Projects(Guid.NewGuid(), default, true, Fixture, clock,
            () => calls.Count(x => x.Contains(" info ")) == 4 ? throw new IOException() : true);
        var plan = await session.PreviewAsync(binding, Operation.Stop, ["web"], true);
        var ticket = plan.Value!.Ticket;
        var result = await session.ConfirmAsync(ticket);
        Assert.Equal(State.Stale, result.State);
        Assert.Null(result.Value);
        Assert.Equal(4, calls.Count(x => x.Contains(" info ")));
        Assert.DoesNotContain(calls, x => x.Contains("container stop"));
        Assert.Equal(State.Stale, (await session.ConfirmAsync(ticket)).State);
    }

    [Fact]
    public async Task RejectSpecialInputs()
    {
        File.Delete(binding.EnvironmentFile);
        using var fifo = System.Diagnostics.Process.Start("mkfifo", [binding.EnvironmentFile])!;
        await fifo.WaitForExitAsync();
        Assert.Equal(0, fifo.ExitCode);
        Assert.Equal(State.Invalid, (await Session().ReadAsync(binding, true).WaitAsync(TimeSpan.FromSeconds(3))).State);
        Assert.Equal(State.Invalid, (await Session().ReadAsync(binding with { EnvironmentFile = root }, true)).State);
        Assert.Empty(calls);
    }

    [Fact]
    public async Task SynchronousSetupCanBeCancelled()
    {
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new Projects(Guid.NewGuid(), default, cli: (_, _, _, _) =>
        {
            entered.SetResult();
            release.Wait(TimeSpan.FromSeconds(5));
            return Task.FromResult((0, "[]"));
        });
        var task = session.AppleAsync("/bin/container", cancel.Token);
        await entered.Task;
        cancel.Cancel();
        try { Assert.Equal(State.Cancelled, (await task.WaitAsync(TimeSpan.FromSeconds(2))).State); }
        finally { release.Set(); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Interrupted(bool replaced)
    {
        var session = Session();
        var plan = await session.PreviewAsync(binding, Operation.Stop, ["web"], true);
        interrupt = true;
        switchEngine = replaced;
        var result = await session.ConfirmAsync(plan.Value!.Ticket, cancel.Token);
        Assert.Equal(State.Unknown, result.State);
        Assert.Equal(replaced ? State.Stale : State.Ready, result.Value!.Reconciliation.State);
        var after = calls.SkipWhile(x => !x.Contains("container stop")).Skip(1).ToArray();
        Assert.Equal(replaced ? 1 : 3, after.Length);
        Assert.Contains("info", after[0]);
        if (!replaced)
        {
            Assert.EndsWith("container inspect " + id, after[1]);
            Assert.Equal(id, Assert.Single(result.Value.Reconciliation.Value!.Instances).Id);
        }
    }

    [Fact]
    public async Task UnboundReplicasDoNotNeedFilesOrCompose()
    {
        var session = Session();
        var unbound = binding with { Files = [], Directory = "", EnvironmentFile = "" };
        var read = await session.ReadAsync(unbound, true);
        Assert.Equal("web", Assert.Single(read.Value!.Services));
        var preview = await session.PreviewAsync(unbound, Operation.Restart, [], true, wholeProject: true);
        Assert.Equal(State.Ready, (await session.ConfirmAsync(preview.Value!.Ticket)).State);
        Assert.DoesNotContain(calls, c => c.Contains(" compose "));
    }

    [Fact]
    public async Task LargeNerdctlInventoryChecksEveryBatch()
    {
        var ids = Enumerable.Range(1, 1031).Select(i => $"{i:x64}").ToArray();
        int count = 0;
        var session = new Projects(Guid.NewGuid(), default, cli: (_, _, args, _) =>
        {
            if (args[4] == "ps") return Task.FromResult((0, string.Join("\n", ids)));
            var batch = args.Skip(6).ToArray();
            count++;
            return Task.FromResult((0, "[" + string.Join(",", batch.Select(i =>
                """{"ID":"item","State":{"Status":"running"},"Config":{"Labels":{}}}""".Replace("item", i))) + "]"));
        });
        var result = await session.NerdctlAsync("/bin/nerdctl", "/chosen", "work");
        Assert.Equal(State.Ready, result.State);
        Assert.Equal(ids, result.Value!.Instances.Select(m => m.Id));
        Assert.True(count > 1);
    }

    [Fact]
    public async Task Inventory()
    {
        var session = Session();
        Assert.Equal("demo", (await session.AppleAsync("/bin/container")).Value!.Instances.Single().Id);
        Assert.Equal(State.Invalid, (await session.NerdctlAsync("/bin/nerdctl", "/socket", "")).State);
        Assert.Equal(State.Invalid, (await session.NerdctlAsync("/bin/nerdctl.cmd", "/socket", "chosen")).State);
        Assert.Equal(State.Ready, (await session.NerdctlAsync("/bin/NERDCTL.EXE", "/socket", "chosen")).State);
        Assert.Equal("test", (await session.NerdctlAsync("/bin/nerdctl", "/socket", "chosen")).Value!.Instances.Single().Project);
        Assert.Contains("--address unix:///socket --namespace chosen ps --all --quiet --no-trunc", calls);
    }

    public void Dispose()
    {
        cancel.Dispose();
        Directory.Delete(root, true);
    }
}

public class RegularFileTests
{
    [Theory]
    [InlineData(false, false, 0xA0900)]
    [InlineData(false, true, 0x88900)]
    [InlineData(true, false, 0x1020104)]
    [InlineData(true, true, 0x1020104)]
    public void OpenFlagsMatchNativeAbi(bool mac, bool arm, int expected) =>
        Assert.Equal(expected, RegularFile.OpenFlags(mac, arm));

    [Fact]
    public void DescriptorReadRejectsSymlinkToReadableFile()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(root.FullName, "file");
            File.WriteAllBytes(file, [42]);
            using var stream = RegularFile.Read(file);
            Assert.Equal(42, stream.ReadByte());
            var link = File.CreateSymbolicLink(Path.Combine(root.FullName, "link"), file);
            Assert.Throws<IOException>(() => { using var unexpected = RegularFile.Read(link.FullName); });
        }
        finally
        {
            root.Delete(true);
        }
    }
}
