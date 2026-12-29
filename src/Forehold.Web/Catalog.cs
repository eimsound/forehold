global using static Forehold.Desktop.WebFields;
using Forehold.Connections;

namespace Forehold.Desktop;

// The desktop helper is defined alongside the native installer, which Web omits.
internal static class WebFields
{
    internal static Node ReviewField(string label, string value) =>
        Row(Text(label).FontSize(12).Color(ThemeColors.ForegroundSecondary).Wrap().Width(92),
            Text(value).Wrap().Grow()).Gap(8).AlignSelf(Align.Stretch);
}

internal sealed partial class Shell
{
    static Node InstallationEntry() => Text(MainApp.Web.InstallHint).Wrap().Color(Muted).FontSize(12);
}
