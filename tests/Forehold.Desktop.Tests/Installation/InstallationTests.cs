using System.Diagnostics;
using System.Text;
using Forehold.Desktop.Installation;
using Xunit;

namespace Forehold.Desktop.Tests.Installation;

public sealed class InstallationTests
{
    private sealed class Clock : TimeProvider
    {
        public long Stamp;
        public override long GetTimestamp() => Stamp;
        public override long TimestampFrequency => 1;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch;
    }

    private sealed class Reporter(Action<InstallationProgress> report) : IProgress<InstallationProgress>
    {
        public void Report(InstallationProgress value) => report(value);
    }

    private readonly Clock clock = new();
    private readonly string mutex = "Forehold.Test." + Guid.NewGuid().ToString("N");
    private readonly List<ProcessStartInfo> calls = [];
    private LocalSystem host = Linux("ID=debian\nVERSION_ID=\"13\"");
    private int inspections;

    private LocalEngineInstaller Installer(Func<Task<int>>? command = null) =>
        new(() => { inspections++; return host; }, start =>
        {
            calls.Add(start);
            return command?.Invoke() ?? Task.FromResult(0);
        }, clock, mutex);

    private static LocalSystem Linux(string data, Func<string, bool>? trusted = null, Func<string, string?>? env = null) =>
        LocalPlatform.Linux(new MemoryStream(Encoding.UTF8.GetBytes(data)), trusted ?? (_ => true), env ?? (_ => null));

    private const string Debian = "ID=debian\nVERSION_ID=13";
    private static LocalSystem Kde(string release = Debian, string? missing = null, string? display = ":0",
        string? home = "/fixture/home", string? authority = "/fixture/authority", string? wayland = null) =>
        Linux(release, path => path != "/usr/bin/pkexec" && path != missing, key => key switch
        {
            "HOME" => home,
            "DISPLAY" => display,
            "XAUTHORITY" => authority,
            "XDG_RUNTIME_DIR" => "/run/user/1000",
            "WAYLAND_DISPLAY" => wayland,
            _ => "untrusted"
        });

    [Theory]
    [InlineData("debian", "12", InstallEngine.Docker, "docker.io")]
    [InlineData("debian", "13", InstallEngine.Podman, "podman")]
    [InlineData("ubuntu", "22.04", InstallEngine.Podman, "podman")]
    [InlineData("ubuntu", "24.04", InstallEngine.Docker, "docker.io")]
    [InlineData("ubuntu", "26.04", InstallEngine.Podman, "podman")]
    public async Task AptDispatchesOnlyReviewedCommands(string id, string version, InstallEngine engine, string package)
    {
        host = Linux($"ID={id}\nVERSION_ID='{version}'\nPRETTY_NAME=private");
        var service = Installer();
        Assert.Equal(0, inspections);
        var plan = await service.PreviewAsync(engine);
        Assert.Equal(1, inspections);
        Assert.Empty(calls);
        Assert.Equal(InstallationMode.Executable, plan.Mode);
        Assert.Contains(Expected("this computer", "本机"), plan.Target);
        Assert.DoesNotContain("private", plan.Target);
        Assert.Contains(package, plan.Source);
        Assert.Contains("root", plan.Privilege);
        Assert.Contains(engine == InstallEngine.Docker ? "1.41" : "Libpod API 5.x", plan.Prerequisites);
        Assert.Contains(Expected("dependencies", "依赖"), plan.Impact);
        Assert.Contains(engine == InstallEngine.Docker ? "/run/docker.sock" : "$XDG_RUNTIME_DIR/podman/podman.sock", plan.NextSteps);
        Assert.Contains(Expected("rollback", "回滚"), plan.Cancellation);
        const string prefix = "/usr/bin/pkexec --disable-internal-agent /usr/bin/apt-get ";
        Assert.Equal([prefix + "update --error-on=any", prefix + "install --assume-yes --no-remove " + package], plan.Commands);
        Assert.Throws<NotSupportedException>(() => ((IList<string>)plan.Commands)[0] = "other");
        List<InstallationProgress> progress = [];
        var result = await service.ConfirmAsync(plan, new Reporter(progress.Add));
        Assert.Equal(InstallationState.CommandsCompleted, result.State);
        Assert.Contains(Expected("unverified", "尚未验证"), result.Message);
        Assert.Equal(2, result.CompletedSteps);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal([1, 2], progress.Select(p => p.Step));
        Assert.All(progress, p => Assert.Equal(2, p.Total));
        Assert.Equal(plan.Commands, calls.Select(p => p.FileName + " " + string.Join(' ', p.ArgumentList)));
        Assert.All(calls, p =>
        {
            Assert.False(p.UseShellExecute);
            Assert.Empty(p.Arguments);
            Assert.Equal("/", p.WorkingDirectory);
            Assert.True(p.RedirectStandardInput && p.RedirectStandardError && p.RedirectStandardOutput);
            Assert.Equal(["LANG", "PATH"], p.Environment.Keys.Order());
        });
    }

