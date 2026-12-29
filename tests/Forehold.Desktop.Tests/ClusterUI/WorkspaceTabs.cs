using Forehold.Connections;
using Forehold.Desktop.Cluster;
using Fuju;
using Xunit;

namespace Forehold.Desktop.Tests.ClusterUI;

public sealed partial class Interactions
{
    [Fact]
    public void WorkspaceTabsPaletteActivatesCachedPodWithoutTransferringApproval()
    {
        using var session = new Session();
        var io = Transport(session);
        io.Respond = _ => Task.FromResult(Rows(Item("worker")));
        using var ui = Mount(out var owner);
        var browser = new ClusterBrowser(io, default, null, TimeProvider.System);
        owner.ActivateBrowser(browser, "demo");
        ui.RunUntilIdle();
        ui.Click("nav-Pod");
        ui.Click("use-ns");
        Idle(ui, owner);
        var pod = Assert.Single(owner.KPage);
        ui.Click("workspace-open");
        ui.RunUntilIdle();
        var other = owner.LiveWorkspaces.Single(s => s.IsActiveWorkspace);
        Assert.True(ui.Within(owner).FindByTestId("k-refresh").InvokeClick());
        Search(ui, pod.Uid);
        ui.Press(Key.Enter);
        ui.RunUntilIdle();
        Assert.True(owner.IsActiveWorkspace);
        Assert.Same(pod, owner.CurrentItem);
        Assert.Same(browser, owner.Browser);
        Assert.Null(owner.DetailResult);
        Assert.Null(other.Browser);
        Assert.Null(other.Review);
        Assert.Null(other.CurrentItem);
        io.Lease.ThrowIfExpired();

        ui.Click("workspace-2");
        Search(ui, pod.Uid);
        session.Invalidate(io.Lease);
        Wait(ui, () => owner.Browser == null);
        ui.Press(Key.Enter);
        ui.RunUntilIdle();
        Assert.True(other.IsActiveWorkspace);
        Assert.Equal(Surface.Commands, other.Screen);
        Assert.NotEmpty(ui.FindAllContainingText(Expected("expired or unavailable", "已过期或不可用")));
        Assert.Null(other.Browser);
        Assert.Equal(1, io.Reads);
        Assert.Equal(0, io.Tails + io.Confirms + io.Stops);
    }

    [Fact]
    public void WorkspaceTabsAllowAliasAndAvatarEditWhileAnotherOwnerForwards()
    {
        var p = Profile.ForTarget(new KubeconfigTarget(), Path.Combine(dir.FullName, "fixture"), "dev");
        Files.Change(null, p);
        using var session = new Session();
        var io = new Fixture(session.Activate(p, "fixture", "dev", "pin", false));
        using var ui = Mount(out var first);
        first.ActivateBrowser(ClusterBrowser.CreateDirect(io, TimeProvider.System), "");
        var pod = new ObjectIdentity("Pod", "demo", "app", "uid");
        var handle = new ForwardHandle(new(pod, 80, pod, 8080, null),
            new() { Address = "127.0.0.1", LocalPort = 21456, Token = "stop" }, io.Lease.Generation);
        first.Forwards = [handle];
        ui.RunUntilIdle();
        ui.Click("workspace-open");
        var second = first.LiveWorkspaces.Single(s => s.IsActiveWorkspace);
        ui.Click(ui.Within(second).FindByTestId("manage"));
        ui.Type("cluster-name", "renamed");
        ui.Click("cluster-production");
        ui.Click("mode-Icon");
        ui.Click("choose-Cloud");
        ui.Click("save");
        Wait(ui, () => !second.Saving);
        Assert.Empty(second.FormError);
        var stored = Files;
        var updated = Assert.Single(stored.Load());
        Assert.Equal("renamed", updated.Label);
        Assert.True(updated.Production);
        Assert.Equal(updated, first.Target);
        Assert.Equal(updated, second.Target);
        Assert.Equal(AvatarIcon.Cloud, stored.AvatarFor(p.Id).Icon);
        Assert.Same(io.Lease, first.Browser!.Lease);
        Assert.False(io.Lease.Lifetime.IsCancellationRequested);
        Assert.Same(handle, Assert.Single(first.Forwards));
        Assert.Equal(0, io.Reads);
        Assert.Equal(0, io.Stops);
    }

    [Fact]
    public void WorkspaceTabsRequireForwardApprovalEvenWhenOwnerIsInactive()
    {
        var p = Profile.ForTarget(new KubeconfigTarget(), Path.Combine(dir.FullName, "fixture"), "dev");
        Files.Change(null, p);
        using var session = new Session();
        var io = new Fixture(session.Activate(p, "fixture", "dev", "pin", false));
        using var ui = Mount(out var first);
        var browser = ClusterBrowser.CreateDirect(io, TimeProvider.System);
        first.ActivateBrowser(browser, "");
        var pod = new ObjectIdentity("Pod", "demo", "app", "uid");
        var handle = new ForwardHandle(new(pod, 80, pod, 8080, null),
            new() { Address = "127.0.0.1", LocalPort = 21456, Token = "stop" }, io.Lease.Generation);
        first.Forwards = [handle];
        ui.RunUntilIdle();
        ui.Click("workspace-open");
        var second = first.LiveWorkspaces.Single(s => s != first);
        Assert.Empty(second.Forwards);
        Assert.Null(second.Browser);
        Assert.True(second.ActivateWorkspace(first));
        ui.RunUntilIdle();
        Assert.Same(browser, first.Browser);
        Assert.Same(handle, Assert.Single(first.Forwards));
        ui.Click("workspace-2");
        var close = AppWindow.Of(second).Close();
        ui.RunUntilIdle();
        Assert.False(close.IsCompleted);
        ui.Press(Key.Escape);
        Assert.False(ui.Await(close));
        ui.RunAnimations();
        Assert.Equal(0, io.Stops);
        Assert.True(first.IsMounted);
        ui.Click("workspace-close-1");
        ui.RunAnimations();
        ui.Click(ui.FindByText(Expected("Stop and continue", "停止并继续")));
        Wait(ui, () => !first.IsMounted);
        Assert.Equal(1, io.Stops);
        Assert.Equal(0, io.Reads);
        Assert.True(second.IsActiveWorkspace);
        Assert.Null(first.Browser);
    }
}
