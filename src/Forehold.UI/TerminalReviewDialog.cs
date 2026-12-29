using Forehold.Connections;
using Forehold.Runtime;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    sealed class ExecOutput : MemoryStream
    {
        const int Limit = 1024 * 1024;
        bool truncated;

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            var count = Math.Min(buffer.Length, Limit - (int)Length);
            truncated |= count < buffer.Length;
            if (count > 0) base.Write(buffer[..count]);
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            var keep = Math.Min(count, Limit - (int)Length);
            truncated |= keep < count;
            base.Write(buffer, offset, keep);
        }

        public override string ToString() => System.Text.Encoding.UTF8.GetString(GetBuffer(), 0, (int)Length)
            + (truncated ? Words.LogsTruncated : "");
    }

    async Task ReviewTerminal(SessionLease lease, string label, TerminalOrigin origin,
        Func<bool> selected, Func<ITerminalProvider> create)
    {
        bool Current() => IsMounted && CanReviewTerminal() && SameConnection(Target, lease.Profile) &&
            !lease.Lifetime.IsCancellationRequested && selected();
        TerminalTab? terminal = null;
        try
        {
            if (reviewingTerminal != null || !Current()) return;
            var existing = LogTabs.FirstOrDefault(t => t.Lease == lease && t.Terminal is { } previous &&
                previous.Origin == origin && (origin.Engine == null || overview == null ||
                    previous.Identity?.Execution == overview.Evidence.Source.ContainerInstanceId));
            if (existing != null) { ActivateLog(existing); return; }
            if (LogTabs.Length >= TabLimit || terminalOwners >= TabLimit)
            {
                Notice = DockText($"Close a dock tab first (limit {TabLimit}).", $"请先关闭一个面板标签页（上限 {TabLimit}）。");
                return;
            }
            if (!SafeText(Name(LiveProfile(lease))) || !SafeText(lease.Endpoint)) throw new InvalidDataException();
            var provider = create();
            var early = provider as ITerminalAttempt;
            reviewingTerminal = terminal = new(lease, provider, origin);
            terminalOwners++;
            var token = terminal.Stop.Token;
            using var timer = CancellationTokenSource.CreateLinkedTokenSource(token);
            var custom = new Signal<string>("");
            var exec = new Signal<bool>(false);
            string[]? argv = null;
            bool tty = true, direct = false;
            var paste = new Signal<bool>(false);
            var bash = new Signal<bool>(false);
            var status = new Signal<string>(early == null ? "" : DockText("Verifying target…", "正在核实目标…"));
            var preview = new Signal<TerminalGrant?>(null);
            var program = ContainerShell.Sh;
            string Command() => argv == null ? bash.Value ? "/bin/bash" : "/bin/sh" : string.Join(" ", argv);
            bool Valid()
            {
                try { return reviewingTerminal == terminal && !token.IsCancellationRequested && Current(); }
                catch (InvalidOperationException) { return false; }
                catch (OperationCanceledException) { return false; }
            }
            bool CanPreview() => status.Value == "" && preview.Value == null;
            bool Confirmable() => Valid() && (status.Value != "" ? existing != null && Attached(existing) :
                preview.Value is { } grant && !grant.Revoked.IsCancellationRequested &&
                DateTimeOffset.UtcNow < grant.ExpiresAt);
            void Fail()
            {
                if (reviewingTerminal != terminal) return;
                preview.Value = null;
                status.Value = DockText("Unable to verify this running instance. Close and reselect the target.",
                    "无法核实此运行实例，请关闭并重新选择目标。");
                if (direct && IsMounted && ActivityLease == lease) Notice = status.Value;
                RetireTerminal(terminal);
            }
            var destination = $"{lease.ProfileId}\n{lease.Endpoint}\n" +
                $"{Words.Generation} · {lease.Generation}\n{label}";
            bool IdentifyTarget(TerminalIdentity id)
            {
                if (!Valid() || !new[] { id.Peer, id.Fingerprint, id.Execution }.All(
                    x => !string.IsNullOrWhiteSpace(x) && SafeText(x))) { Fail(); return false; }
                existing = LogTabs.FirstOrDefault(t => t.Lease == lease && t.Terminal?.Identity == id);
                if (existing != null)
                {
                    status.Value = DockText($"Return to the existing terminal · {existing.Title}",
                        $"返回已打开的终端 · {existing.Title}");
                    return false;
                }
                terminal.Identity = id;
                var peer = origin.Engine == null ? id.Peer : $"{Words.EngineIdentity} · {id.Peer}";
                terminal.Description =
#if !FOREHOLD_WEB
                    provider is EngineTerminalAttempt
                        ? $"{ApiName(lease.Profile)} · {lease.ProfileId}\n" +
                          $"{OperationEvidence(lease, id.Peer, id.Fingerprint)}\n{Words.Generation} · {lease.Generation}\n{label} · {id.Execution}"
                        :
#endif
                    $"{destination}\n{id.Execution}\n{peer}\n" +
                    $"{Words.Fingerprint} · {id.Fingerprint}";
                UpdateTasks();
                return true;
            }
            async Task Identify(ITerminalAttempt attempt)
            {
                try
                {
                    var id = await Task.Run(() => attempt.IdentifyAsync(token), token);
                    if (IdentifyTarget(id)) status.Value = "";
                }
                catch { Fail(); }
            }
            async Task Preview()
            {
                try
                {
                    // Web engine previews acquire the detail gate and Pod reviews check selection on the UI thread.
                    Task<TerminalGrant> Request() => argv == null ? provider.PreviewAsync(program, token)
                        : provider.PreviewCommandAsync(argv, tty, token);
                    var grant = early == null || provider is PodTerminalAttempt ? await Request()
                        : await Task.Run(Request, token);
                    if (!Valid() || !grant.Revoked.CanBeCanceled || grant.Revoked.IsCancellationRequested ||
                        grant.Generation == Guid.Empty || grant.ExpiresAt <= DateTimeOffset.UtcNow ||
                        early == null && grant.Identity == null)
                    { Fail(); return; }
                    terminal.Bind(grant);
                    if (early == null && !IdentifyTarget(grant.Identity!))
                    {
                        if (existing != null) _ = Expire(grant);
                        return;
                    }
                    preview.Value = grant;
                    status.Value = "";
                    _ = Expire(grant);
                }
                catch { Fail(); }
            }
            async Task Expire(TerminalGrant grant)
            {
                var remaining = grant.ExpiresAt - DateTimeOffset.UtcNow;
                if (remaining > TimeSpan.Zero)
                    await Task.Delay(remaining, timer.Token).ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext |
                        ConfigureAwaitOptions.SuppressThrowing);
                if (reviewingTerminal != terminal || timer.IsCancellationRequested && !token.IsCancellationRequested) return;
                preview.Value = null;
                status.Value = token.IsCancellationRequested ? Words.AuthorizationExpired : Words.PreviewExpired;
                RetireTerminal(terminal);
            }
            void Prepare()
            {
                if (!CanPreview() || !Valid()) return;
                program = bash.Value ? ContainerShell.Bash : ContainerShell.Sh;
                tty = !exec.Value;
                argv = custom.Value.Length > 0 ? custom.Value.TrimEnd('\r', '\n').ReplaceLineEndings("\n").Split('\n')
                    : tty ? null : [Command()];
                terminal.Paste = paste.Value;
                status.Value = Words.PreparingPreview;
                terminal.Pending = Preview();
            }
            Node Content() => Dynamic(() =>
            {
                if (status.Value != "") return Text(status.Value).Wrap().LiveRegion().TestId("terminal-status");
                var plan = preview.Value;
                var details = Text(() => $"{ConnectionLabel(lease)} · {(terminal.Identity == null ? destination : terminal.Description)}")
                    .Wrap().FontSize(12).SelectionArea();
                var spacing = 9;
                Node evidence = origin.Pod == null ? details : ScrollView(details).MaxHeight(186);
#if !FOREHOLD_WEB
                if (provider is EngineTerminalAttempt)
                {
                    evidence = ScrollView(details).MaxHeight(plan == null ? 185 : 240);
                    spacing = 5;
                }
#endif
                return Column(evidence,
                    Text(DockText("The shell may run as root, modify files and expose secrets.",
                        "Shell 可能以 root 身份运行，可修改文件并暴露敏感信息。")).Wrap().Color(ThemeColors.Caution),
                    plan == null ? Column(
                        RadioRow("Shell", group => [
                            group.RadioButton("/bin/sh", () => !bash.Value,
                                () => { bash.Value = false; custom.Value = ""; }).TestId("terminal-sh"),
                            group.RadioButton("/bin/bash", () => bash.Value,
                                () => { bash.Value = true; custom.Value = ""; }).TestId("terminal-bash")]),
                        CheckBox(DockText("Allow single-line paste", "允许单行粘贴"), () => paste.Value,
                            v => paste.Value = v).TestId("terminal-paste"),
                        TextArea(() => custom.Value, v => custom.Value = v)
                            .Header(DockText("Custom command · one argument per line", "自定义命令 · 每行一个参数"))
                            .MaxLength(8192).Height(84).TestId("terminal-argv"),
                        CheckBox(DockText("Exec once without TTY", "单次执行（无 TTY）"), () => exec.Value,
                            v => exec.Value = v).TestId("terminal-exec"),
                        Show(() => Options.ConfirmChanges, () => Button(Words.Preview, Prepare)
                            .Enabled(CanPreview).TestId("terminal-preview"))).Gap(5)
                    : Column(
                        Title($"{Command()} · " + (terminal.Paste ? DockText("Paste enabled", "允许粘贴")
                            : DockText("Paste disabled", "粘贴已禁用"))).TestId("terminal-ready"),
                        origin.Pod != null ?
                            Text(DockText("Input and output are unmasked.", "输入和输出均不脱敏。")).Wrap() :
                            Text($"{Words.Session} · {plan.Generation}").Wrap(),
                        Text($"{Words.Expires} · {plan.ExpiresAt:O}").Wrap()).Gap(4)).Gap(spacing).Width(450);
            });

            var options = new ContentDialog
            {
                Title = DockText("Terminal / Exec", "终端 / 执行命令"),
                Content = Content, PrimaryButtonText = DockText("Run", "运行"),
                IsPrimaryButtonEnabled = () => Confirmable() || !Options.ConfirmChanges && Valid() && CanPreview(),
                CloseButtonText = Words.Cancel
            };
            ContentDialogResult result;
            if (origin.Pod != null)
            {
                var dialog = ShowPodReview(options, lease.Lifetime);
                if (!dialog.IsCompleted && early != null) terminal.Pending = Identify(early);
                result = await dialog;
            }
            else
            {
                var dialog = Dialog.Show(options);
                if (!dialog.IsCompleted && early != null) terminal.Pending = Identify(early);
                result = await dialog;
            }
            if (result == ContentDialogResult.Primary && !Options.ConfirmChanges && existing == null && Valid())
            {
                direct = true;
                Prepare();
                await terminal.Pending;
            }
            timer.Cancel();
            if (result != ContentDialogResult.Primary || !Confirmable()) return;
            if (existing != null) { ActivateLog(existing); return; }
            if (!tty)
            {
                using var stdout = new ExecOutput();
                using var stderr = new ExecOutput();
                async Task Execute()
                {
                    var code = await provider.ExecAsync(stdout, stderr, token);
                    if (!Current()) return;
                    var output = (origin.Pod != null ? "stdout + stderr\n" : "stdout\n") + stdout +
                        (origin.Pod != null ? "" : "\nstderr\n" + stderr);
                    await ShowPodReview(new ContentDialog
                    {
                        Title = $"Exec · {label} · exit {code?.ToString() ?? Words.Unknown}",
                        Content = () => ScrollView(Text(output).Wrap().SelectionArea().Width(560).TestId("exec-output")).MaxHeight(380),
                        PrimaryButtonText = Words.Close, CloseButtonText = Words.Cancel, IsPrimaryButtonEnabled = () => true
                    }, token);
                }
                terminal.Pending = Execute();
                await terminal.Pending;
                return;
            }
            var tab = new LogTab(lease, $"{label} · {Command()}", []) { Terminal = terminal };
            tab.Busy.Value = true;
            if (!AttachTab(tab)) return;
            reviewingTerminal = null;
            WatchTerminal(tab, token);
            terminal.Pending = StartTerminal(tab, terminal, provider, token);
        }
        catch { if (IsMounted) Notice = Words.Reselect; }
        finally
        {
            if (terminal != null && reviewingTerminal == terminal) RetireTerminal(terminal);
        }
    }
}