    [Theory]
    [InlineData("44", "workstation", InstallEngine.Docker, "moby-engine")]
    [InlineData("45", "kde", InstallEngine.Podman, "podman")]
    public async Task FedoraUsesDnf5(string version, string variant, InstallEngine engine, string package)
    {
        host = Linux($"ID=fedora\nVERSION_ID={version}\nVARIANT_ID={variant}");
        var service = Installer();
        var plan = await service.PreviewAsync(engine);
        Assert.Equal(InstallationState.CommandsCompleted, (await service.ConfirmAsync(plan)).State);
        var info = Assert.Single(calls);
        Assert.Equal("/usr/bin/pkexec", info.FileName);
        Assert.Equal(["--disable-internal-agent", "/usr/bin/dnf5", "install", "--assumeyes", package], info.ArgumentList);
    }

    [Theory]
    [InlineData("ID_LIKE=debian\nVERSION_ID=12")]
    [InlineData("ID=debian\nID=ubuntu\nVERSION_ID=22.04")]
    [InlineData("ID='ubuntu\nVERSION_ID=22.04")]
    [InlineData("ID=fedora\nVERSION_ID=44\nVARIANT_ID=silverblue")]
    [InlineData("ID=debian\nVERSION_ID=11")]
    [InlineData("ID=debian;other\nVERSION_ID=13")]
    [InlineData("ID=debian\nVERSION_ID=13\nVERSION_ID=12")]
    public async Task UnknownOrAmbiguousDistributionFailsClosed(string release)
    {
        host = Linux(release, _ => throw new InvalidOperationException());
        var service = Installer();
        var plan = await service.PreviewAsync(InstallEngine.Docker);
        Assert.Equal(InstallationMode.Unavailable, plan.Mode);
        Assert.Empty(plan.Commands);
        Assert.Equal(InstallationState.Rejected, (await service.ConfirmAsync(plan)).State);
        Assert.Empty(calls);
    }

    [Fact]
    public void RequireBoundedMetadataAndTrustedPaths()
    {
        const string release = "ID=debian\nVERSION_ID=13\n";
        Assert.Equal(Platform.Unsupported, Linux(release + new string('x', 16384)).Platform);
        Assert.Null(Linux(release, p => p != "/usr/bin/pkexec").Tool);
        Assert.Null(Linux(release, p => p != "/usr/bin/apt-get").Tool);
        Assert.True(LocalPlatform.TrustedMode(0, 0x89ed, true)); // setuid, 0755
        Assert.True(LocalPlatform.TrustedMode(0, 0x41ed, false));
        Assert.False(LocalPlatform.TrustedMode(1, 0x81ed, true));
        Assert.False(LocalPlatform.TrustedMode(0, 0xa1ed, true));
        Assert.False(LocalPlatform.TrustedMode(0, 0x81fd, true));
        Assert.False(LocalPlatform.TrustedMode(0, 0x41ef, false));
        Assert.False(LocalPlatform.TrustedMode(0, 0x81a4, true));
    }

