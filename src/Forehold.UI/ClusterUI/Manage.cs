using System.Globalization;
using System.Text;
using Forehold.Connections;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    [State] internal partial string NamespacePreference { get; set; } = "";
    enum AvatarMode { Auto, Icon, Picture }
    [State] private partial AvatarMode Mode { get; set; }
    [State] private partial AvatarIcon SelectedIcon { get; set; }
    [State] internal partial Avatar? Picture { get; set; }

    Avatar PreviewAvatar => Mode switch
    {
        AvatarMode.Icon => new(SelectedIcon),
        AvatarMode.Picture when Picture != null => Picture,
        _ => Avatar.Automatic
    };

    void EditCluster(Profile p)
    {
        if (!IsActiveWorkspace || Saving || connectionDialog != null) return;
        editing = p;
        Production = p.Production;
        NamespacePreference = p.PreferredNamespace ?? "";
        DraftName = p.Label == files.OriginalLabel(p) ? "" : p.Label ?? "";
        var avatar = files.AvatarFor(p.Id);
        Picture = avatar.Pixels == null ? null : avatar;
        SelectedIcon = avatar.Icon == AvatarIcon.Auto ? AvatarIcon.Server : avatar.Icon;
        Mode = Picture != null ? AvatarMode.Picture : avatar.Icon == AvatarIcon.Auto ? AvatarMode.Auto : AvatarMode.Icon;
        Removing = false;
        FormError = "";
        ShowConnection(new(ConnectionStep.Cluster, Words.ManageKubernetesConnection, ManageCluster, 528, 568));
    }

    static string ImageHint => AvatarText(
        "Still PNG, JPEG or WebP where supported. Up to 2 MiB, 4096 px per side and 4,194,304 pixels. Center crop, no upload.",
        "静态 PNG、JPEG 或系统支持的 WebP。最大 2 MiB，单边最多 4096 像素，总计不超过 4,194,304 像素。居中裁剪，不上传。");

    async Task PickPicture()
    {
        if (Saving || Mode != AvatarMode.Picture) return;
        FormError = "";
        Saving = true;
        var token = Unmounted;
        try
        {
            var picture = await PickAvatarAsync(token);
            if (picture == null) return;
            if (IsMounted && AtConnection(ConnectionStep.Cluster)) Picture = picture;
        }
        catch
        {
            if (IsMounted) FormError = AvatarText("Cannot read this image. Choose another file.", "无法读取图片，请重新选择。");
        }
        finally { Saving = false; }
    }

    internal static bool ValidAlias(string label)
    {
        if (label.Length > 48) return false;
        for (int i = 0; i < label.Length;)
        {
            if (!Rune.TryGetRuneAt(label, i, out var rune)) return false;
            var category = Rune.GetUnicodeCategory(rune);
            if (category is UnicodeCategory.Control or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                return false;
            // Keep joined emoji intact while rejecting directional overrides and other format controls.
            if (category == UnicodeCategory.Format && (rune.Value != 0x200d || i == 0 || i == label.Length - 1))
                return false;
            i += rune.Utf16SequenceLength;
        }
        return true;
    }

    async Task SaveCluster(bool remove)
    {
        if (Saving || editing is not { Target: KubeconfigTarget } p ||
            !remove && Mode == AvatarMode.Picture && Picture == null) return;
        Saving = true;
        try
        {
            var label = DraftName.Trim();
            var original = files.OriginalLabel(p);
            if (!remove && !ValidAlias(label) && label != p.Label) { FormError = Words.InvalidName; return; }
            Profile? next = remove ? null : new(p.Id, p.LocalPath, p.Context, p.Target,
                label.Length == 0 || label == (original ?? p.Context) ? original : label, Production, NamespacePreference.Trim() is "" ? null : NamespacePreference.Trim());
            if (!CanChangeProfiles(p, message => FormError = message, next)) return;
            var avatar = remove ? Avatar.Automatic : PreviewAvatar;
            var profiles = (await files.ChangeAsync(p, next, avatar)).Where(Supported).ToArray();
            await PublishProfiles(profiles, p, next);
            Picture = null;
        }
        catch (AvatarLimitException)
        {
            FormError = AvatarText("Image storage is full (8 MiB). Reset another picture first.",
                "头像存储空间已满（8 MiB）。请先重置其他图片。");
        }
        catch { FormError = Words.ClusterSaveFailed; }
        finally { Saving = false; }
    }

    Node AvatarPicker()
    {
        Node Option(RadioGroup group, AvatarMode mode, string label) => group.RadioButton(label, () => Mode == mode, () =>
        {
            FormError = "";
            Mode = mode;
        }).TestId($"mode-{mode}");

        return Column(
            RadioRow(AvatarText("Avatar", "头像"), group => [
                Option(group, AvatarMode.Auto, AvatarText("Automatic", "自动")),
                Option(group, AvatarMode.Icon, AvatarText("Built-in icon", "内置图标")),
                Option(group, AvatarMode.Picture, AvatarText("Local image", "本地图片"))]),
            Dynamic(() => Mode switch
            {
                AvatarMode.Icon => Column(Enum.GetValues<AvatarIcon>().Skip(1).Chunk(5)
                    .Select(group => Row(group.Select(IconOption).ToArray()).Gap(6)).ToArray()).Gap(6),
                AvatarMode.Picture => Column(
                    Button(() => Picture == null ? AvatarText("Choose image", "选择图片") : AvatarText("Replace image", "更换图片"),
                        PickPicture).TestId("pick-avatar"),
                    Text(ImageHint).FontSize(12).Color(Muted).Wrap()).Gap(8),
                _ => Text(AvatarText("Initials follow the display name. A Han name uses its first character.",
                    "根据显示名称生成缩写，中文名称取首字。")).FontSize(12).Color(Muted).Wrap()
            })).Gap(10);
    }

    Node ManageCluster()
    {
        var p = editing!;
        var original = files.OriginalLabel(p) ?? p.Context!;
        string PreviewName() => Removing ? Name(p) : DraftName.Trim() is { Length: > 0 } alias ? alias : original;
        Node PreviewImage()
        {
            var avatar = Removing ? files.AvatarFor(p.Id) : PreviewAvatar;
            // Only automatic initials depend on the alias. Keep a mounted bitmap while typing.
            return AvatarView(avatar == Avatar.Automatic ? PreviewName() : "", avatar, 40);
        }

        var form = Column(
            Row(Dynamic(PreviewImage), Column(
                Text(PreviewName).FontSize(14).FontWeight(600).MaxLines(1).TestId("alias-preview"),
                Text($"{Words.Context} · {p.Context}").FontSize(12).Wrap().Color(Muted).SelectionArea()).Gap(4).Grow())
                .Gap(12).AlignItems(Align.Center),
            Text(p.LocalPath).Wrap().SelectionArea(),
            Show(() => !Removing, () => Column(
                TextField(() => DraftName, value => DraftName = value).MaxLength(Math.Max(48, p.Label?.Length ?? 0))
                    .Header(AvatarText("Alias", "别名")).Placeholder(original).AlignSelf(Align.Stretch).TestId("cluster-name"),
                Text(AvatarText($"Leave blank to restore {original}.", $"原名为 {original}，留空恢复原名。"))
                    .Wrap().Color(Muted).FontSize(12),
                CheckBox(Words.MarkAsProduction, () => Production, v => Production = v).TestId("cluster-production"),
                TextField(() => NamespacePreference, v => NamespacePreference = v)
                    .Header(Words.SuggestedNamespace).MaxLength(63).TestId("cluster-namespace"),
                AvatarPicker(),
                SubtleButton(AvatarText("Reset name and avatar", "重置名称和头像"), () =>
                {
                    DraftName = FormError = "";
                    Mode = AvatarMode.Auto;
                    SelectedIcon = AvatarIcon.Server;
                    Picture = null;
                }).TestId("reset-avatar")).Gap(12)),
#if FOREHOLD_WEB
            Text(AvatarText("The avatar is local to this tab.", "头像仅在当前标签页有效。")).Wrap().Color(Muted),
#endif
            Show(() => Removing, () => Text(Words.ClusterDisconnectWarning).Wrap().Color(Muted).FontSize(12)))
            .Padding(start: 24, end: 24, bottom: 12).Gap(12);
        return Column(ScrollView(form).Grow(), HRule(), Column(
            Show(() => FormError != "", () => Text(() => FormError).Wrap().Color(ThemeColors.Critical)),
            Show(() => Removing, () => Row(Title(Words.RemoveThisConnection), Spacer(),
                Button(Words.Cancel, () => Removing = false),
                AccentButton(Words.ConfirmRemoval, () => SaveCluster(true)).TestId("confirm-remove")).Gap(8),
                () => Row(SubtleButton(Words.RemoveConnection, () => Removing = true).Foreground(ThemeColors.Critical).TestId("remove"),
                    Spacer(), Button(Words.Cancel, CancelConnection).TestId("cancel-cluster"),
                    AccentButton(Words.Save, () => SaveCluster(false)).TestId("save")
                        .Enabled(() => Mode != AvatarMode.Picture || Picture != null)).Gap(8)))
            .Padding(24, 14).Gap(10));
    }
}
