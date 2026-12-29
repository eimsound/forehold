using Forehold.Projects;
using Fuju.Testing;
using Xunit;
using static Forehold.Desktop.Shell;

namespace Forehold.Desktop.Tests;

public sealed partial class DialogTests
{
    // A configured file with deliberately late completions, even after cancellation.
    sealed class ConfiguredHost : IComposeHost, IComposeTestPreparation
    {
        internal ComposeCapabilities Grants = new(false, false, [Operation.Start]);
        internal readonly TaskCompletionSource Prepared = new();
        internal readonly TaskCompletionSource Previewed = new();
        internal readonly TaskCompletionSource<ActionOutcome> Submitted = new();
        internal readonly CancellationTokenSource Writer = new();
        internal CancellationToken Pending;
        internal int Saves, Preparations, Tests, Confirmations, Disposals;
        internal bool HoldingWriter, SaveUnconfirmed;
        internal static readonly ReplicaInfo Target = new("one", "web", "web-1", "running", null);

        public bool Current => Disposals == 0;
        public CancellationToken WriterLifetime => Writer.Token;

        public Task<ComposeReview> VerifyAsync(string project, ComposePaths? paths, CancellationToken token)
        {
            Assert.Null(paths);
            Assert.Equal("store", project);
            return Task.FromResult<ComposeReview>(new ComposeReview("configured", "binding", Grants));
        }

        public Task<ComposeBaseline> OpenAsync(CancellationToken token) =>
            Task.FromResult(new ComposeBaseline("store.yml", Original));

        public Task<ComposeBaseline> SaveAsync(string text, CancellationToken token)
        {
            Saves++;
            if (SaveUnconfirmed) throw new IOException();
            return Task.FromResult(new ComposeBaseline("store.yml", text));
        }

        public Task PrepareAsync(string text, CancellationToken token)
        {
            Preparations++;
            Pending = token;
            return Prepared.Task;
        }

        public Task<int> TestAsync(string text, CancellationToken token)
        {
            Tests++;
            return Task.FromResult(0);
        }

        public async Task<ActionPreview?> PreviewAction(Choice choice, CancellationToken token)
        {
            Pending = token;
            HoldingWriter = true;
            await Previewed.Task;
            return new(choice, "ticket", "generation", DateTimeOffset.UtcNow.AddMinutes(1), [Target]);
        }

        public Task<ActionOutcome> ConfirmAction(ActionPreview plan, CancellationToken token)
        {
            Pending = token;
            Confirmations++;
            return Submitted.Task;
        }

        public void ReleaseWriter() => HoldingWriter = false;
        public void Reset() => ReleaseWriter();
        public void Dispose() { Disposals++; Writer.Dispose(); }
        public ComposeFailure Describe(Exception error, bool actions) => new(error.GetType().Name, error is IOException);
        public Task<bool> ExportAsync(string name, string text, Func<bool> current, CancellationToken token) =>
            throw new NotSupportedException();
    }

    static ComposeDialog OpenConfigured(UITest ui, ConfiguredHost host)
    {
        var shell = ui.Find<Shell>();
        ui.RunUntil(() => shell.Ready);
        ui.Click("connect");
        ui.RunUntil(() => !shell.Connecting && !shell.Loading && !shell.Filtering);
        ui.Click("nav-Projects");
        ui.RunUntil(() => !shell.Loading && !shell.Filtering);
        ui.Click(ui.FindByText("store"));
        shell.ComposeFactory = (_, _) => host;
        ui.Click("compose-editor");
        ui.RunUntilIdle();
        var dialog = ui.Find<ComposeDialog>();
        ui.Expect("yaml-file").IsAbsent();
        ui.Type("yaml-project", "store");
        ui.Click("yaml-verify");
        Wait(ui, dialog);
        ui.Click("yaml-open");
        Wait(ui, dialog);
        ui.Expect("compose-deploy").IsAbsent();
        return dialog;
    }