    [Fact]
    public void ManualGuideRequiresAKnownEngineAndDesktopPlatform()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ManualGuide((InstallEngine)0, Platform.Mac));
        foreach (var platform in new[] { Platform.Apt, Platform.Dnf, Platform.Unsupported })
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new ManualGuide(InstallEngine.Podman, platform));
            var plan = InstallationPlan.Create(InstallEngine.Docker, new(platform, "https://example.invalid"), clock.GetUtcNow());
            Assert.Null(plan.Guide);
        }
    }

    [Fact]
    public async Task ManualPathsNeverDispatch()
    {
        var service = Installer();
        foreach (var platform in new[] { Platform.Windows, Platform.Mac })
        foreach (var engine in Enum.GetValues<InstallEngine>())
        {
            host = new(platform, "fixture");
            var plan = await service.PreviewAsync(engine);
            Assert.Equal(InstallationMode.Manual, plan.Mode);
            Assert.NotEmpty(plan.NextSteps);
            Assert.Empty(plan.Commands);
            Assert.Null(plan.ExpiresAt);
            Assert.Equal(InstallationState.Rejected, (await service.ConfirmAsync(plan)).State);
        }
        Assert.Empty(calls);
    }

    [Fact]
    public async Task WindowsPodmanOnlyProvidesManualGuidance()
    {
        host = new(Platform.Windows, "Windows");
        var service = Installer();
        var plan = await service.PreviewAsync(InstallEngine.Podman);
        Assert.Equal(InstallationMode.Manual, plan.Mode);
        Assert.Contains("winget install --id RedHat.Podman --exact --source winget --no-upgrade --interactive", plan.NextSteps);
        Assert.Contains("https://podman.io/docs/installation", plan.NextSteps);
        Assert.Empty(plan.Commands);
        Assert.Equal(InstallationState.Rejected, (await service.ConfirmAsync(plan)).State);
        Assert.Empty(calls);
    }

    [Fact]
    public async Task NobleWarnsOfIncompatibleDefaultPodman()
    {
        host = Linux("ID=ubuntu\nVERSION_ID=24.04");
        var plan = await Installer().PreviewAsync(InstallEngine.Podman);
        Assert.Contains("Podman 4.x", plan.Prerequisites);
        Assert.Contains("Libpod API 5.x", plan.Prerequisites);
    }

    [Theory]
    [InlineData(Debian, InstallEngine.Docker, "/usr/bin/apt-get install --no-remove docker.io", 0)]
    [InlineData(Debian, InstallEngine.Podman, "/usr/bin/apt-get install --no-remove podman", 1)]
    [InlineData("ID=fedora\nVERSION_ID=44\nVARIANT_ID=kde", InstallEngine.Docker, "/usr/bin/dnf5 install moby-engine", 127)]
    public async Task TerminalHandoffNeverInfersPackageExit(string release, InstallEngine engine, string command, int code)
    {
        host = Kde(release);
        var service = Installer(() => Task.FromResult(code));
        var plan = await service.PreviewAsync(engine);
        Assert.Empty(calls);
        Assert.Equal(InstallationMode.Executable, plan.Mode);
        const string prefix = "--builtin-profile --separate --hold -e /usr/bin/sudo -- ";
        Assert.Equal("/usr/bin/konsole " + prefix + command, Assert.Single(plan.Commands));
        Assert.Contains("sudo", plan.Privilege);
        Assert.Contains("Konsole", plan.Cancellation);
        Assert.Contains(Expected("cannot verify", "无法确认"), plan.Impact);
        if (release == Debian) Assert.Contains(Expected("skips index refresh", "不刷新"), plan.Prerequisites);
        List<InstallationProgress> progress = [];
        var result = await service.ConfirmAsync(plan, new Reporter(progress.Add));
        Assert.Contains("Konsole", Assert.Single(progress).Message);
        Assert.Equal(InstallationState.Unknown, result.State);
        Assert.Null(result.ExitCode);
        Assert.Equal(0, result.CompletedSteps);
        Assert.Contains(Expected($"terminal exit code {code}", $"终端退出码 {code}"), result.Message);
        var info = Assert.Single(calls);
        Assert.False(info.UseShellExecute);
        Assert.True(info.RedirectStandardInput && info.RedirectStandardError && info.RedirectStandardOutput);
        Assert.Equal("/usr/bin/konsole", info.FileName);
        Assert.Equal((prefix + command).Split(' '), info.ArgumentList);
        Assert.Equal(["DISPLAY", "HOME", "LANG", "PATH", "XAUTHORITY", "XDG_RUNTIME_DIR"], info.Environment.Keys.Order());
        Assert.Equal("/fixture/home", info.Environment["HOME"]);
        Assert.Equal(":0", info.Environment["DISPLAY"]);
        Assert.Equal("/fixture/authority", info.Environment["XAUTHORITY"]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task X11WithoutExplicitAuthorityUsesHome(string? authority)
    {
        host = Kde(home: "/fixture/用户 home", authority: authority);
        var service = Installer();
        await service.ConfirmAsync(await service.PreviewAsync(InstallEngine.Docker));
        var env = Assert.Single(calls).Environment;
        Assert.Equal("/fixture/用户 home", env["HOME"]);
        Assert.False(env.ContainsKey("XAUTHORITY"));
    }

    [Fact]
    public async Task WaylandHandoffAllowsOnlyLocalDisplaySettings()
    {
        host = Kde(wayland: "wayland-1");
        var service = Installer();
        await service.ConfirmAsync(await service.PreviewAsync(InstallEngine.Docker));
        var env = Assert.Single(calls).Environment;
        Assert.Equal(["HOME", "LANG", "PATH", "QT_QPA_PLATFORM", "WAYLAND_DISPLAY", "XDG_RUNTIME_DIR"], env.Keys.Order());
        Assert.Equal("/fixture/home", env["HOME"]);
        Assert.Equal("wayland-1", env["WAYLAND_DISPLAY"]);
        Assert.Equal("wayland", env["QT_QPA_PLATFORM"]);
    }

    [Fact]
    public async Task MissingTerminalPrerequisitesGiveManualGuidance()
    {
        var service = Installer();
        foreach (var system in new[] { Kde(missing: "/usr/bin/sudo"), Kde(missing: "/usr/bin/konsole"),
            Kde(missing: "/usr/bin/apt-get"), Kde(display: null), Kde(display: "remote:0"),
            Kde(home: null), Kde(home: ""), Kde(home: "relative"), Kde(home: null, wayland: "wayland-1"),
            Kde(authority: ".Xauthority"), Kde(authority: "relative", wayland: "wayland-1"),
            Kde("ID=ubuntu\nVERSION_ID=22.04") })
        {
            host = system;
            var plan = await service.PreviewAsync(InstallEngine.Docker);
            Assert.Equal(InstallationMode.Manual, plan.Mode);
            Assert.Contains("docker.io", plan.NextSteps);
            Assert.Empty(plan.Commands);
            Assert.Equal(InstallationState.Rejected, (await service.ConfirmAsync(plan)).State);
        }
        Assert.Empty(calls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("wayland-1")]
    public async Task ChangingHomeRevokesTerminalApproval(string? wayland)
    {
        host = Kde(wayland: wayland);
        var service = Installer();
        var plan = await service.PreviewAsync(InstallEngine.Docker);
        Assert.Equal(InstallationMode.Executable, plan.Mode);
        host = Kde(home: "/fixture/other", wayland: wayland);
        Assert.Equal(InstallationState.Rejected, (await service.ConfirmAsync(plan)).State);
        Assert.Empty(calls);
    }

    [Fact]
    public async Task ChangedHandoffOrExpiredPlanEmitsNoProgress()
    {
        var service = Installer();
        List<InstallationProgress> reports = [];
        foreach (var next in new[] { Linux(Debian), Kde(display: ":1"), Kde(missing: "/usr/bin/sudo"),
            Kde(authority: null), Kde(authority: "/fixture/other"),
            Kde(missing: "/usr/bin/konsole"), Kde(missing: "/usr/bin/apt-get") })
        {
            host = Kde();
            var plan = await service.PreviewAsync(InstallEngine.Docker);
            host = next;
            Assert.Equal(InstallationState.Rejected, (await service.ConfirmAsync(plan, new Reporter(reports.Add))).State);
        }
        host = Kde();
        var expiring = await service.PreviewAsync(InstallEngine.Docker);
        clock.Stamp += 300;
        Assert.Equal(InstallationState.Rejected, (await service.ConfirmAsync(expiring, new Reporter(reports.Add))).State);
        Assert.Empty(reports);
        Assert.Empty(calls);
    }

    [Fact]
    public async Task SynchronousProgressCannotExtendApproval()
    {
        host = Kde();
        var service = Installer();
        var plan = await service.PreviewAsync(InstallEngine.Docker);
        var result = await service.ConfirmAsync(plan, new Reporter(_ => clock.Stamp += 300));
        Assert.Equal(InstallationState.Rejected, result.State);
        Assert.Empty(calls);
    }

    [Fact]
    public async Task SynchronousProgressCancellationPreventsDispatch()
    {
        using var cancel = new CancellationTokenSource();
        host = Kde();
        var service = Installer();
        var plan = await service.PreviewAsync(InstallEngine.Docker);
        var result = await service.ConfirmAsync(plan, new Reporter(_ => cancel.Cancel()), cancel.Token);
        Assert.Equal(InstallationState.Cancelled, result.State);
        Assert.Empty(calls);
    }

    [Fact]
    public async Task LateCancellationStillHoldsGuardUntilKonsoleExits()
    {
        using var cancel = new CancellationTokenSource();
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<int> exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        host = Kde();
        var service = Installer(() => { entered.SetResult(); return exit.Task; });
        List<InstallationProgress> progress = [];
        var running = service.ConfirmAsync(await service.PreviewAsync(InstallEngine.Docker), new Reporter(progress.Add), cancel.Token);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancel.Cancel();
            Assert.Contains(Expected("cannot cancel", "无法取消"), progress.Last().Message);
            host = Linux(Debian);
            var other = Installer();
            Assert.Equal(InstallationState.Busy, (await other.ConfirmAsync(await other.PreviewAsync(InstallEngine.Podman))).State);
            Assert.Single(calls);
        }
        finally { exit.TrySetResult(0); }
        var result = await running;
        Assert.Equal(InstallationState.Unknown, result.State);
        Assert.Contains(Expected("Cancellation cannot undo", "取消"), result.Message);
        var fresh = Installer();
        Assert.Equal(InstallationState.CommandsCompleted, (await fresh.ConfirmAsync(await fresh.PreviewAsync(InstallEngine.Podman))).State);
    }

    [Fact]
    public async Task RequiresCurrentSingleUsePlanFromSameDialog()
    {
        var first = Installer();
        var second = Installer();
        var old = await first.PreviewAsync(InstallEngine.Docker);
        var current = await first.PreviewAsync(InstallEngine.Podman);
        Assert.Equal(InstallationState.Rejected, (await first.ConfirmAsync(old)).State);
        Assert.Equal(InstallationState.Rejected, (await second.ConfirmAsync(current)).State);
        first.Discard();
        Assert.Equal(InstallationState.Rejected, (await first.ConfirmAsync(current)).State);
        var expiring = await first.PreviewAsync(InstallEngine.Docker);
        clock.Stamp += 300;
        Assert.Equal(InstallationState.Rejected, (await first.ConfirmAsync(expiring)).State);
        var replaced = await first.PreviewAsync(InstallEngine.Docker);
        host = host with { Tool = null };
        Assert.Equal(InstallationState.Rejected, (await first.ConfirmAsync(replaced)).State);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => first.PreviewAsync((InstallEngine)0));
        Assert.Empty(calls);
    }

    [Fact]
    public async Task BusyDoesNotQueueOrReuseApproval()
    {
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<int> exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var one = Installer(() => { entered.TrySetResult(); return exit.Task; });
        var plan = await one.PreviewAsync(InstallEngine.Podman);
        var running = one.ConfirmAsync(plan);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var two = Installer();
            var other = await two.PreviewAsync(InstallEngine.Docker);
            Assert.Equal(InstallationState.Rejected, (await one.ConfirmAsync(plan)).State);
            Assert.Equal(InstallationState.Busy, (await two.ConfirmAsync(other)).State);
            Assert.Equal(InstallationState.Rejected, (await two.ConfirmAsync(other)).State);
            Assert.Single(calls);
        }
        finally { exit.TrySetResult(0); }
        Assert.Equal(InstallationState.CommandsCompleted, (await running).State);
    }

    [Fact]
    public async Task CancellationDoesNotPretendToUndoCurrentTransaction()
    {
        using var cancel = new CancellationTokenSource();
        var service = Installer(() => { cancel.Cancel(); return Task.FromResult(0); });
        var plan = await service.PreviewAsync(InstallEngine.Podman);
        var result = await service.ConfirmAsync(plan, token: cancel.Token);
        Assert.Equal(InstallationState.Partial, result.State);
        Assert.Equal(1, result.CompletedSteps);
        Assert.Single(calls);
        var next = await service.PreviewAsync(InstallEngine.Podman);
        Assert.Equal(InstallationState.Cancelled, (await service.ConfirmAsync(next, token: cancel.Token)).State);
        Assert.Single(calls);
    }

    [Fact]
    public async Task LastStepExitWinsOverLateCancellation()
    {
        host = Linux("ID=fedora\nVERSION_ID=44\nVARIANT_ID=workstation");
        using var cancel = new CancellationTokenSource();
        var service = Installer(() => { cancel.Cancel(); return Task.FromResult(0); });
        var plan = await service.PreviewAsync(InstallEngine.Podman);
        var result = await service.ConfirmAsync(plan, token: cancel.Token);
        Assert.Equal(InstallationState.CommandsCompleted, result.State);
        Assert.Contains(Expected("started at cancellation", "取消"), result.Message);
    }

    [Theory]
    [InlineData(126, 0, InstallationState.Failed)]
    [InlineData(127, 0, InstallationState.Failed)]
    [InlineData(100, 1, InstallationState.Partial)]
    public async Task NonzeroExitStopsAndReportsProgress(int code, int done, InstallationState expected)
    {
        var service = Installer(() => Task.FromResult(calls.Count > done ? code : 0));
        var plan = await service.PreviewAsync(InstallEngine.Docker);
        var result = await service.ConfirmAsync(plan);
        Assert.Equal(expected, result.State);
        Assert.Equal(code, result.ExitCode);
        Assert.Equal(done, result.CompletedSteps);
        Assert.Equal(done + 1, calls.Count);
    }

    [Fact]
    public async Task DispatchExceptionDoesNotLeakDiagnosticsOrRetry()
    {
        var service = Installer(() => throw new IOException("secret"));
        var plan = await service.PreviewAsync(InstallEngine.Docker);
        var result = await service.ConfirmAsync(plan);
        Assert.Equal(InstallationState.Unknown, result.State);
        Assert.DoesNotContain("secret", result.Message);
        Assert.Equal(InstallationState.Rejected, (await service.ConfirmAsync(plan)).State);
        Assert.Single(calls);
    }

    [Fact]
    public async Task LosingTrustAfterIndexUpdateBlocksInstall()
    {
        var service = Installer(() =>
        {
            host = host with { Tool = null };
            return Task.FromResult(0);
        });
        var plan = await service.PreviewAsync(InstallEngine.Docker);
        List<InstallationProgress> progress = [];
        var result = await service.ConfirmAsync(plan, new Reporter(progress.Add));
        Assert.Equal(1, Assert.Single(progress).Step);
        Assert.Equal(InstallationState.Partial, result.State);
        Assert.Equal(1, result.CompletedSteps);
        Assert.Single(calls);
        Assert.Contains(Expected("path", "路径"), result.Message);
    }

    private sealed class Output : MemoryStream
    {
        public int Reads { get; private set; }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Assert.Equal(8192, buffer.Length);
            return ValueTask.FromResult(++Reads > 4096 ? 0 : buffer.Length);
        }
    }

    [Fact]
    public async Task OutputIsDrainedWithFixedSpaceEvenWithoutNewlines()
    {
        using var output = new Output();
        await PackageProcess.DrainAsync(output, default);
        Assert.Equal(4097, output.Reads);
        await PackageProcess.DrainAsync(output, new CancellationToken(true));
        Assert.Equal(4097, output.Reads);
    }
}
