using Fuju.Accessibility;
using Forehold.Runtime;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    sealed partial class WriteReview
    {
        bool SocketFields => host.Verification == WriteVerification.SocketFields;

        string Status => Phase switch
        {
            WritePhase.Reading => SocketFields ? Words.ReadingEngineIdentity :
                EngineText("Verifying engine and peer…", "正在核实引擎和对端…"),
            WritePhase.Preparing => Words.PreparingPreview,
            WritePhase.Submitting => Words.SubmittingWarning,
            WritePhase.Verifying => Words.RecheckingConnection,
            _ => ""
        };

        string VerificationError => SocketFields ? Words.EngineVerificationFailed : EngineText(
            "Could not verify the engine or peer. Disconnect and check the target.",
            "无法核实引擎或对端，请断开连接并核对目标。");

        string Disconnected(string message) => SocketFields ? Words.VerificationDisconnected(message) :
            message + EngineText(". Disconnected because engine or peer verification failed.",
                "。无法复核引擎或对端，已断开连接。");

        static Node ReviewField(string label, string value) =>
            Row(Text(label).FontSize(12).Color(Muted).Wrap().Width(92), Text(value).Wrap().Grow()).Gap(8).AlignSelf(Align.Stretch);

        protected override Node Build()
        {
            // Keep the dialog surface and focus scope mounted across asynchronous phase changes.
            var window = AppWindow.Of(this);
            var title = $"{host.Kind} · {ActionName(action)}";
            void Close() => CloseOverlay();
            var close = Button(Words.Close, Close).Width(148).TestId("write-close");
            window.Post(() => { if (close.IsMounted) close.Focus(); });
            _ = Identify();
            return DialogSurface(Column(
                Text(title).FontSize(20).FontWeight(600),
                ScrollView(Body()).MaxHeight(() => window.Size.Height - 170),
                HRule(), Row(Spacer(), close))
                .Width(() => Math.Min(544, window.Size.Width - 32)).Gap(14).Padding(22)
                .Background(Paper).CornerRadius(10).Border(1, Line))
                .Font(() => shell.Options.Interface).FontSize(13).Provide(UiLocale.Key, UiText.Locale)
                .AccessibleName(title)
                .Semantics(s => s.Role(SemanticRole.Dialog).Modal()).Shortcut(new(Key.Escape), Close);
        }

        Node Body() => Dynamic(() =>
        {
            if (Outcome.Length > 0)
                return Text(Outcome).Wrap().FontSize(13).SelectionArea().Width(490).TestId("write-result");
            if (Status.Length > 0)
                return Column(Row(ProgressRing().Width(18).Height(18).AccessibleName(Words.Loading),
                        Text(Status).Wrap().LiveRegion().Grow().TestId("write-status"))
                        .Gap(8).AlignItems(Align.Center).AlignSelf(Align.Stretch),
                    Show(() => shell.EngineSubmitting && !retired, () =>
                        Button(Words.RequestCancellation, () =>
                        {
                            Cancelled = true;
                            _ = stop.CancelAsync();
                        }).Enabled(() => !Cancelled).TestId("write-cancel"))).Gap(10);

            var lease = host.Reader;
            var preview = plan;
            return Column(
                Row(Pill(preview == null ? Words.VerifyTarget : Words.SingleWrite), Text(() => Name(shell.LiveProfile(lease))).Wrap().FontWeight(600).Grow())
                    .Gap(8).AlignItems(Align.Center),
                SocketFields ? Column(
                    ReviewField(Words.Socket, lease.Endpoint),
                    ReviewField(Words.FileFingerprint, pin.Fingerprint),
                    ReviewField(Words.EngineIdentity, pin.Identity),
                    ReviewField(Words.Session, lease.Generation.ToString()),
                    Show(() => action != RuntimeAction.Pull, () =>
                        ReviewField(ImageAction(action) ? Words.Image : Words.Container, selection!.Cells[0])),
                    Show(() => ImageAction(action) || action != RuntimeAction.Pull && preview == null, () =>
                        ReviewField(ImageAction(action) ? Words.ImageID : Words.ContainerID, selection!.Id)))
                    .Gap(7).SelectionArea().AlignSelf(Align.Stretch) :
                ScrollView(Text(WriteEvidence()).FontSize(12).Wrap().SelectionArea().TestId("write-evidence"))
                    .MaxHeight(178).AlignSelf(Align.Stretch),
                HRule(),
                Text(() => action switch
                {
                    RuntimeAction.DeleteExited => Words.DeleteImpact,
                    RuntimeAction.Restart => Words.RestartImpact,
                    RuntimeAction.Stop => Words.StopImpact,
                    RuntimeAction.DeleteForce => EngineText("Force stops the container and deletes its writable layer. Volumes are retained.",
                        "强制停止容器并删除可写层，保留卷。"),
                    RuntimeAction.Pull => EngineText("Downloads to the engine host. Tags may change.", "下载到引擎主机，标签可能变化。"),
                    RuntimeAction.Create when Configure => EngineText("Check bind paths, exposed ports, and startup command.",
                        "请核对挂载路径、开放端口和启动命令。"),
                    RuntimeAction.Create => Words.CreateImpact,
                    RuntimeAction.RemoveImage => EngineText(
                        "Remove this unused image and its tags from the engine host without force. Parent images are retained.",
                        "仅在没有容器使用时从引擎主机删除镜像及其标签。不强制删除，保留父镜像。"),
                    _ => Words.StartImpact
                }).Wrap().Color(action is RuntimeAction.DeleteExited or RuntimeAction.RemoveImage ? ThemeColors.Critical : ThemeColors.Caution),
                preview == null ? Inputs() : ConfirmPanel(preview))
                .Gap(8).Width(490).FontSize(13);
        });

        string WriteEvidence()
        {
            var lease = host.Reader;
            var evidence = $"{pin.PeerEvidence}\n{Words.Session} · {lease.Generation}";
            if (action == RuntimeAction.Pull) return evidence;
            var label = ImageAction(action) ? Words.Image : Words.Container;
            return $"{evidence}\n{label} · {selection!.Cells[0]}\n{pin.Execution ?? selection.Id}";
        }

        Node Inputs() => Column(
            Show(() => action is RuntimeAction.Pull or RuntimeAction.Create, () =>
                Row(TextField(() => Input, v => Input = v).MaxLength(384)
                        .Header(action == RuntimeAction.Pull ? EngineText("Image reference", "镜像引用") : Words.ContainerName)
                        .Placeholder(action == RuntimeAction.Pull ? Words.RepositoryHint : Words.ContainerNameHint)
                        .Grow().TestId("write-input"),
                    Show(() => action == RuntimeAction.Pull, () => TextField(() => Tag, v => Tag = v)
                        .Header(EngineText("Tag / digest", "标签 / 摘要")).MaxLength(128).Width(150).TestId("write-tag"))).Gap(10)),
            Show(() => CanConfigure, () => ScrollView(CreateForm()).MaxHeight(() => Math.Max(140, shell.window.Size.Height - 545))),
            Show(() => action == RuntimeAction.Pull, () => TextField(() => Platform, v => Platform = v)
                .Header(EngineText("Platform (optional)", "平台（可选）")).Placeholder("linux/amd64").TestId("write-platform")),
            AccentButton(() => shell.Options.ConfirmChanges ? Words.Preview : ActionName(action), Preview)
                .Enabled(() => Input.Length > 0).TestId("write-preview"))
            .Gap(10).AlignSelf(Align.Stretch);

        Node ConfirmPanel(WritePreview plan) => Column(
            Column(
                Show(() => SocketFields && pin.Execution != null, () => ReviewField(Words.ExecutionID, pin.Execution!)),
                Show(() => SocketFields, () => ReviewField(Words.Action, $"{ActionName(plan.Action)} · {plan.Action}")),
                Show(() => SocketFields || action == RuntimeAction.Create, () => ReviewField(Words.Target, plan.Target)),
                ScrollView(Text(plan.Preview).FontSize(SocketFields ? 13 : 12).Wrap()
                    .Padding(SocketFields ? 10 : 8, SocketFields ? 10 : 5)).MaxHeight(SocketFields ? 216 : 150)
                    .Background(Bar).CornerRadius(4).AlignSelf(Align.Stretch),
                ReviewField(Words.Expires, plan.ExpiresAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz")))
                .Gap(8).SelectionArea().AlignSelf(Align.Stretch),
            AccentButton(Words.Confirm + ActionName(action), () => Confirm(plan))
                .Enabled(() => Valid(plan))
                .TestId("write-confirm"))
            .Gap(12).AlignSelf(Align.Stretch);

        string ResultText(WriteResult result)
        {
            var state = result.State switch
            {
                WriteState.Succeeded => Words.WriteVerified,
                WriteState.Rejected => Words.WriteRejected,
                WriteState.Failed => Words.WriteFailed,
                WriteState.Partial => Words.WritePartial,
                _ => Words.WriteUnknown
            };
            var label = $"{ActionName(action)} · {state}";
            if (result.HttpStatus is { } code) label += $" · HTTP {code}";
            var id = result.Id ?? (action is not (RuntimeAction.Create or RuntimeAction.Pull) ? selection?.Id : null);
            if (id != null) label += $"\nID  {id}";
            if (result.Observed?.State is "running" or "stopped" or "created" or "exited" or "configured")
                label += Words.ObservedState(EngineState(result.Observed.State));
            if (result.Warning != null)
                label += result.Warning.Contains("limit", StringComparison.Ordinal)
                    ? Words.ResourceLimitWarning
                    : Words.CreateWarning;
            return label;
        }
    }
}
