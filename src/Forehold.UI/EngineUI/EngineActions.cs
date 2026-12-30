using Forehold.Application;
using Forehold.Runtime;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    [State] private partial WriteReview? ActiveWrite { get; set; }
    [State] internal partial bool EngineSubmitting { get; set; }

    private partial EngineWriteHost? BindWrites();

    static string EngineText(string english, string chinese) => Chinese ? chinese : english;

    static bool ImageAction(RuntimeAction action) => action is RuntimeAction.Create or RuntimeAction.RemoveImage;

    static string ActionName(RuntimeAction action) => action switch
    {
        RuntimeAction.Start => Words.Start,
        RuntimeAction.Stop => Words.Stop,
        RuntimeAction.Restart => Words.Restart,
        RuntimeAction.DeleteExited => Words.Delete,
        RuntimeAction.DeleteForce => EngineText("Force Delete", "强制删除"),
        RuntimeAction.Create => Words.CreateContainer,
        RuntimeAction.RemoveImage => EngineText("Remove image", "删除镜像"),
        RuntimeAction.Pull => Words.PullImage,
        _ => throw new ArgumentOutOfRangeException(nameof(action))
    };

    internal static bool Applicable(RuntimeAction action, string? state) => action switch
    {
        RuntimeAction.Start => state is "created" or "configured" or "exited" or "stopped",
        RuntimeAction.Stop or RuntimeAction.Restart => state == "running",
        RuntimeAction.DeleteExited => state is "created" or "configured" or "stopped" or "exited" or "dead",
        RuntimeAction.DeleteForce => state is "running" or "paused" or "restarting",
        _ => true
    };

    Node WriteButton(RuntimeAction action, ResourceRow? row = null, bool inline = false)
    {
        var title = ActionName(action);
        var hint = action switch
        {
            RuntimeAction.Start => EngineText("Requires a created or stopped container", "需要已创建或已停止的容器"),
            RuntimeAction.Stop or RuntimeAction.Restart => EngineText("Requires a running container", "需要运行中的容器"),
            RuntimeAction.DeleteExited => EngineText("Stop the container first", "请先停止容器"),
            RuntimeAction.DeleteForce => EngineText("Requires running, paused or restarting. Removes writable layer, keeps volumes.",
                "需要运行中、暂停或重启状态。删除可写层，保留卷。"),
            _ => title
        };
        var icon = action switch
        {
            RuntimeAction.Start or RuntimeAction.Create => I.Play20Regular,
            RuntimeAction.Stop => I.Stop20Regular,
            RuntimeAction.Restart => I.ArrowClockwise20Regular,
            _ => I.Delete20Regular
        };
        void Invoke()
        {
            if (inline) Select(row);
            OpenWrite(action, row);
        }
        var button = action switch
        {
            RuntimeAction.DeleteForce => SubtleButton(title, Invoke),
            RuntimeAction.RemoveImage => Button(title, Invoke),
            RuntimeAction.Pull or RuntimeAction.Create when !inline => AccentButton(title, Invoke),
            _ => ActionIcon(icon, title, Invoke).Padding(5)
        };
        if (action is RuntimeAction.DeleteExited or RuntimeAction.DeleteForce or RuntimeAction.RemoveImage)
            button.Foreground(() => button.IsEffectivelyEnabled ? ThemeColors.Critical : FluentColors.TextFillColorDisabled);
        return button.ToolTip(() => Text(BindWrites()?.Allows(action) != true ? $"{title} · {Words.WriteRestricted}" :
                !Applicable(action, row?.Container?.State) || action == RuntimeAction.DeleteForce ? $"{title} · {hint}" : title))
            .Enabled(() => BindWrites()?.Allows(action) == true && Applicable(action, row?.Container?.State)
                && ActiveWrite is not { IsDismissed: false } && !EngineSubmitting
                && !Filtering && !Loading && !Saving && !Inspecting && Data != null && Error.Length == 0)
            .TestId(inline ? $"inline-{action}" : $"write-{action}");
    }

    Node RowActions(ResourceRow row, Section area)
    {
        Node Open() => ActionIcon(I.PanelRightExpand20Regular, Words.Details, () => Select(row)).Padding(5).TestId("row-details");
        Node Logs() => LogButton(() =>
        {
            Select(row);
            if (Selected != row) return;
            if (row.Members != null) PickingLogs = row;
            else OpenEngineLog(row);
        }, "row-logs").Padding(5).Enabled(() => !Inspecting && !Filtering);
        if (row.Container != null)
            return Row(WriteButton(Applicable(RuntimeAction.Start, row.Container.State)
                    ? RuntimeAction.Start : RuntimeAction.Stop, row, true),
                WriteButton(RuntimeAction.Restart, row, true), Logs()).Gap(2).AlignItems(Align.Center);
        if (area == Section.Images) return Row(WriteButton(RuntimeAction.Create, row, true), CopyIdentity(row), Open()).Gap(2);
        if (row.Entries != null)
        {
            var edit = ActionIcon(I.Edit20Regular, Words.EditYAML, () =>
            {
                Select(row);
                ShowCompose(row, row.Members?.Any(m => Candidate(row, m) && NeedsAttention(m)) == true, false);
            }).Enabled(() => ComposeSupport != null && !Loading && !Saving && !Filtering).Padding(5).TestId("row-compose");
            return Row(edit, Show(() => row.Members != null, Logs), Open()).Gap(2);
        }
        return Row(CopyIdentity(row), Open()).Gap(4);
    }

    Node? EngineActions(ResourceRow row)
    {
        if (Area == Section.Images && row.Tags != null)
            return Row(WriteButton(RuntimeAction.Create, row), WriteButton(RuntimeAction.RemoveImage, row))
                .Gap(8).AlignSelf(Align.Start).Padding(12, 6);
        if (row.Container == null) return null;
        return Row(WriteButton(RuntimeAction.Start, row), WriteButton(RuntimeAction.Stop, row),
                WriteButton(RuntimeAction.Restart, row), VRule().Height(18),
                WriteButton(RuntimeAction.DeleteExited, row), WriteButton(RuntimeAction.DeleteForce, row),
                Show(() => row.Container.ManagedBy != ContainerManager.None, () =>
                    Caption(Management(row.Container)).ToolTip(Management(row.Container)).Grow()))
            .Gap(6).Padding(12, 4).AlignItems(Align.Center);
    }

    void OpenWrite(RuntimeAction action, ResourceRow? row)
    {
        if (!IsActiveWorkspace || BindWrites() is not { } host || !host.Allows(action) ||
            slot?.Current != host.Reader || !SameConnection(Target, host.Reader.Profile) ||
            ActiveWrite is { IsDismissed: false } || EngineSubmitting || Data == null || Error.Length != 0 ||
            Loading || Filtering || Saving || Screen != Surface.Workspace || host.RequiresStableDetail && Inspecting ||
            !Applicable(action, row?.Container?.State) ||
            (action == RuntimeAction.Pull ? Area != Section.Images : row == null || Selected != row || !Page.Contains(row))) return;

        if (!Options.ConfirmChanges && action is not (RuntimeAction.Create or RuntimeAction.Pull))
        {
            ActiveWrite = new(this, host, Area, Selected, action, host.Begin(action, row));
            _ = ActiveWrite.RunDirect();
            return;
        }
        if (WindowHost is not { } windowHost) return;
        windowHost.RootScope.Run(() =>
        {
            var review = ActiveWrite = new WriteReview(this, host, Area, Selected, action, host.Begin(action, row));
            try { windowHost.ShowOverlay(review, modal: true); }
            catch { review.Revoke(); throw; }
        });
    }

    static void CheckDisplay(string text, int limit)
    {
        if (text.Length > limit || text.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) is
            System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.LineSeparator
                or System.Globalization.UnicodeCategory.ParagraphSeparator)) throw new InvalidDataException();
    }

    internal enum WritePhase { Reading, Ready, Preparing, Previewed, Submitting, Verifying }

    sealed partial class WriteReview(Shell shell, EngineWriteHost host, Section section,
        ResourceRow? selection, RuntimeAction action, IEngineWrite operation) : ReviewDialog
    {
        readonly CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(host.Reader.Lifetime);
        readonly Inventory? inventory = shell.Data;
        readonly Overview? detail = shell.overview;
        readonly DetailTab tab = shell.Tab;
        WritePin pin = null!;
        WritePreview? plan;
        bool retired;
        [State] internal partial WritePhase Phase { get; set; }
        [State] internal partial string Input { get; set; } = "";
        [State] internal partial string Tag { get; set; } = "";
        [State] internal partial string Platform { get; set; } = "";
        bool direct;

        internal async Task RunDirect()
        {
            direct = true;
            try { await Identify(); }
            finally { Revoke(); stop.Dispose(); }
        }
        [State] internal partial string Outcome { get; set; } = "";
        [State] internal partial bool Cancelled { get; set; }

        bool SameLease => shell.IsMounted && shell.Engine?.Lease == host.Reader &&
            SameConnection(shell.Target, host.Reader.Profile) && shell.slot?.Current == host.Reader &&
            !host.Reader.Lifetime.IsCancellationRequested;

        bool SameSelection => SameLease && shell.Screen == Surface.Workspace &&
            shell.Area == section && shell.Selected == selection;

        bool Current => (direct || IsOpen) && shell.IsActiveWorkspace && shell.ActiveWrite == this && SameSelection &&
            shell.BindWrites() is { } binding && binding.Reader == host.Reader && binding.Allows(action) &&
            (!Configure || binding.ConfigureCreate) && (!host.RequiresStableDetail || StableDetail);

        bool StableDetail => shell.Data == inventory && shell.Tab == tab && shell.overview == detail &&
            !shell.Loading && !shell.Filtering && !shell.Saving && shell.Error.Length == 0 &&
            (selection == null || shell.Page.Contains(selection));

        internal void Revoke()
        {
            if (shell.ActiveWrite == this) shell.ActiveWrite = null;
            if (retired) return;
            retired = true;
            _ = stop.CancelAsync();
            var task = operation.DiscardAsync();
            shell.retiring.Add(task);
            _ = shell.Observe(task);
        }

        protected override void OnDismiss() => Revoke();

        protected override void OnUnmount()
        {
            base.OnUnmount();
            stop.Dispose();
        }

        async Task Identify()
        {
            try
            {
                var lease = host.Reader;
                CheckDisplay(lease.Endpoint, 1024);
                CheckDisplay(Name(shell.LiveProfile(lease)), host.ProfileNameLimit);
                if (action != RuntimeAction.Pull) CheckDisplay(selection!.Cells[0], 512);
                if (ImageAction(action) && (section != Section.Images ||
                    selection!.Tags == null)) throw new InvalidDataException();
                pin = await operation.ReviewAsync(stop.Token);
                CheckDisplay(pin.Identity, 2048);
                CheckDisplay(pin.Fingerprint, 2048);
                if (!Current) { Revoke(); return; }
                Phase = WritePhase.Ready;
                if (action is not (RuntimeAction.Create or RuntimeAction.Pull)) await Preview();
                shell.UpdateTasks();
            }
            catch (Exception) { Fail(VerificationError); }
        }

        void Fail(string reason)
        {
            if (Current)
            {
                if (direct) shell.Notice = reason + Words.NoWriteSubmitted;
                else Outcome = reason + Words.NoWriteSubmitted;
            }
            Revoke();
        }

        WriteInput.Pull PullInput()
        {
            var repository = Input.Trim();
            var tag = Tag.Trim();
            var split = repository.LastIndexOf('@');
            if (split < 0) split = repository.LastIndexOf(':');
            if (split > repository.LastIndexOf('/') && tag == "")
            {
                tag = repository[(split + 1)..];
                repository = repository[..split];
            }
            return new(repository, tag == "" ? "latest" : tag, Platform.Trim() is "" ? null : Platform.Trim());
        }

        async Task Preview()
        {
            if (!Current || Phase != WritePhase.Ready || shell.EngineSubmitting) return;
            WriteInput input;
            try
            {
                input = action switch
                {
                    RuntimeAction.Pull => PullInput(),
                    RuntimeAction.Create => new WriteInput.Create(Input, Configure ? ReadOptions() : null),
                    RuntimeAction.RemoveImage => new WriteInput.RemoveImage(),
                    _ => new WriteInput.Container(action)
                };
            }
            catch (ArgumentException e)
            {
                FormError = e.Message;
                return;
            }
            Phase = WritePhase.Preparing;
            var token = stop.Token;
            try
            {
                var target = host.AuthorizedTarget(action, selection, input);
                var preview = await operation.PreviewAsync(input, token);
                if (!Current) { Revoke(); return; }
                CheckDisplay(preview.Target, 32768);
                if (preview.Target != target || !MatchesWriter(preview))
                {
                    Fail(Words.PreviewInvalid);
                    return;
                }
                plan = preview;
                Phase = WritePhase.Previewed;
                if (direct || !shell.Options.ConfirmChanges) await Confirm(preview);
                else _ = Expire(preview, token);
            }
            catch (Exception e)
            {
                Fail(e switch
                {
                    UnauthorizedAccessException => Words.WriteRestricted,
                    ArgumentException or InvalidDataException when action == RuntimeAction.Create =>
                        EngineText("Check the container name and options.", "请核对容器名称和选项。"),
                    ArgumentException => Words.InvalidImageInput,
                    InvalidOperationException when action == RuntimeAction.RemoveImage =>
                        EngineText("Check image use by all containers, including stopped ones.", "请检查所有容器（包括已停止的容器）是否使用了该镜像。"),
                    _ => Words.WritePreviewFailed
                });
            }
        }

        bool MatchesWriter(WritePreview preview) => operation.CurrentWriter == host.Reader &&
            !host.Reader.Lifetime.IsCancellationRequested &&
            preview.Generation == host.Reader.Generation && preview.Action == action;

        bool Valid(WritePreview preview) => Current && !stop.IsCancellationRequested &&
            MatchesWriter(preview) && DateTimeOffset.UtcNow < preview.ExpiresAt;

        async Task Expire(WritePreview preview, CancellationToken token)
        {
            var remaining = preview.ExpiresAt - DateTimeOffset.UtcNow;
            if (remaining > TimeSpan.Zero)
                await Task.Delay(remaining, token).ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext |
                    ConfigureAwaitOptions.SuppressThrowing);
            if (!token.IsCancellationRequested && ReferenceEquals(plan, preview)) Fail(Words.PreviewExpired);
        }

        async Task Confirm(WritePreview preview)
        {
            if (!Current || Phase != WritePhase.Previewed || !ReferenceEquals(plan, preview) || shell.EngineSubmitting) return;
            plan = null;
            if (!Valid(preview))
            {
                Fail(Words.PreviewInvalid);
                return;
            }
            Phase = WritePhase.Submitting;
            shell.EngineSubmitting = true;
            try
            {
                WriteResult result;
                try { result = await operation.ConfirmAsync(() => Valid(preview), stop.Token); }
                catch (Exception) { result = new(WriteState.Unknown); }

                if (!SameLease) return;
                var message = ResultText(result);
                Revoke();
                if (IsOpen) Phase = WritePhase.Verifying;
                // A session can outlive the modal. Never publish a previous target's result into a new one.
                try { await operation.VerifyReaderAsync(); }
                catch
                {
                    if (SameLease)
                    {
                        shell.Disconnect();
                        var warning = Disconnected(message);
                        if (IsOpen) Outcome = warning;
                        else shell.Notice = warning;
                    }
                    return;
                }
                if (!SameLease) return;
                if (IsOpen) Outcome = message;
                else shell.Notice = $"{shell.ConnectionLabel(host.Reader)} · {message}";
                var mayHaveCreated = action == RuntimeAction.Create &&
                    result.State is WriteState.Succeeded or WriteState.Partial or WriteState.Unknown;
                if (mayHaveCreated) shell.containers = null;
                if (SameSelection && !shell.Loading)
                {
                    if (mayHaveCreated) shell.Navigate(Section.Containers);
                    else await shell.Refresh();
                }
                else if (section == Section.Containers) shell.containers = null;
            }
            finally
            {
                Revoke();
                if (shell.IsMounted) shell.EngineSubmitting = false;
            }
        }
    }
}
