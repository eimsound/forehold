using System.Text.Json;
using System.Text.Json.Serialization;
using Fuju.Editor;
using Fuju.Terminal;

namespace Forehold.Desktop;

// Numeric values are persisted. Keep the original six in their existing order.
internal enum Scheme
{
    System, Light, Dark, Nord, Dracula, Solarized,
    CatppuccinFrappe, CatppuccinLatte, CatppuccinMacchiato, CatppuccinMocha,
    GruvboxDark, GruvboxLight, RosePine, RosePineDawn, RosePineMoon, SolarizedDark,
    TokyoNight, TokyoNightDay, TokyoNightMoon, TokyoNightStorm
}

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

    internal static readonly TerminalPalette[] Palettes =
    [
        TerminalPalette.Nord, TerminalPalette.Dracula, TerminalPalette.SolarizedLight,
        TerminalPalette.CatppuccinFrappe, TerminalPalette.CatppuccinLatte,
        TerminalPalette.CatppuccinMacchiato, TerminalPalette.CatppuccinMocha,
        TerminalPalette.GruvboxDark, TerminalPalette.GruvboxLight,
        TerminalPalette.RosePine, TerminalPalette.RosePineDawn, TerminalPalette.RosePineMoon,
        TerminalPalette.SolarizedDark, TerminalPalette.TokyoNight, TerminalPalette.TokyoNightDay,
        TerminalPalette.TokyoNightMoon, TerminalPalette.TokyoNightStorm
    ];

    internal Theme ConsoleTheme(Theme inherited, Scheme scheme) => CodeTheme(inherited, scheme, ConsoleSize);

    internal Theme LogTheme(Theme inherited) => ConsoleTheme(inherited, LogScheme);

    internal Theme CodeTheme(Theme inherited, Scheme scheme, int size)
    {
        var style = new TextStyle(Mono, size, size + 6);
        if (inherited.Variant == ThemeVariant.HighContrast)
            return inherited.With(b => b.Set(ThemeTextStyles.Code, style).Set(EditorTokens.Text, style));

        var theme = scheme switch
        {
            Scheme.System => inherited,
            Scheme.Light or Scheme.Solarized or Scheme.CatppuccinLatte or Scheme.GruvboxLight or
                Scheme.RosePineDawn or Scheme.TokyoNightDay => inherited.WithVariant(ThemeVariant.Light),
            _ => inherited.WithVariant(ThemeVariant.Dark)
        };
        var custom = scheme >= Scheme.Nord;
        if (custom) theme = Palettes[scheme - Scheme.Nord].Apply(theme);
        return theme.With(b =>
        {
            b.Set(ThemeTextStyles.Code, style).Set(EditorTokens.Text, style);
            if (!custom)
            {
                var foreground = Color.Hex(theme.IsDark ? 0xe0e0e0u : 0x24292fu);
                var background = Color.Hex(theme.IsDark ? 0x1e1e1eu : 0xffffffu);
                b.Set(EditorTokens.Background, background).Set(EditorTokens.Foreground, foreground)
                    .Set(EditorTokens.Caret, foreground).Set(TerminalTheme.Foreground, foreground)
                    .Set(TerminalTheme.Background, background);
                return;
            }
            var ink = theme.Get(TerminalTheme.Foreground);
            var paper = theme.Get(TerminalTheme.Background);
            Color Accent(int index) => theme.Get(TerminalTheme.Ansi(index));
            b.Set(EditorTokens.Background, paper).Set(EditorTokens.Foreground, ink)
                .Set(EditorTokens.Caret, theme.Get(TerminalTheme.Cursor))
                .Set(EditorTokens.Selection, theme.Get(TerminalTheme.Selection).WithAlpha(.65f))
                .Set(EditorTokens.InactiveSelection, ink.WithAlpha(.16f))
                .Set(EditorTokens.SelectedText, ink).Set(EditorTokens.CurrentLine, ink.WithAlpha(.06f))
                .Set(EditorTokens.CurrentLineNumber, ink).Set(EditorTokens.LineNumber, ink.WithAlpha(.72f))
                .Set(EditorTokens.Keyword, Accent(5)).Set(EditorTokens.Type, Accent(6))
                .Set(EditorTokens.Function, Accent(4)).Set(EditorTokens.Property, Accent(4))
                .Set(EditorTokens.Attribute, Accent(6)).Set(EditorTokens.Tag, Accent(5))
                .Set(EditorTokens.String, Accent(2)).Set(EditorTokens.Number, Accent(3))
                .Set(EditorTokens.Constant, Accent(5)).Set(EditorTokens.Escape, Accent(6))
                .Set(EditorTokens.Operator, Accent(6)).Set(EditorTokens.Punctuation, ink)
                .Set(EditorTokens.Comment, ink.WithAlpha(.72f)).Set(EditorTokens.Error, Accent(1))
                .Set(EditorTokens.Warning, Accent(3)).Set(EditorTokens.Information, Accent(4))
                .Set(EditorTokens.AddedLineBackground, Accent(2).WithAlpha(.14f))
                .Set(EditorTokens.RemovedLineBackground, Accent(1).WithAlpha(.14f));
        });
    }
}

[JsonSerializable(typeof(Appearance))]
[JsonSerializable(typeof(PageHistory))]
internal partial class SettingsJson : JsonSerializerContext;
