using System.Text.Json;
using System.Text.Json.Serialization;
using Fuju.Editor;
using Fuju.Terminal;

namespace Forehold.Desktop;

internal enum Scheme { System, Light, Dark, Nord, Dracula, Solarized }

internal sealed record Appearance(ThemeMode Theme = ThemeMode.System, bool Compact = false,
    LanguageChoice Language = LanguageChoice.System)
{
    internal static readonly uint[] Accents = [0x0f6cbd, 0x5056b8, 0x7847b0, 0xb33270, 0xc04138, 0xb34e0a, 0x19764a, 0x00777c];
    public int Accent { get; init; }
    public bool Navigation { get; init; } = true;
    public bool ConfirmChanges { get; init; } = true;
    public bool ShowIssues { get; init; } = true;
    public string UiFont { get; init; } = "";
    public string MonoFont { get; init; } = "";
    public int EditorSize { get; init; } = 14;
    public int ConsoleSize { get; init; } = 14;
    public Scheme EditorScheme { get; init; }
    public Scheme LogScheme { get; init; }
    public Scheme TerminalScheme { get; init; }
    public bool LineNumbers { get; init; }

    internal FontFamily Interface => UiFont.Length == 0 ? FontFamily.System : new(UiFont);
    internal FontFamily Mono => MonoFont.Length == 0 ? FontFamily.Monospace : new(MonoFont, "monospace");
    internal static bool ValidFont(string? value) => value is { Length: <= 80 } &&
        value.All(c => char.IsLetterOrDigit(c) || " ._+-".Contains(c));

    internal string Encode() => JsonSerializer.Serialize(this, SettingsJson.Default.Appearance);
    internal static Appearance Decode(string text)
    {
        if (text.Length > 4096) return new();
        try
        {
            var a = JsonSerializer.Deserialize(text, SettingsJson.Default.Appearance);
            return a is { Accent: >= 0, EditorSize: >= 11 and <= 16, ConsoleSize: >= 11 and <= 16 }
                && a.Accent < Accents.Length && ValidFont(a.UiFont) && ValidFont(a.MonoFont)
                && Enum.IsDefined(a.Language) && a.Theme is ThemeMode.Light or ThemeMode.Dark or ThemeMode.System
                && Enum.IsDefined(a.EditorScheme) && Enum.IsDefined(a.LogScheme) && Enum.IsDefined(a.TerminalScheme)
                ? a : new();
        }
        catch (JsonException) { return new(); }
    }

    internal Theme ConsoleTheme(Theme inherited, Scheme scheme)
    {
        var theme = CodeTheme(inherited, scheme, ConsoleSize);
        return scheme switch
        {
            Scheme.Nord => TerminalPalette.Nord.Apply(theme),
            Scheme.Dracula => TerminalPalette.Dracula.Apply(theme),
            Scheme.Solarized => TerminalPalette.SolarizedLight.Apply(theme),
            _ => theme
        };
    }

    internal Theme LogTheme(Theme inherited)
    {
        var theme = ConsoleTheme(inherited, LogScheme);
        return theme.With(b => b.Set(TerminalTheme.Foreground, theme.Get(EditorTokens.Foreground))
            .Set(TerminalTheme.Background, theme.Get(EditorTokens.Background)));
    }

    internal Theme CodeTheme(Theme inherited, Scheme scheme, int size)
    {
        var theme = inherited.Variant == ThemeVariant.HighContrast ? inherited : scheme switch
        {
            Scheme.Light or Scheme.Solarized => inherited.WithVariant(ThemeVariant.Light),
            Scheme.Dark or Scheme.Nord or Scheme.Dracula => inherited.WithVariant(ThemeVariant.Dark),
            _ => inherited
        };
        var style = new TextStyle(Mono, size, size + 6);
        return theme.With(b =>
        {
            b.Set(ThemeTextStyles.Code, style).Set(EditorTokens.Text, style);
            if (theme.Variant == ThemeVariant.HighContrast) return;
            var (background, foreground) = scheme switch
            {
                Scheme.Nord => (0x2e3440, 0xeceff4),
                Scheme.Dracula => (0x282a36, 0xf8f8f2),
                Scheme.Solarized => (0xfdf6e3, 0x455c64),
                _ => theme.IsDark ? (0x1e1e1e, 0xe0e0e0) : (0xffffff, 0x24292f)
            };
            b.Set(EditorTokens.Background, Color.Hex((uint)background)).Set(EditorTokens.Foreground, Color.Hex((uint)foreground))
                .Set(EditorTokens.Caret, Color.Hex((uint)foreground));
        });
    }
}

[JsonSerializable(typeof(Appearance))]
internal partial class SettingsJson : JsonSerializerContext;
