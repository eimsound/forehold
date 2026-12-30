using Forehold.Clusters;
using Forehold.Connections;
using Forehold.Desktop.Cluster;
using Fuju.Testing;
using Xunit;

namespace Forehold.Desktop.Tests.ClusterUI;

public sealed partial class Interactions
{
    [Fact]
    public void LocalPortRequiresEmptyOrDecimalTcpPort()
    {
        Assert.Equal(0u, Shell.ParseLocalPort(""));
        Assert.Equal(1u, Shell.ParseLocalPort("1"));
        Assert.Equal(65535u, Shell.ParseLocalPort("65535"));
        foreach (var value in new[] { "0", "00000", "-1", "+1", " ", " 80", "80 ", "80\0", "８０", "1.5",
            "1e3", "65536", "100000", "4294967296", "127.0.0.1:80", "[::1]:80" })
            Assert.Null(Shell.ParseLocalPort(value));
    }

    static void OpenForward(UITest ui, Shell s, Fixture io)
    {
        s.ActivateBrowser(new ClusterBrowser(io, new(Forward: true), null, TimeProvider.System), "demo");
        ui.RunUntilIdle();
        ChooseKind(ui, "Service");
        Idle(ui, s);
        ui.Click(ui.FindByText("test-00000"));
        ui.Click("k-Forward");
        ui.Type("parameter", "80");
    }

    [Fact]
    public void ForwardShowsExactChoiceAndLocalBindingBeforeStartingOnce()
    {
        using var session = new Session();
        var io = Transport(session);
        Choice? first = null;
        io.Resolve = (source, port) =>
        {
            var reply = new Reply { State = State.Ok };
            for (int i = 0; i < 1000; ++i)
                reply.Choices.Add(new Choice
                {
                    Source = source, Port = port, Remote = 8080,
                    Pod = new() { Namespace = "demo", Kind = "Pod", Name = $"app-{i}", Uid = $"pod-{i}" },
                    Evidence = new() { Namespace = "demo", Kind = "EndpointSlice", Name = "backends", Uid = "slice-id" }
                });
            first = reply.Choices[0];
            return reply;
        };
        using var ui = Mount(out var s);
        OpenForward(ui, s, io);
        ui.Window.Resize(new Fuju.Size(800, 560), 1);
        ui.RunUntilIdle();
        ui.Type("local-port", "655350");
        ui.Expect("preview-action").IsDisabled();
        Assert.NotEmpty(ui.FindAllContainingText("65535"));
        Assert.Equal((1, 0, 0), (io.Reads, io.Resolves, io.Starts));
        ui.Press(Fuju.Key.Backspace);
        ui.Click("preview-action");
        Wait(ui, () => !s.Inspecting);
        Assert.Equal(1000, s.Targets.Count);
        ui.Expect("forward-target-count").IsVisible();
        var buttons = ui.FindAll(n => n.TestIdentifier == "start-forward");
        Assert.InRange(buttons.Count, 1, 30);
        Assert.NotEmpty(ui.FindAllContainingText("127.0.0.1:65535"));
        Assert.NotEmpty(ui.FindAllContainingText($"Service demo/test-00000 · UID uid-0 · {UiText.Words.Port} 80"));
        Assert.NotEmpty(ui.FindAllContainingText($"Pod demo/app-0 · UID pod-0 · {UiText.Words.RemotePort} 8080"));
        Assert.NotEmpty(ui.FindAllContainingText("EndpointSlice demo/backends · UID slice-id"));
        Assert.Equal((1, 1, 0), (io.Reads, io.Resolves, io.Starts));
        Shot(ui, "local-forward");
        ui.Click(buttons.First());
        Wait(ui, () => !s.Dispatching);
        Assert.Same(first, io.Started!.Value.Target);
        Assert.Equal(65535u, io.Started.Value.Local);
        var handle = Assert.Single(s.Forwards);
        Assert.Equal(("127.0.0.1", 65535u, 8080u), (handle.Address, handle.LocalPort, handle.Target.Remote));
        Assert.Empty(s.Targets);
        ui.Expect("forward-target-count").IsAbsent();
        Assert.Empty(s.LocalPortText);
        Assert.Equal((1, 1, 1, 0), (io.Reads, io.Resolves, io.Starts, io.Stops));
    }

    [Fact]
    public void ForwardEditsAndDismissalRetireChoicesWithoutCalls()
    {
        using var session = new Session();
        var io = Transport(session);
        io.Respond = _ => Task.FromResult(Rows(
            new Row { Name = "test-00000", Namespace = "demo", Uid = "one", Revision = "1" },
            new Row { Name = "second", Namespace = "demo", Uid = "two", Revision = "2" }));
        using var ui = Mount(out var s);
        OpenForward(ui, s, io);
        ui.Type("local-port", "1");
        ui.Click("preview-action");
        Wait(ui, () => !s.Inspecting);
        var original = Assert.Single(s.Targets);
        ui.Type("local-port", "2");
        Assert.Empty(s.Targets);
        ui.Expect("start-forward").IsAbsent();
        Assert.Equal((1, 1, 0), (io.Reads, io.Resolves, io.Starts));
        ui.Click("preview-action");
        Wait(ui, () => !s.Inspecting);
        Assert.NotSame(original, Assert.Single(s.Targets));
        ui.Type("parameter", "1");
        Assert.Empty(s.Targets);
        ui.Click(ui.FindByText("second"));
        Assert.Empty(s.LocalPortText);
        ui.Click("k-Forward");
        ui.Type("local-port", "9000");
        ui.Click("k-close");
        Assert.Empty(s.LocalPortText);
        ui.Click(ui.FindByText("test-00000"));
        ui.Click("k-Forward");
        ui.Type("local-port", "8081");
        ui.Click("nav-overview");
        Assert.Empty(s.LocalPortText);
        Assert.Equal((1, 2, 0), (io.Reads, io.Resolves, io.Starts));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ForwardNeverRetriesOrPublishesAfterLeaseLoss(bool revoke)
    {
        using var session = new Session();
        var io = Transport(session);
        var reply = new TaskCompletionSource<Reply>(TaskCreationOptions.RunContinuationsAsynchronously);
        io.StartReply = reply.Task;
        using var ui = Mount(out var s);
        OpenForward(ui, s, io);
        ui.Type("local-port", "9000");
        ui.Click("preview-action");
        Wait(ui, () => !s.Inspecting);
        ui.Click("start-forward");
        Wait(ui, () => io.Starts == 1);
        if (revoke)
        {
            session.Invalidate(io.Lease);
            Wait(ui, () => s.Browser == null);
            reply.SetResult(new Reply { State = State.Ok, Address = "127.0.0.1", LocalPort = 9000, Token = "late" });
        }
        else reply.SetResult(new Reply { State = State.Unavailable });
        Wait(ui, () => !s.Dispatching);
        Assert.Empty(s.Forwards);
        Assert.Empty(s.Targets);
        Assert.Empty(s.LocalPortText);
        Assert.Equal((1, 1, 1, 0), (io.Reads, io.Resolves, io.Starts, io.Stops));
    }
}
