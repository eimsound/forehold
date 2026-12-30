using System.Text;
using Fuju.Editor;
using Fuju.Platform;
using Fuju.Terminal;

namespace Forehold.Desktop;

internal sealed partial class TerminalPane(ConsoleSession owner, TerminalSession terminal,
    Appearance appearance, bool allowPaste) : Component
{
    [State] private partial string Notice { get; set; } = "";
    ConsoleStatus displayed;
    int focusVersion;
    bool pasting;
    AppWindow window = null!;

    protected override void OnMount()
    {
        base.OnMount();
        window = AppWindow.Of(this);
        owner.Changed += Refresh;
        // EOF or a connection failure can race the initial Build.
        if (displayed != owner.Status) Refresh();
    }

    void Refresh() => window.Post(() => { if (IsMounted && displayed != owner.Status) Rebuild(); });

    protected override void OnUnmount()
    {
        owner.Changed -= Refresh;
        base.OnUnmount();
    }

    string Status(ConsoleStatus state) => state switch
    {
        ConsoleStatus.Connected => Chinese ? "已连接 · F6 移出焦点" : "Connected · F6 to move focus",
        ConsoleStatus.Failed => Chinese ? "终端连接失败" : "Terminal connection failed",
        ConsoleStatus.Closed => Chinese ? "终端已关闭" : "Terminal closed",
        _ when owner.ExitCode is int code => Chinese ? $"已退出，退出码 {code}" : $"Exited with code {code}",
        _ => Chinese ? "已断开，退出码未知" : "Disconnected, exit code unknown"
    };

    protected override Node Build()
    {
        var state = displayed = owner.Status;
        var status = Text(Status(state)).FontSize(12).MaxLines(1).LiveRegion();
        if (state == ConsoleStatus.Closed) return status;
        var view = TerminalUI.Terminal(terminal).CopyOnSelect(false).ReadOnly(state != ConsoleStatus.Connected)
            .ReserveKey(key => key.Key == NamedKey.F6 || IsPaste(key) || IsFind(key))
            .AccessibleName(Chinese ? "终端" : "Terminal")
            .Font(appearance.Mono).FontSize(appearance.ConsoleSize)
            .Theme(t => appearance.ConsoleTheme(t, appearance.TerminalScheme))
            .OnFocusChanged(_ => focusVersion++)
            .OnError(_ => { if (IsMounted) Notice = Chinese ? "终端操作失败" : "Terminal operation failed"; });
        var query = new Signal<string>("");
        var pending = new Signal<bool>(false);
        var missing = new Signal<bool>(false);
        int request = 0;
        async Task Find(string text, bool backwards = false)
        {
            query.Value = text;
            int current = ++request;
            pending.Value = text.Length > 0;
            missing.Value = false;
            try
            {
                // A new Fuju search cancels the preceding scan. Detached panes must
                // not publish its result into a replacement terminal.
                var found = await view.SearchAsync(text, backwards, Unmounted);
                if (view.IsMounted && current == request) missing.Value = text.Length > 0 && !found;
            }
            catch (OperationCanceledException) when (!IsMounted) { }
            finally { if (view.IsMounted && current == request) pending.Value = false; }
        }
        void Clear()
        {
            _ = Find("");
            view.Focus();
        }
        var strings = EditorStrings.Current;
        var search = TextField(() => query.Value, value => _ = Find(value))
            .Placeholder(strings.Find).MaxLength(256).AccessibleName(strings.Find)
            .ToolTip(OperatingSystem.IsMacOS() ? "⌘ F" : "Ctrl+Shift+F")
            .Width(166).Height(30).TestId("terminal-find")
            .Shortcut(new(Key.Enter), () => _ = Find(query.Value))
            .Shortcut(new(Key.Enter, KeyModifiers.Shift), () => _ = Find(query.Value, true))
            .Shortcut(new(Key.Escape), Clear);
        view.OnKeyDown(e =>
        {
            if (e.Key == NamedKey.F6)
            {
                e.Handled = true;
                window.MoveFocus(e.Modifiers.HasFlag(KeyModifiers.Shift));
            }
            else if (IsFind(e.Event))
            {
                e.Handled = true;
                search.Focus();
            }
            else if (IsPaste(e.Event))
            {
                e.Handled = true;
                if (!e.IsRepeat && !pasting && owner.Status == ConsoleStatus.Connected)
                    _ = PasteAsync(view, focusVersion, Unmounted);
            }
        });
        var tone = state == ConsoleStatus.Connected ? ThemeColors.Success :
            state == ConsoleStatus.Failed ? ThemeColors.Critical : ThemeColors.ForegroundSecondary;
        return Column(Row(Icon(I.Circle20Filled).Color(tone).Width(8).Height(8),
                status.ToolTip(Status(state)).Grow(),
                Show(() => pending.Value, () => ProgressRing().Width(16).Height(16).AccessibleName(Words.Filtering)),
                Show(() => missing.Value, () => Text(strings.NoResults).FontSize(12).LiveRegion().TestId("terminal-no-match")),
                search,
                SubtleIconButton(I.ChevronUp20Regular, strings.PreviousMatch, () => _ = Find(query.Value, true))
                    .Enabled(() => query.Value.Length > 0),
                SubtleIconButton(I.ChevronDown20Regular, strings.NextMatch, () => _ = Find(query.Value))
                    .Enabled(() => query.Value.Length > 0).TestId("terminal-find-next"),
                Show(() => query.Value.Length > 0, () => SubtleIconButton(I.Dismiss20Regular, Words.ClearFilters, Clear)),
                SubtleIconButton(I.ArrowDown20Regular, Words.LatestLine, view.ScrollToBottom))
                .AlignItems(Align.Center).Gap(4),
            Text(() => Notice).FontSize(12).Color(ThemeColors.Critical).LiveRegion().Wrap().Visible(() => Notice != ""),
            view.Grow()).Gap(3);
    }

    // Leave Ctrl+F and all unmodified input available to foreground shell programs.
    static bool IsFind(KeyEvent key) => (key.Key.EqualsIgnoringCase('f') || key.Code == KeyCode.KeyF) &&
        key.Modifiers == (OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control | KeyModifiers.Shift);

    static bool IsPaste(KeyEvent key) =>
        ((key.Key.EqualsIgnoringCase('v') || key.Code == KeyCode.KeyV) &&
            (key.Modifiers.HasFlag(KeyModifiers.Meta) ||
             key.Modifiers.HasFlag(KeyModifiers.Control | KeyModifiers.Shift))) ||
        ((key.Key == NamedKey.Insert || key.Code == KeyCode.Insert) && key.Modifiers.HasFlag(KeyModifiers.Shift));

    // No clipboard reads without a user gesture and explicit host opt-in. Never
    // carry a pending paste across focus changes, tab replacement or teardown.
    async Task PasteAsync(TerminalNode view, int version, CancellationToken token)
    {
        if (!allowPaste || window.Clipboard is not { } clipboard)
        {
            Notice = Chinese ? "粘贴已禁用" : "Paste disabled";
            return;
        }
        pasting = true;
        try
        {
            var text = await clipboard.GetTextAsync(token);
            if (token.IsCancellationRequested || !view.IsFocused || focusVersion != version ||
                owner.Status != ConsoleStatus.Connected || string.IsNullOrEmpty(text)) return;
            if (Encoding.UTF8.GetByteCount(text) > 65536 || text.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029'))
            {
                Notice = Chinese ? "只能粘贴不超过 64 KiB 的单行纯文本" : "Paste a single line of plain text up to 64 KiB";
                return;
            }
            Notice = "";
            // Once submitted the entire write belongs to the session. Unmounting
            // mid-write would otherwise abort the container connection.
            await terminal.PasteAsync(text);
        }
        catch { if (!token.IsCancellationRequested) Notice = Chinese ? "粘贴失败" : "Paste failed"; }
        finally { pasting = false; }
    }
}
