using Forehold.Connections;
using Forehold.Runtime;
using Fuju;
using Fuju.Testing;
using Xunit;

namespace Forehold.Desktop.Tests.EngineUI;

public sealed partial class EngineUiTests
{
    // Exercise the same dialog with a restricted host. The socket fixture supplies
    // inventory only. No review, preview or confirmation may reach it.
    sealed class WriteGateway(RuntimeAction allowed, string scenario) : IEngineWrite
    {
        readonly Session owner = new();
        SessionLease reader = null!;
        internal TaskCompletionSource<WritePin>? PendingReview;
        internal int Reviews, Discards, Confirms, Checks;
        internal WriteInput? Input;
        internal ResourceRow? Selection;
        internal CancellationToken Lifetime;
        public SessionLease? CurrentWriter => scenario == "pin" ? owner.Current : reader;

        internal EngineWriteHost Bind(SessionLease lease) =>
            new(lease, EngineKind.Docker, WriteVerification.SocketFields, ProfileNameLimit: 80,
                RequiresStableDetail: false, ConfigureCreate: scenario == "options",
                action => action == allowed, (action, row) =>
                {
                    Assert.Equal(allowed, action);
                    reader = lease;
                    Selection = row;
                    return this;
                });

        public Task<WritePin> ReviewAsync(CancellationToken token)
        {
            Reviews++;
            Lifetime = token;
            return PendingReview?.Task ?? Task.FromResult(new WritePin("docker/gateway", "socket-pin"));
        }

        public Task<WritePreview> PreviewAsync(WriteInput input, CancellationToken token)
        {
            Input = input;
            if (scenario == "denied") throw new UnauthorizedAccessException();
            var writer = owner.Activate(reader.Profile, reader.Endpoint, "docker/gateway",
                scenario == "pin" ? "replaced" : "socket-pin", false);
            var target = input is WriteInput.Create create ? create.Name : Selection!.Id;
            return Task.FromResult(new WritePreview(scenario == "generation" ? Guid.NewGuid() : reader.Generation,
                scenario == "action" ? RuntimeAction.DeleteExited : allowed, scenario == "target" ? "replacement" : scenario == "unsafe" ? "target\nspoof" : target,
                scenario == "unsafe" ? "preview\nspoof" : "reviewed operation",
                DateTimeOffset.UtcNow.AddSeconds(scenario == "expired" ? -1 : 60)));
        }

        public Task<WriteResult> ConfirmAsync(Func<bool> current, CancellationToken token)
        {
            if (!current() || Lifetime != token) return Task.FromResult(new WriteResult(WriteState.Rejected));
            Confirms++;
            throw new IOException("private transport failure");
        }

        public Task DiscardAsync()
        {
            Discards++;
            owner.Dispose();
            return Task.CompletedTask;
        }

        public Task VerifyReaderAsync()
        {
            Checks++;
            return Task.CompletedTask;
        }
    }

    UITest MountGateway(WriteGateway gateway, out Shell shell)
    {
        var app = shell = new Shell(Files, null, null, Language) { WriteHostFactory = gateway.Bind };
        var ui = UITest.Mount(new Window("Fixture", new Size(1320, 820), () => app),
            new TestOptions { ImageDecoder = new Fuju.Imaging.PngDecoder() });
        ui.RunUntil(() => app.Ready);
        return ui;
    }

