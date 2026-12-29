using Forehold.Connections;
using Forehold.Desktop.Installation;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    internal Func<LocalEngineInstaller> InstallerFactory { get; set; } = () => new();

    internal Func<ManualGuide, Task<bool>> OpenInstallPage { get; set; } =
        async guide => await UriLauncher.Open(guide.Page, "https");
    internal Func<AppWindow, string, Task<bool>> CopyInstallText { get; set; } =
        async (window, text) => window.Clipboard is { } clipboard && await clipboard.SetTextAsync(text);

    Node InstallationEntry() => Show(() => editing == null, () =>
        Row(Caption(Words.NeedEngine), SubtleButton(() => Words.InstallLink(DraftKind.ToString()), () =>
        {
            if (Saving || !AtConnection(ConnectionStep.Socket) || editing != null) return;
            var engine = DraftKind switch
            {
                SocketKind.Docker => InstallEngine.Docker,
                SocketKind.Podman => InstallEngine.Podman,
                _ => throw new InvalidOperationException()
            };
            ReviewDialog.Present(Words.InstallLocally(engine.ToString()), () => new InstallReview(this, engine, InstallerFactory()));
        }).Foreground(Blue).TestId("install")).AlignItems(Align.Center).Gap(4));

    static Node ReviewField(string label, string value) =>
        Row(Text(label).FontSize(12).Color(Muted).Wrap().Width(92), Text(value).Wrap().Grow()).Gap(8).AlignSelf(Align.Stretch);

    sealed partial class InstallReview(Shell shell, InstallEngine engine, LocalEngineInstaller installer) : ReviewDialog
    {
        [State] internal partial InstallationPlan? Plan { get; set; }
        [State] internal partial InstallationResult? Result { get; set; }
        [State] internal partial string Status { get; set; } = Words.CheckingRequirements;
        [State] internal partial bool Running { get; set; }
        [State] internal partial bool Cancelling { get; set; }
        [State] private partial string? FeedbackAt { get; set; }
        [State] private partial bool Pending { get; set; }
        CancellationTokenSource? execution;

        protected override Node Build()
        {
            _ = Preview();
            return Dynamic(() => Plan is { } plan ? Review(plan) : Text(() => Status).Wrap());
        }

        async Task Preview()
        {
            var token = Unmounted;
            try
            {
                var plan = await installer.PreviewAsync(engine, token);
                if (IsOpen && !token.IsCancellationRequested) Plan = plan;
            }
            catch (Exception)
            {
                if (IsOpen && !token.IsCancellationRequested) Status = Words.SystemCheckFailed;
            }
        }

        protected override void OnDismiss()
        {
            installer.Discard();
            if (execution != null)
            {
                execution.Cancel();
                if (shell.IsMounted) shell.Notice = Words.InstallationCancelRequested(engine.ToString(), Plan?.Cancellation ?? "");
            }
        }

        async Task Confirm(InstallationPlan plan)
        {
            if (plan.Mode != InstallationMode.Executable || !IsOpen || shell.Saving || Running || Result != null || plan != Plan ||
                !shell.AtConnection(ConnectionStep.Socket) || shell.editing != null ||
                shell.DraftKind != (engine == InstallEngine.Docker ? SocketKind.Docker : SocketKind.Podman)) return;
            // The modal remains interactive. Veto window close and profile edits until the installer returns.
            shell.Saving = Running = true;
            Status = Words.RecheckingSystem;
            using var request = execution = new();
            var progress = new Progress<InstallationProgress>(step =>
            {
                if (IsOpen && execution == request)
                    Status = Words.PreparingStep(step.Step, step.Total, step.Message);
            });
            InstallationResult result;
            try { result = await installer.ConfirmAsync(plan, progress, request.Token); }
            finally
            {
                execution = null;
                if (shell.IsMounted) shell.Saving = false;
            }
            if (IsOpen)
            {
                Result = result;
                Running = false;
            }
            else if (shell.IsMounted) shell.Notice = $"{engine} · {OutcomeText(result)}";
        }

        static string OutcomeText(InstallationResult result)
        {
            var state = result.State switch
            {
                InstallationState.Rejected => Words.NotSubmitted,
                InstallationState.Cancelled => Words.Canceled,
                InstallationState.Busy => Words.InstallerBusy,
                InstallationState.Partial => Words.PartiallyCompleted,
                InstallationState.Failed => Words.CommandFailed,
                InstallationState.CommandsCompleted => Words.CommandsCompleted,
                _ => Words.UnknownOutcome
            };
            var code = result.ExitCode?.ToString() ?? Words.Unknown;
            return Words.InstallationOutcome(state, result.CompletedSteps, code, result.Message);
        }

        async Task ManualAction(ManualGuide guide, string id, string? copy = null)
        {
            if (!IsOpen || Pending || Plan?.Guide != guide) return;
            Pending = true;
            FeedbackAt = null;
            bool accepted;
            try
            {
                accepted = copy == null ? await shell.OpenInstallPage(guide)
                    : await shell.CopyInstallText(shell.window, copy);
            }
            catch (Exception) { accepted = false; }
            if (!IsOpen || Plan?.Guide != guide) return;
            Pending = false;
            Status = copy == null
                ? accepted
                    ? ConnectionText("Browser request accepted. Installation is unverified.", "已请求浏览器打开网页，尚未验证安装。")
                    : ConnectionText("Could not open the guide. Open the address above in your browser.", "未能打开指南，请在浏览器中手动打开上方网址。")
                : accepted
                    ? ConnectionText("Copied to clipboard.", "已复制到剪贴板。")
                    : ConnectionText("Copy failed. Select the text above and copy it manually.", "复制失败，请选中上方文本手动复制。");
            FeedbackAt = id;
        }

        Node ManualReview(InstallationPlan plan, ManualGuide guide)
        {
            Node Feedback(string id) => Show(() => FeedbackAt == id,
                () => Text(() => Status).Wrap().Color(Blue).TestId("install-feedback"));

            Node Command(string id, string command)
            {
                string copy = ConnectionText("Copy command", "复制命令");
                return Column(Row(Text(command).Wrap().Grow().SelectionArea(),
                        Button(copy, () => ManualAction(guide, id, command)).AccessibleName($"{copy} {command}")
                            .Enabled(() => !Pending).TestId($"install-copy-{id}"))
                    .Gap(8).AlignItems(Align.Center).Padding(10, 5).Background(Bar).CornerRadius(5),
                    Feedback(id)).Gap(4);
            }

            var platform = plan.System.Platform == Platform.Mac ? "macOS" : "Windows";
            var label = ConnectionText($"Open {engine} install guide for {platform}", $"打开 {engine} {platform} 安装指南");
            return Column(
                Row(Pill(Words.ManualInstallation), Text(plan.Target).Wrap().Grow()).Gap(8).AlignItems(Align.Center),
                Text(plan.Cancellation + (Chinese ? "请自行核对安装结果。" : " Verify installation yourself.")).Wrap(),
                Text(guide.Page.AbsoluteUri).Wrap().SelectionArea(),
                Row(AccentButton(label, () => ManualAction(guide, "page")).Enabled(() => !Pending).TestId("install-open"),
                    Button(ConnectionText("Copy link", "复制链接"), () => ManualAction(guide, "page", guide.Page.AbsoluteUri))
                        .Enabled(() => !Pending).TestId("install-copy-link")).Gap(8),
                Feedback("page"),
                HRule(),
                Column(ReviewField(Words.Source, plan.Source), ReviewField(Words.Prerequisites, plan.Prerequisites),
                    ReviewField(Words.Authorization, plan.Privilege), ReviewField(Words.SystemImpact, plan.Impact))
                    .SelectionArea().Gap(6),
                Text(guide.PackageAdvice).Wrap(),
                Show(() => guide.Alternative != null, () => Command("package", guide.Alternative!)),
                HRule(), Title(Words.NextSteps),
                Show(() => guide.MachineSteps != null, () =>
                    Column(Text(guide.MachineSteps!).Wrap(), Command("init", ManualGuide.Init),
                        Command("start", ManualGuide.Start), Command("inspect", ManualGuide.Inspect)).Gap(6)),
                Text(guide.Connection).Wrap().SelectionArea().TestId("install-connect"),
                Text(Words.ConnectSeparately).Wrap().Color(Muted))
                .Gap(8).Width(() => Math.Min(494, shell.window.Size.Width - 96)).FontSize(13);
        }

        Node Review(InstallationPlan plan)
        {
            if (plan.Guide is { } guide) return ManualReview(plan, guide);
            string connect = Words.ConnectSeparately;
            if (Result is { } result)
                return Column(Title(Words.InstallationResult), Text(OutcomeText(result)).Wrap().Padding(10).Background(Tint)
                        .TestId("install-result"), HRule(),
                    ReviewField(Words.NextSteps, plan.NextSteps).SelectionArea(), Text(connect).Wrap().Color(Muted))
                    .Gap(12).Width(494).FontSize(13);
            if (Running)
                return Column(Title(Words.InstallingLocally), Text(() => Status).Wrap().TestId("install-status"),
                    HRule(), Text(plan.Cancellation).Wrap(), Text(Words.CancelOnClose)
                        .Wrap().Color(Muted),
                    Button(Words.CancelInstallation, () =>
                    {
                        Cancelling = true;
                        execution?.Cancel();
                    }).Enabled(() => !Cancelling).TestId("install-cancel"))
                    .Gap(12).Width(494).FontSize(13);

            var mode = plan.Mode switch
            {
                InstallationMode.Manual => Words.ManualInstallation,
                InstallationMode.Executable => Words.PlanPreview,
                _ => Words.Unavailable
            };
            return Column(
                Row(Pill(mode), Text(plan.Target).Wrap().Grow()).Gap(8).AlignItems(Align.Center),
                HRule(),
                Column(ReviewField(Words.Source, plan.Source), ReviewField(Words.Prerequisites, plan.Prerequisites),
                    ReviewField(Words.Authorization, plan.Privilege), ReviewField(Words.SystemImpact, plan.Impact),
                    Show(() => plan.Commands.Count > 0, () =>
                        List(() => plan.Commands.Select((command, index) => (command, index)), c => c.index,
                            c => Row(Text($"{c.index + 1}").Color(Blue), Text(c.command).FontSize(13).Wrap().Grow())
                                .Gap(10).Padding(10, 6))
                            .SelectionText(c => c.command).Height(plan.Commands.Count == 1 ? 80 : 116)
                            .Background(Bar).CornerRadius(5).TestId("install-commands")),
                    ReviewField(Words.Cancellation, plan.Cancellation),
                    ReviewField(Words.NextSteps, plan.NextSteps),
                    ReviewField(Words.Expires, plan.ExpiresAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz") ?? Words.NoPendingCommands))
                    .Gap(8).SelectionArea().AlignSelf(Align.Stretch),
                Text(connect).Color(Muted).Wrap(),
                Show(() => plan.Mode == InstallationMode.Executable, () =>
                    AccentButton(Words.ConfirmLocalInstallation, () => Confirm(plan)).TestId("install-confirm")))
                .Gap(10).Width(494).FontSize(13);
        }
    }
}
