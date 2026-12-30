using System.Runtime.InteropServices.JavaScript;
using Forehold.Connections;

namespace Forehold.Desktop;

internal sealed partial class DesktopFiles
{
    readonly Avatars avatars = new();
    internal Avatar AvatarFor(Guid id) => avatars[id];
    internal string? OriginalLabel(Profile p) => null;

    // Fuju's Web FileItem buffers the entire blob before returning its stream.
    [JSImport("globalThis.forehold.pickAvatar")]
    private static partial Task<JSObject> PickAvatar(int limit);

    internal static async Task<byte[]> PickAvatar()
    {
        using var result = await PickAvatar(AvatarImage.MaxBytes);
        return result.GetPropertyAsByteArray("bytes") ?? [];
    }

    public async Task<Profile[]> ChangeAsync(Profile previous, Profile? replacement, Avatar? avatar)
    {
        var profiles = await ChangeAsync(previous, replacement);
        if (avatar != null || replacement == null)
            avatars.Put(previous.Id, replacement == null ? Avatar.Automatic : avatar!);
        return profiles;
    }

    static readonly Setting<int> Theme = AppSettings.Int("theme", (int)ThemeMode.System);
    static readonly Setting<int> Language = AppSettings.Int("language", (int)LanguageChoice.System);
    static readonly Setting<bool> Compact = AppSettings.Bool("compact", false);

    static readonly Setting<string> PreferencesJson = AppSettings.String("appearance");
    internal static Appearance AppearanceSettings() => PreferencesJson.Value.Length > 0
        ? Appearance.Decode(PreferencesJson.Value) : new(
        Enum.IsDefined((ThemeMode)Theme.Value) ? (ThemeMode)Theme.Value : ThemeMode.System,
        Compact.Value,
        Enum.IsDefined((LanguageChoice)Language.Value) ? (LanguageChoice)Language.Value : LanguageChoice.System);

    public Appearance Preferences() => AppearanceSettings();

    static readonly Setting<string> Pages = AppSettings.String("workspace-pages");
    internal string ReadPages() => Pages.Value;
    internal void SavePages(string json) => Pages.Value = json;

    public void Save(Appearance value) => PreferencesJson.Value = value.Encode();
}
