using System.Text;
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

    Theme Colors(Theme inherited)
    {
        var theme = appearance.CodeTheme(inherited, appearance.TerminalScheme, appearance.ConsoleSize);
        return appearance.TerminalScheme switch
        {
            Scheme.Nord => TerminalPalette.Nord.Apply(theme),
            Scheme.Dracula => TerminalPalette.Dracula.Apply(theme),
            Scheme.Solarized => TerminalPalette.SolarizedLight.Apply(theme),
            _ => theme
        };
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
            .ReserveKey(key => key.Key == NamedKey.F6 || IsPaste(key))
            .AccessibleName(Chinese ? "终端" : "Terminal")
            .Font(appearance.Mono).FontSize(appearance.ConsoleSize).Theme(Colors)
            .OnFocusChanged(_ => focusVersion++)
            .OnError(_ => { if (IsMounted) Notice = Chinese ? "终端操作失败" : "Terminal operation failed"; });
        view.OnKeyDown(e =>
        {
            if (e.Key == NamedKey.F6)
            {
                e.Handled = true;
                window.MoveFocus(e.Modifiers.HasFlag(KeyModifiers.Shift));
            }
            else if (IsPaste(e.Event))
            {
                e.Handled = true;
                if (!e.IsRepeat && !pasting && owner.Status == ConsoleStatus.Connected)
                    _ = PasteAsync(view, focusVersion, Unmounted);
            }
        });
        return Column(Row(status, Text(() => Notice).FontSize(12).LiveRegion().Grow()).Gap(8), view.Grow()).Gap(3);
    }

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
