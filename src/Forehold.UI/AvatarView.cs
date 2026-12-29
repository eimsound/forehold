using Forehold.Connections;
using Fuju.Accessibility;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    static string AvatarText(string en, string zh) => Chinese ? zh : en;

    static (VectorPath Path, string Label) IconInfo(AvatarIcon icon) => icon switch
    {
        AvatarIcon.Cloud => (I.Cloud20Regular, AvatarText("Cloud", "云")),
        AvatarIcon.Box => (I.Box20Regular, AvatarText("Container", "容器")),
        AvatarIcon.Database => (I.Database20Regular, AvatarText("Database", "数据库")),
        AvatarIcon.Globe => (I.Globe20Regular, AvatarText("Network", "网络")),
        AvatarIcon.Terminal => (I.WindowConsole20Regular, AvatarText("Terminal", "终端")),
        AvatarIcon.Shield => (I.Shield20Regular, AvatarText("Security", "安全")),
        AvatarIcon.Rocket => (I.Rocket20Regular, AvatarText("Release", "发布")),
        AvatarIcon.Branch => (I.BranchFork20Regular, AvatarText("Branch", "分支")),
        AvatarIcon.Apps => (I.Apps20Regular, AvatarText("Apps", "应用")),
        _ => (I.Server20Regular, AvatarText("Server", "服务器"))
    };

    // Each mounted view owns its texture. An offscreen/recycled row releases it.
    sealed class Thumbnail(Avatar avatar, float size) : Component
    {
        Bitmap? bitmap;

        protected override Node Build()
        {
            bitmap = new Bitmap(avatar.Side, avatar.Side, avatar.Pixels);
            return Canvas(c => c.DrawImage(bitmap, new Rect(0, 0, size, size), new CornerRadii(size / 4)))
                .Width(size).Height(size);
        }

        protected override void OnUnmount()
        {
            bitmap?.Dispose();
            base.OnUnmount();
        }
    }

    Node ClusterAvatar(Profile p, float size = 30, Func<bool>? selected = null) =>
        AvatarView(Name(p), files.AvatarFor(p.Id), size, selected);

    static Node AvatarView(string name, Avatar avatar, float size, Func<bool>? selected = null)
    {
        bool Active() => selected?.Invoke() == true;
        if (avatar.Pixels != null)
        {
            var picture = new Thumbnail(avatar, size).Width(size).Height(size).TestId("avatar-picture");
            return selected == null ? picture : Row(picture).Padding(2).CornerRadius(size / 4 + 3)
                .Border(2, () => Active() ? Blue : ClearFill);
        }
        var icon = avatar.Icon;
        return Row(icon == AvatarIcon.Auto
                ? Text(Avatar.Initials(name)).FontSize(size * .4f).FontWeight(600).MaxLines(1)
                : Glyph(IconInfo(icon).Path, size * .67f))
            .Width(size).Height(size).CornerRadius(size / 4).AlignItems(Align.Center).Justify(Justify.Center)
            .Background(() => Active() ? Blue : Tint).Foreground(() => Active() ? ThemeColors.OnAccent : Blue)
            .TestId($"avatar-{icon}");
    }

    Node IconOption(AvatarIcon icon)
    {
        var (path, label) = IconInfo(icon);
        bool Selected() => SelectedIcon == icon;
        return Row(Glyph(path, 21)).AlignItems(Align.Center).Justify(Justify.Center)
            .Grow().Height(38).CornerRadius(6).Background(() => Selected() ? Blue : Paper)
            .Foreground(() => Selected() ? ThemeColors.OnAccent : ThemeColors.Foreground)
            .Selectable(Selected, () => SelectedIcon = icon, enterSelects: true)
            .Role(SemanticRole.RadioButton).AccessibleName(label).ToolTip(label)
            .Hover(s => s.Border(1, Blue)).FocusVisible(s => s.FocusVisual()).TestId($"choose-{icon}");
    }
}