    [Fact]
    public void DeniedCapabilitiesPreventDispatchEvenThroughShortcuts()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var ui = Mount();
        var host = new ConfiguredHost { Grants = new(false, false, []) };
        var dialog = OpenConfigured(ui, host);
        ui.Expect("compose-actions").IsDisabled();
        ui.Type("yaml-code", "# edit");
        ui.Expect("yaml-save").IsDisabled();
        ui.Expect("yaml-test").IsDisabled();
        ui.PressShortcut('s');
        ui.FindByTestId("yaml-test").InvokeClick();
        Assert.True(dialog.Dirty);
        Assert.Equal((0, 0, 0), (host.Saves, host.Preparations, host.Tests));
        ui.Click("yaml-close");
        ui.Click("yaml-discard");
        Assert.Equal(1, host.Disposals);
        Assert.False(ui.Find<Shell>().Saving);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LateTestPreparationCannotApproveChangedDraftOrSelection(bool selection)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var ui = Mount();
        var host = new ConfiguredHost { Grants = new(false, true, []) };
        var dialog = OpenConfigured(ui, host);
        ui.Click("yaml-test");
        Assert.Equal(1, host.Preparations);
        if (selection)
        {
            ui.Find<Shell>().Selected = null;
            ui.RunUntil(() => host.Pending.IsCancellationRequested);
        }
        else dialog.Draft.Insert(0, "# edit");
        host.Prepared.SetResult();
        Wait(ui, dialog, !selection);
        ui.Expect("yaml-run").IsAbsent();
        Assert.Equal(0, host.Tests);
        Assert.Empty(dialog.Message);
    }

    [Fact]
    public void UnconfirmedSavePreservesDraftAndBlocksFurtherDispatch()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var ui = Mount();
        var host = new ConfiguredHost { Grants = new(true, true, [Operation.Start]), SaveUnconfirmed = true };
        var dialog = OpenConfigured(ui, host);
        ui.Type("yaml-code", "# edit");
        var draft = dialog.Draft.Text;
        ui.Click("yaml-save");
        Wait(ui, dialog, false);
        Assert.True(dialog.Blocked && dialog.Dirty);
        Assert.Equal(draft, dialog.Draft.Text);
        ui.PressShortcut('s');
        ui.Expect("yaml-test").IsDisabled();
        ui.Expect("compose-actions").IsDisabled();
        Assert.Equal(1, host.Saves);
    }

    [Fact]
    public void ClosingDuringPreparationCancelsAndDisposesOnce()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var ui = Mount();
        var host = new ConfiguredHost { Grants = new(false, true, []) };
        var dialog = OpenConfigured(ui, host);
        ui.Click("yaml-test");
        ui.Click("yaml-close");
        Assert.True(host.Pending.IsCancellationRequested);
        host.Prepared.SetResult();
        ui.RunUntilIdle();
        Assert.False(dialog.IsMounted);
        Assert.False(ui.Find<Shell>().Saving);
        Assert.Equal(1, host.Disposals);
        Assert.Equal(0, host.Tests);
    }

    static void StartPreview(UITest ui)
    {
        ui.Click("compose-actions");
        ui.Expect("compose-Stop-project").IsDisabled();
        ui.Click("compose-Start-project");
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("selection")]
    [InlineData("draft")]
    [InlineData("expiry")]
    public void InvalidatedPreviewCannotBeConfirmed(string reason)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var ui = Mount();
        var host = new ConfiguredHost();
        var dialog = OpenConfigured(ui, host);
        StartPreview(ui);
        Assert.True(host.HoldingWriter);
        if (reason == "expiry")
        {
            host.Previewed.SetResult();
            Wait(ui, dialog);
            var confirm = ui.FindByTestId("compose-confirm");
            host.Writer.Cancel();
            ui.RunUntil(() => !host.HoldingWriter);
            confirm.InvokeClick();
        }
        else
        {
            if (reason == "draft") dialog.Draft.Insert(0, "# edit");
            else if (reason == "selection") ui.Find<Shell>().Selected = null;
            else ui.Click("compose-cancel");
            ui.RunUntil(() => host.Pending.IsCancellationRequested);
            host.Previewed.SetResult();
        }
        Wait(ui, dialog, false);
        ui.Expect("compose-confirm").IsAbsent();
        Assert.Equal(0, host.Confirmations);
        Assert.False(host.HoldingWriter);
        Assert.Empty(dialog.Message);
    }

    [Theory]
    [InlineData("exception")]
    [InlineData("cancel")]
    [InlineData("selection")]
    [InlineData("different replica")]
    public void UncertainConfirmationIsSingleUseAndNeverReportsSuccess(string reason)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var ui = Mount();
        var host = new ConfiguredHost();
        var dialog = OpenConfigured(ui, host);
        StartPreview(ui);
        var staleCancel = ui.FindByTestId("compose-cancel");
        host.Previewed.SetResult();
        Wait(ui, dialog);
        var confirm = ui.FindByTestId("compose-confirm");
        ui.Click(confirm);
        staleCancel.InvokeClick();
        Assert.False(host.Pending.IsCancellationRequested);
        if (reason == "cancel") ui.Click("compose-cancel");
        if (reason == "selection") ui.Find<Shell>().Selected = null;
        if (reason == "exception") host.Submitted.SetException(new IOException("private"));
        else host.Submitted.SetResult(new(State.Ready, 0,
            [reason == "different replica" ? ConfiguredHost.Target with { Id = "two" } : ConfiguredHost.Target]));
        Wait(ui, dialog, false);
        confirm.InvokeClick();
        Assert.Contains(Expected("unknown", "未知"), dialog.Error);
        Assert.Empty(dialog.Message);
        Assert.False(host.HoldingWriter);
        Assert.Equal(1, host.Confirmations);
        ui.Expect("compose-confirm").IsAbsent();
    }
}
