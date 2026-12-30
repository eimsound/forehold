using Forehold.Connections;
using Forehold.Runtime;
using Fuju;
using Fuju.Testing;
using Xunit;

namespace Forehold.Desktop.Tests.EngineUI;

public sealed partial class EngineUiTests
{
    SocketFixture Seed(bool native = false)
    {
        var profile = Profile.ForTarget(new SocketTarget(native ? SocketKind.Podman : SocketKind.Docker),
            Path.Combine(root.FullName, "engine.sock"), label: "本机开发环境");
        Files.Change(null, profile);
        return new(profile.LocalPath);
    }

    static void Connect(UITest ui, Shell shell)
    {
        ViewContainers(ui, shell);
        ui.RunUntil(() => shell.Page.Length == 1);
        ui.RunUntilIdle();
        Assert.True(shell.Engine!.Lease.ReadOnly);
        ui.Click(ui.FindByText("api-gateway"));
    }

    [Theory]
    [InlineData(false, "created", RuntimeAction.DeleteExited)]
    [InlineData(true, "configured", RuntimeAction.DeleteExited)]
    [InlineData(false, "running", RuntimeAction.DeleteForce)]
    [InlineData(true, "running", RuntimeAction.DeleteForce)]
    public void DirectDeleteWithoutModal(bool native, string state, RuntimeAction action)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var server = Seed(native);
        server.State = state;
        server.Managed = true;
        using var ui = Mount(out var shell);
        Assert.True(shell.Options.ConfirmChanges);
        shell.Options = shell.Options with { ConfirmChanges = false };
        Connect(ui, shell);
        if (state == "running") ui.Expect("write-Start").IsDisabled();
        else ui.Expect("write-Stop").IsDisabled();
        ui.Click($"write-{action}");
        ui.RunUntil(() => shell.Notice.Length > 0 && !shell.EngineSubmitting);
        ui.Expect("write-confirm").IsAbsent();
        Assert.Contains($"/{SocketFixture.Id}?force={(state == "running" ? "true" : "false")}&v=false", Assert.Single(server.Writes));
    }

    static void PreviewInput(UITest ui)
    {
        WaitFor(ui, "write-preview");
        ui.Click("write-preview");
    }

    [Theory]
    [InlineData(EngineSource.LocalDocker, EngineProvider.DockerDesktop)]
    [InlineData(EngineSource.LocalPodman, EngineProvider.PodmanMachine)]
    [InlineData(EngineSource.DockerContext, EngineProvider.Colima)]
    [InlineData(EngineSource.PodmanConnection, EngineProvider.Unknown)]
    public void SameSocketSharesInventoryAndReviewedOperations(EngineSource source, EngineProvider provider)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;
        var native = source is EngineSource.LocalPodman or EngineSource.PodmanConnection;
        using var server = Seed(native);
        var direct = Assert.Single(Files.Load());
        var vm = Profile.ForTarget(new DiscoveredTarget(source, "test-vm", "unix://" + direct.LocalPath,
            provider, EnginePrivilege.Unknown));
        Files.Change(null, vm);
        using var ui = Mount(out var shell);
        ui.Click($"profile-{direct.Id}");
        Connect(ui, shell);
        var first = shell.Engine!;
        var row = Assert.Single(shell.Page);
        WaitFor(ui, "write-Stop");
        WaitFor(ui, "open-terminal");
        ui.Press('l');
        WaitFor(ui, "log-live");

        ui.Click($"profile-{vm.Id}");
        ViewContainers(ui, shell);
        Assert.True(first.Lease.Lifetime.IsCancellationRequested);
        Assert.Empty(shell.LogTabs);
        Assert.NotSame(first, shell.Engine);
        ui.Expect("write-Stop").IsAbsent();
        ui.Expect("open-terminal").IsAbsent();
        ui.Expect("log-live").IsAbsent();
        var list = server.Requests.First(r => r.Contains("/containers/json?"));
        ui.RunUntil(() => shell.Page.Length == 1);
        Assert.Equal(first.Kind, shell.Engine!.Kind);
        Assert.Equal(first.Lease.Endpoint, shell.Engine.Lease.Endpoint);
        Assert.Equal(vm, shell.Engine.Lease.Profile);
        Assert.True(shell.Engine.Lease.ReadOnly);
        Assert.Equal(row.Id, Assert.Single(shell.Page).Id);
        Assert.Equal([list, list], server.Requests.Where(r => r.Contains("/containers/json?")));
        ui.Click(ui.FindByText("api-gateway"));
        ui.Press('l');
        WaitFor(ui, "log-live");
        var reader = shell.Engine;
        var prefix = native ? "/v5.0.0/libpod" : "/v1.45";
        var target = $"{prefix}/containers/{row.Id}";
        ConfirmReviewedStreams(ui, shell, server, target);

        ui.Click("write-Stop");
        WaitFor(ui, "write-confirm");
        Assert.DoesNotContain(server.Writes, r => r.Contains("/stop?"));
        ui.Click("write-confirm");
        WaitFor(ui, "write-result");
        ui.RunUntil(() => !shell.EngineSubmitting && !shell.Filtering);
        var suffix = native ? "timeout=10" : "t=10";
        Assert.Equal($"POST {target}/stop?{suffix}", Assert.Single(server.Writes, r => r.Contains("/stop?")));
        Assert.Equal("exited", Assert.Single(shell.Page).Container!.State);
        Assert.Same(reader, shell.Engine);
        Assert.True(reader.Lease.ReadOnly);
        if (!native)
        {
            Dismiss(ui);
            ChooseSection(ui, Section.Images);
            ui.RunUntil(() => shell.Page.FirstOrDefault()?.Id == SocketFixture.ImageId);
            ui.RunUntilIdle();
            ui.Click(ui.FindByText("public/api:v1"));
            WaitFor(ui, "write-Pull");
            WaitFor(ui, "write-Create");
            WaitFor(ui, "write-RemoveImage");
        }
    }

    [Theory]
    [InlineData("identity")]
    [InlineData("fingerprint")]
    public void UnverifiedReviewedSocketCannotAuthorizeOperations(string missing)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;
        var path = Path.Combine(root.FullName, "engine.sock");
        using var server = new SocketFixture(path);
        Files.Change(null, Profile.ForTarget(new DiscoveredTarget(EngineSource.DockerContext, "test-vm",
            "unix://" + path, EngineProvider.DockerDesktop, EnginePrivilege.Unknown)));
        using var ui = Mount(out var shell);
        ViewContainers(ui, shell);
        ui.RunUntil(() => shell.Page.Length == 1);
        ui.RunUntilIdle();
        ui.Click(ui.FindByText("api-gateway"));
        ui.Press('l');
        WaitFor(ui, "log-live");
        if (missing == "identity") server.Engine = "";
        else File.Move(path, path + ".removed");

        ui.RunUntil(() => shell.ActiveLog is { } tab && !tab.Busy.Value);
        ui.Click("log-live");
        ui.RunUntil(() => shell.ActiveLog!.Error.Value.Length > 0);
        ui.Expect("live-review").IsAbsent();
        ui.Click("open-terminal");
        ui.RunUntil(() => ui.FindAllContainingText(Expected("Unable to verify", "无法核实")).Count != 0);
        ui.Expect("terminal-preview").IsAbsent();
        Dismiss(ui);
        ui.Click("write-Stop");
        WaitFor(ui, "write-result");
        ui.Expect("write-preview").IsAbsent();
        Assert.DoesNotContain(server.Requests, r => r.Contains("follow=true"));
        Assert.Empty(server.Writes);
        Assert.True(shell.Engine!.Lease.ReadOnly);
    }

    [Theory]
    [InlineData(false, RuntimeAction.Stop, "running", "exited", "/stop?t=10")]
    [InlineData(true, RuntimeAction.Stop, "running", "exited", "/stop?timeout=10")]
    [InlineData(false, RuntimeAction.Start, "exited", "running", "/start")]
    [InlineData(true, RuntimeAction.Start, "stopped", "running", "/start")]
    [InlineData(false, RuntimeAction.Restart, "running", "running", "/restart?t=10")]
    [InlineData(true, RuntimeAction.Restart, "running", "running", "/restart?t=10")]
    [InlineData(false, RuntimeAction.DeleteExited, "exited", "", "?force=false&v=false")]
    [InlineData(true, RuntimeAction.DeleteExited, "exited", "", "?force=false&v=false")]
    public void IndependentSingleUseLifecycle(bool native, RuntimeAction action, string initial, string expected, string suffix)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var server = Seed(native);
        server.State = initial;
        using var ui = Mount(out var shell);
        Connect(ui, shell);
        var lease = shell.Engine!.Lease;
        Assert.Equal(native ? 2 : 3, server.Requests.Count);
        Assert.Equal(initial != "running",
            ui.FindByTestId("write-DeleteExited").IsEffectivelyEnabled);
        ui.Click($"write-{action}");
        WaitFor(ui, "write-confirm");
        Assert.NotEmpty(ui.FindAllContainingText(RuntimeClient.SocketFingerprint(lease.Endpoint)));
        Assert.NotEmpty(ui.FindAllContainingText("local-fixture"));
        if (native && action == RuntimeAction.Stop) Capture(ui, "engine-trust");
        WaitFor(ui, "write-confirm");
        Assert.Empty(server.Writes);
        Assert.NotEmpty(ui.FindAllContainingText($"{action} {SocketFixture.Id}"));
        if (!native && action == RuntimeAction.DeleteExited) Capture(ui, "engine-delete");
        ui.Click("write-confirm");
        WaitFor(ui, "write-result");
        ui.RunUntil(() => !shell.EngineSubmitting && !shell.Filtering);
        ui.Expect("write-confirm").IsAbsent();
        Assert.NotEmpty(ui.FindAllContainingText(Expected("Completed and inventory verified", "已完成并复核清单")));
        if (native && action == RuntimeAction.Stop) Capture(ui, "engine-result");
        var verb = expected == "" ? "DELETE" : "POST";
        var prefix = native ? "/v5.0.0/libpod" : "/v1.45";
        Assert.Equal($"{verb} {prefix}/containers/{SocketFixture.Id}{suffix}", Assert.Single(server.Writes));
        Assert.Same(lease, shell.Engine.Lease);
        Assert.True(lease.ReadOnly);
        Assert.Null(shell.Selected);
        if (expected == "") Assert.Empty(shell.Page);
        else Assert.Equal(expected, Assert.Single(shell.Page).Container!.State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RestartOfSameRunningContainerInvalidatesExecutionPin(bool beforePreview)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var server = Seed();
        using var ui = Mount(out var shell);
        Connect(ui, shell);
        ui.Click("tab-Evidence");
        ui.RunUntil(() => !shell.Inspecting);
        if (beforePreview) server.StartedAt = "2026-01-01T00:01:00Z";
        ui.Click("write-Stop");
        if (!beforePreview)
        {
            WaitFor(ui, "write-confirm");
            server.StartedAt = "2026-01-01T00:01:00Z";
            ui.Click("write-confirm");
        }
        WaitFor(ui, "write-result");
        ui.RunUntil(() => !shell.EngineSubmitting);
        ui.Expect("write-confirm").IsAbsent();
        Assert.Empty(server.Writes);
        Assert.Equal(beforePreview ? 2 : 4, server.Requests.Count(r =>
            r.EndsWith($"/containers/{SocketFixture.Id}/json")));
    }

    [Theory]
    [InlineData("stale")]
    [InlineData("identity")]
    [InlineData("socket")]
    [InlineData("dismiss")]
    [InlineData("close")]
    [InlineData("unknown")]
    public void LeaseAndOutcomeFences(string change)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var server = Seed();
        using var ui = Mount(out var shell);
        Connect(ui, shell);
        ui.Click("write-Stop");
        {
            WaitFor(ui, "write-confirm");
            switch (change)
            {
                case "socket":
                    File.Move(shell.Engine!.Lease.Endpoint, Path.Combine(root.FullName, "old.sock"));
                    using (var replacement = new SocketFixture(shell.Engine.Lease.Endpoint))
                    {
                        ui.Click("write-confirm");
                        WaitFor(ui, "write-result");
                        Assert.Empty(server.Writes);
                        Assert.Empty(replacement.Requests);
                        Assert.Null(shell.Engine);
                    }
                    return;
                case "identity": server.Engine = "other"; break;
                case "stale": server.State = "exited"; break;
                case "unknown": server.WriteError = 500; break;
                case "dismiss":
                    Dismiss(ui);
                    RetireOnlyWorkspace(ui);
                    Assert.Empty(server.Writes);
                    return;
                case "close":
                    var lease = shell.Engine!.Lease;
                    Assert.True(ui.Await(AppWindow.Of(shell).Close()));
                    Assert.True(lease.Lifetime.IsCancellationRequested);
                    Assert.Empty(server.Writes);
                    return;
            }
            ui.Click("write-confirm");
        }
        WaitFor(ui, "write-result");
        ui.RunUntil(() => !shell.EngineSubmitting);
        Assert.Empty(ui.FindAllContainingText("private-engine-error"));
        if (change == "unknown")
        {
            Assert.Single(server.Writes);
            Assert.NotEmpty(ui.FindAllContainingText(Expected("Unknown outcome", "结果未知")));
            Assert.EndsWith("/containers/json?all=true", server.Requests.Last());
        }
        else Assert.Empty(server.Writes);
    }

    [Fact]
    public void DismissedPlanDoesNotBlockImmediateNewReview()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var server = Seed();
        using var ui = Mount(out var shell);
        Connect(ui, shell);
        ui.Click("write-Stop");
        WaitFor(ui, "write-confirm");
        var previous = ui.FindByTestId("write-confirm");
        ui.Hover("write-confirm");
        ui.RunAnimations();
        ui.Expect("write-confirm").IsVisible().IsEnabled();
        ui.Expect("write-close").IsVisible();
        Capture(ui, "write-hover");
        ui.Press(Key.Escape);
        ui.Click("write-Restart");
        Assert.False(previous.IsMounted);
        ui.RunAnimations();
        Assert.NotEmpty(ui.FindAllContainingText(Expected("Docker · Restart", "Docker · 重启")));
        WaitFor(ui, "write-confirm");
        Assert.NotEmpty(ui.FindAllContainingText($"Restart {SocketFixture.Id}"));
        Assert.Empty(server.Writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DismissedWriteReportsDuringExitAnimation(bool changedIdentity)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var server = Seed();
        server.HoldWrite = true;
        using var ui = Mount(out var shell);
        Connect(ui, shell);
        ui.Click("write-Stop");
        WaitFor(ui, "write-confirm");
        ui.Click("write-confirm");
        // The indeterminate ring keeps animating until the server responds.
        ui.RunUntil(() => ui.FindAll(n => n.TestIdentifier == "write-cancel").Count != 0);
        ui.RunUntil(() => server.State == "exited");
        if (changedIdentity) server.Engine = "replacement";
        ui.Press(Key.Escape);
        Assert.True(shell.EngineSubmitting);
        server.Release.SetResult();
        ui.RunUntil(() => !shell.EngineSubmitting && !shell.Filtering);
        Assert.Contains(Expected("Stop", "停止"), shell.Notice);
        Assert.Single(server.Writes);
        if (changedIdentity)
        {
            Assert.Contains(Expected("Disconnected", "已断开"), shell.Notice);
            Assert.Null(shell.Engine);
        }
        else
        {
            Assert.Equal("exited", Assert.Single(shell.Page).Container!.State);
            Assert.Contains("本机开发环境", shell.Notice);
        }
        ui.RunAnimations();
        Assert.Contains(Expected("Stop", "停止"), shell.Notice);
        if (!changedIdentity) Capture(ui, "engine-dismissed");
    }

    static void PreviewImageAction(UITest ui, Shell shell, bool pull)
    {
        Connect(ui, shell);
        ChooseSection(ui, Section.Images);
        ui.RunUntil(() => shell.Page.FirstOrDefault()?.Id == SocketFixture.ImageId);
        ui.RunUntilIdle();
        if (!pull) ui.Click(ui.FindByText("public/api:v1"));
        ui.Click(pull ? "write-Pull" : "write-Create");
        WaitFor(ui, "write-input");
        ui.Type("write-input", pull ? "public/api" : "new-app");
        if (pull) ui.Type("write-tag", "v1");
        PreviewInput(ui);
        WaitFor(ui, "write-confirm");
    }

    [Theory]
    [InlineData(0, "Rejected", "已拒绝", false)]
    [InlineData(409, "Engine returned an error", "引擎返回错误", false)]
    [InlineData(500, "Unknown outcome", "结果未知", true)]
    public void CreateReconcilesTheAppropriateInventory(int error, string english, string outcome, bool containers)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var server = Seed();
        using var ui = Mount(out var shell);
        PreviewImageAction(ui, shell, false);
        server.MissingImage = error == 0;
        server.WriteError = error;
        ui.Click("write-confirm");
        WaitFor(ui, "write-result");
        ui.RunUntil(() => !shell.Loading && !shell.Filtering && !shell.EngineSubmitting);
        Assert.NotEmpty(ui.FindAllContainingText(Expected(english, outcome)));
        Assert.Equal(containers ? Section.Containers : Section.Images, shell.Area);
        Assert.EndsWith(containers ? "/containers/json?all=true" : "/images/json?all=true", server.Requests.Last());
        Assert.Equal(error == 0 ? 0 : 1, server.Writes.Count());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DockerImageAction(bool pull)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var server = Seed();
        using var ui = Mount(out var shell);
        PreviewImageAction(ui, shell, pull);
        Assert.Empty(server.Writes);
        if (!pull) Capture(ui, "engine-create");
        ui.Click("write-confirm");
        WaitFor(ui, "write-result");
        ui.RunUntil(() => !shell.Loading && !shell.Filtering && !shell.EngineSubmitting);
        Assert.Equal(pull ? "POST /v1.45/images/create?fromImage=public%2Fapi&tag=v1" :
            "POST /v1.45/containers/create?name=new-app", Assert.Single(server.Writes));
        if (pull) Assert.NotEmpty(ui.FindAllContainingText(Expected("Completed and inventory verified", "已完成并复核清单")));
        else
        {
            Assert.NotEmpty(ui.FindAllContainingText(Expected("Partially completed", "部分完成")));
            Assert.Empty(ui.FindAllContainingText("private warning"));
            Assert.Contains(SocketFixture.ImageId, server.Created);
            Assert.Equal("created", Assert.Single(shell.Page).Container!.State);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CancellationAfterDispatchCannotUndoTheWrite(bool switchProfile)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var server = Seed();
        server.HoldWrite = true;
        var next = Profile.ForTarget(new SocketTarget(SocketKind.Docker), Path.Combine(root.FullName, "unused.sock"), label: "other");
        Files.Change(null, next);
        using var ui = Mount(out var shell);
        Connect(ui, shell);
        var lease = shell.Engine!.Lease;
        ui.Click("write-Stop");
        WaitFor(ui, "write-confirm");
        ui.Click("write-confirm");
        // The indeterminate ring keeps animating until the server responds.
        ui.RunUntil(() => ui.FindAll(n => n.TestIdentifier == "write-cancel").Count != 0);
        ui.RunUntil(() => server.State == "exited");
        if (switchProfile)
        {
            Dismiss(ui);
            ui.Click($"profile-{next.Id}");
        }
        else ui.Click("write-cancel");
        server.Release.SetResult();
        ui.RunUntil(() => !shell.EngineSubmitting && !shell.Filtering);
        Assert.Single(server.Writes);
        if (switchProfile)
        {
            Assert.True(lease.Lifetime.IsCancellationRequested);
            Assert.Equal(next, shell.Target);
            Assert.Null(shell.Engine);
            Assert.Empty(shell.Page);
            Assert.Empty(shell.Notice);
        }
        else
        {
            WaitFor(ui, "write-result");
            Assert.Equal("exited", Assert.Single(shell.Page).Container!.State);
        }
    }

    [Fact]
    public void InlineStopReviewsExactRowBeforeAnyWrite()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var server = Seed();
        using var ui = Mount(out var shell);
        ViewContainers(ui, shell);
        Assert.Null(shell.Selected);
        ui.Click("inline-Stop");
        WaitFor(ui, "write-confirm");
        Assert.Equal(SocketFixture.Id, shell.Selected?.Id);
        Assert.Empty(server.Writes);
        Dismiss(ui);
        Assert.Empty(server.Writes);
    }
}