    [Fact]
    public void DirectWriteDisablesButtonDuringIdentification()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var server = Seed();
        var gateway = new WriteGateway(RuntimeAction.Stop, "denied") { PendingReview = new() };
        using var ui = MountGateway(gateway, out var shell);
        Connect(ui, shell);
        shell.Options = shell.Options with { ConfirmChanges = false };
        ui.Click("write-Stop");
        ui.RunUntilIdle();
        Assert.Equal(1, gateway.Reviews);
        ui.Expect("write-Stop").IsDisabled();
        gateway.PendingReview.SetResult(new("docker/gateway", "socket-pin"));
        ui.RunUntil(() => gateway.Discards == 1);
        ui.RunUntilIdle();
        ui.Expect("write-Stop").IsEnabled();
        Assert.Equal(0, gateway.Confirms);
    }

    [Theory]
    [InlineData("action")]
    [InlineData("target")]
    [InlineData("generation")]
    [InlineData("pin")]
    [InlineData("expired")]
    [InlineData("unsafe")]
    [InlineData("denied")]
    [InlineData("dismiss")]
    [InlineData("lost")]
    public void RestrictedHostUsesOneReviewAndFailsClosed(string scenario)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var server = Seed();
        var gateway = new WriteGateway(RuntimeAction.Stop, scenario);
        using var ui = MountGateway(gateway, out var shell);
        Connect(ui, shell);
        var reads = server.Requests.Count;
        Assert.False(ui.FindByTestId("write-Restart").IsEffectivelyEnabled);
        ui.Click("write-Stop");
        ui.RunUntil(() => gateway.Input != null);
        Assert.Same(shell.Selected, gateway.Selection);
        Assert.Equal(RuntimeAction.Stop, Assert.IsType<WriteInput.Container>(gateway.Input).Action);
        if (scenario is "dismiss" or "lost")
        {
            WaitFor(ui, "write-confirm");
            Assert.Equal(reads, server.Requests.Count);
            if (scenario == "dismiss") Dismiss(ui);
            else
            {
                ui.Click("write-confirm");
                WaitFor(ui, "write-result");
                ui.RunUntil(() => !shell.EngineSubmitting);
                Assert.NotEmpty(ui.FindAllContainingText(Expected("Unknown outcome", "结果未知")));
                Assert.Empty(ui.FindAllContainingText("private transport failure"));
            }
        }
        else
        {
            WaitFor(ui, "write-result");
            Assert.Empty(ui.FindAllContainingText("spoof"));
            Assert.NotEmpty(ui.FindAllContainingText(UiText.Words.NoWriteSubmitted));
        }
        ui.Expect("write-confirm").IsAbsent();
        Assert.Equal(1, gateway.Reviews);
        Assert.Equal(1, gateway.Discards);
        Assert.True(gateway.Lifetime.IsCancellationRequested);
        Assert.Equal(scenario == "lost" ? 1 : 0, gateway.Confirms);
        Assert.Equal(gateway.Confirms, gateway.Checks);
        if (scenario != "lost") Assert.Equal(reads, server.Requests.Count);
        Assert.Empty(server.Writes);
    }

    [Theory]
    [InlineData("name")]
    [InlineData("options")]
    public void CreateRespectsHostInputScope(string scope)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var server = Seed();
        var gateway = new WriteGateway(RuntimeAction.Create, scope);
        using var ui = MountGateway(gateway, out var shell);
        SelectImage(ui, shell);
        var host = gateway.Bind(shell.Engine!.Lease);
        Assert.False(host.Allows(RuntimeAction.Pull));
        Assert.False(host.Allows(RuntimeAction.RemoveImage));
        var reads = server.Requests.Count;
        ui.Click("write-Create");
        WaitFor(ui, "write-input");
        ui.Type("write-input", "demo");
        if (scope == "options")
        {
            ui.Click("write-options");
            ui.RunAnimations();
            WaitFor(ui, "write-env");
            ui.Type("write-env", "MODE=test");
        }
        else ui.Expect("write-options").IsAbsent();
        PreviewInput(ui);
        WaitFor(ui, "write-confirm");
        var create = Assert.IsType<WriteInput.Create>(gateway.Input);
        Assert.Equal("demo", create.Name);
        if (scope == "options")
        {
            Assert.Equal(SocketFixture.ImageId, create.Options!.ImageId);
            Assert.Equal("test", create.Options.Environment["MODE"]);
            Assert.False(create.Options.Start);
        }
        else Assert.Null(create.Options);
        var options = new CreateOptions("demo", SocketFixture.ImageId, [], new Dictionary<string, string>(),
            new Dictionary<int, int>(), new Dictionary<string, string>());
        void Authorize(CreateOptions value) =>
            host.AuthorizedTarget(RuntimeAction.Create, shell.Selected, new WriteInput.Create("demo", value));
        if (scope == "name") Assert.Throws<UnauthorizedAccessException>(() => Authorize(options));
        if (scope == "options") Authorize(options with { Start = true });
        else Assert.Throws<UnauthorizedAccessException>(() => Authorize(options with { Start = true }));
        Assert.Throws<UnauthorizedAccessException>(() => Authorize(options with { ImageId = "replacement" }));
        Dismiss(ui);
        Assert.Equal(1, gateway.Discards);
        Assert.Equal(0, gateway.Confirms);
        Assert.Equal(reads, server.Requests.Count);
    }
}
