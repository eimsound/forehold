using System.Buffers.Binary;
using Forehold.Connections;
using Xunit;

namespace Forehold.Desktop.Tests.ClusterUI;

public sealed partial class Interactions
{
    // Red, green and blue pixels in a single row.
    static byte[] Stripe => Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAMAAAABCAIAAACUgoPjAAAADklEQVR4nGP4z8DAAMYADvsC/gkcFjQAAAAASUVORK5CYII=");

    [Theory]
    [InlineData(" - /. ", "?")]
    [InlineData(" 北京-test", "北")]
    [InlineData("𠮷野", "𠮷")]
    [InlineData("a\u0308.bc", "A\u0308B")]
    [InlineData("👩🏽‍💻dev", "👩🏽‍💻D")]
    [InlineData("🇬🇧/east", "🇬🇧E")]
    [InlineData("east\u3000west", "EW")]
    [InlineData("e_", "E")]
    [InlineData("A_//B_C", "AB")]
    public void AvatarInitials(string name, string initials) => Assert.Equal(initials, Avatar.Initials(name));

    [Fact]
    public async Task AvatarLimits()
    {
        Assert.False(Shell.ValidAlias("a\u202eb"));
        Assert.False(Shell.ValidAlias("\ud800"));
        Assert.False(Shell.ValidAlias(new string('a', 49)));
        Assert.True(Shell.ValidAlias("👩🏽‍💻dev"));
        var png = Stripe;
        BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(16), 4097);
        Assert.Throws<InvalidDataException>(() => AvatarImage.Inspect(png));
        BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(16), 4096);
        BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(20), 1025);
        Assert.Throws<InvalidDataException>(() => AvatarImage.Inspect(png));
        var animated = Stripe;
        "acTL"u8.CopyTo(animated.AsSpan(37));
        Assert.Throws<InvalidDataException>(() => AvatarImage.Inspect(animated));
        Assert.Throws<InvalidDataException>(() => AvatarImage.Inspect("<svg viewBox='0 0 10 10'/>"u8));
        Assert.Throws<InvalidDataException>(() => AvatarImage.Inspect("https://example.invalid/image.png"u8));
        Assert.Throws<InvalidDataException>(() => AvatarImage.Inspect(Stripe[..36]));
        Assert.Throws<InvalidDataException>(() => AvatarImage.Inspect([255,216,255,192,0,8,8,32,0,32,0,0,255,218,0,2]));
        Assert.Throws<InvalidDataException>(() => AvatarImage.Inspect("RIFF\x12\0\0\0WEBPVP8X\n\0\0\0\x02\0\0\0\0\0\0\0\0\0"u8));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            AvatarImage.Read(new MemoryStream(new byte[AvatarImage.MaxBytes + 1]), default));

        var store = new Avatars();
        var picture = new Avatar(Pixels: new byte[128 * 128 * 4]);
        var first = Guid.NewGuid();
        store.Put(first, picture);
        for (int i = 1; i < Avatars.Budget / picture.Pixels!.Length; i++) store.Put(Guid.NewGuid(), picture);
        Assert.Throws<AvatarLimitException>(() => store.Put(Guid.NewGuid(), picture));
        store.Put(first, Avatar.Automatic);
        store.Put(Guid.NewGuid(), picture);
        Assert.Throws<InvalidDataException>(() => store.Put(first, new(Pixels: new byte[7])));
    }

    [Fact]
    public async Task AvatarDecodeStaticFormats()
    {
        var png = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Assets", "forehold.png"));
        var avatar = await AvatarImage.Decode(png, new Fuju.Imaging.PngDecoder(), default);
        Assert.Equal(128, avatar.Side);
#if FUJU_LINUX_TEST
        // The same RGB stripe encoded as JPEG, lossless WebP and lossy WebP.
        foreach (var encoded in new[]
        {
            "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAgGBgcGBQgHBwcJCQgKDBQNDAsLDBkSEw8UHRofHh0aHBwgJC4nICIsIxwcKDcpLDAxNDQ0Hyc5PTgyPC4zNDL/2wBDAQkJCQwLDBgNDRgyIRwhMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjL/wAARCAABAAMDASIAAhEBAxEB/8QAFQABAQAAAAAAAAAAAAAAAAAAAAf/xAAaEAEAAQUAAAAAAAAAAAAAAAAAAgMGNXOz/8QAFQEBAQAAAAAAAAAAAAAAAAAABAf/xAAeEQABAQkAAAAAAAAAAAAAAAAAAgEDBAUyNXFzsv/aAAwDAQACEQMRAD8AmNx5memhygArkitUNrRywA9rVk//2Q==",
            "UklGRioAAABXRUJQVlA4TB0AAAAvAgAAABcgEEjaH3qN+RcQFPk/2vwHXwpqENH/AAA=",
            "UklGRloAAABXRUJQVlA4IE4AAABwAgCdASoDAAEAAQAcJagCdLoAyQDJAAWbWXhYAP77J/Ogfgf/47hJ//IY/+fUzlX9OH/90Cf/IY/+fUzlX9OH/7oE+9YTpMLJ0Aw+AAA=",
        })
        {
            var result = await AvatarImage.Decode(Convert.FromBase64String(encoded), new Fuju.Imaging.NativeImageDecoder(), default);
            Assert.Equal(1, result.Side);
        }
#endif
    }

    [Fact]
    public void AvatarStoreRejectsStaleEditAndIgnoresCorruption()
    {
        var a = Profile.ForTarget(new KubeconfigTarget(), Path.Combine(dir.FullName, "one"), "west");
        var b = Profile.ForTarget(new KubeconfigTarget(), Path.Combine(dir.FullName, "two"), "west");
        Files.Change(null, a);
        Files.Change(null, b);
        var first = Files;
        first.Load();
        var second = Files;
        second.Change(a, a, new(AvatarIcon.Box));
        Assert.Throws<InvalidOperationException>(() => first.Change(a, a, new(AvatarIcon.Database)));
        first.Change(b, b, new(AvatarIcon.Cloud));
        Assert.Equal(AvatarIcon.Box, first.AvatarFor(a.Id).Icon);
        Assert.Equal(AvatarIcon.Cloud, first.AvatarFor(b.Id).Icon);
        File.WriteAllText(Path.Combine(dir.FullName, "avatars"), "file:///never-open");
        var clean = Files;
        Assert.Equal(new[] { a, b }, clean.Load());
        Assert.Equal(Avatar.Automatic, clean.AvatarFor(a.Id));
    }

    [Fact]
    public void AvatarEditAndResetPreserveTarget()
    {
        var profile = Profile.ForTarget(new KubeconfigTarget(), Path.Combine(dir.FullName, "never-open"), "west",
            production: true, preferredNamespace: "blue");
        Files.Change(null, profile);
        using var ui = Mount(out var s);
        Assert.NotEmpty(ui.FindAllContainingText(Expected("Production", "生产")));
        ui.Click("manage");
        Assert.NotEmpty(ui.FindAllContainingText(Expected("Mark as production", "标记为生产环境")));
        ui.Type("cluster-name", "lab east");
        ui.FindByText("LE");
        ui.Click("mode-Icon");
        ui.Click("choose-Cloud");
        ui.FindByTestId("avatar-Cloud");
        Shot(ui, "avatar-icon");
        ui.Click("save");
        Wait(ui, () => !s.Saving);
        Assert.Empty(s.FormError);
        var saved = Files;
        var p = Assert.Single(saved.Load());
        Assert.Equal("lab east", p.Label);
        Assert.Equal(AvatarIcon.Cloud, saved.AvatarFor(p.Id).Icon);
        ui.Within(ui.FindByTestId("rail")).FindByTestId("avatar-Cloud");
        ui.Click("settings");
        ui.Click("settings-Connections");
        Assert.Equal(2, ui.FindAll(n => n.TestIdentifier == "avatar-Cloud").Count);
        ui.Click($"edit-{p.Id}");
        ui.Click("reset-avatar");
        ui.FindByText("WE");
        ui.Click("cancel-cluster");
        ui.Click("return");
        Assert.Equal(p, s.Target);
        ui.Click("manage");
        ui.Click("reset-avatar");
        ui.Click("save");
        Wait(ui, () => !s.Saving);
        Assert.Equal(profile, s.Target);
        ui.Within(ui.FindByTestId("rail")).FindByTestId("avatar-Auto");
        Assert.Null(s.Review);
        Assert.Null(s.Browser);
    }

    [Fact]
    public void AvatarPickerCropsAndPersistsOnlyPixels()
    {
        var profile = Profile.ForTarget(new KubeconfigTarget(), Path.Combine(dir.FullName, "config"), "one");
        Files.Change(null, profile);
        var path = Path.Combine(dir.FullName, "fake.png");
        using var ui = Mount(out var s);
        ui.Click("manage");
        ui.Click("mode-Picture");
        Assert.False(ui.FindByTestId("save").IsEffectivelyEnabled);
        ui.Click("pick-avatar");
        ui.CancelFilePicker();
        Wait(ui, () => !s.Saving);
        Assert.Empty(s.FormError);
        File.WriteAllText(path, "<svg/>");
        ui.Click("pick-avatar");
        ui.AnswerFilePicker(path);
        Wait(ui, () => !s.Saving);
        Assert.NotEmpty(s.FormError);
        Assert.Null(s.Picture);
        File.WriteAllBytes(path, Stripe);
        ui.Click("pick-avatar");
        ui.AnswerFilePicker(path);
        Wait(ui, () => !s.Saving);
        Assert.Empty(s.FormError);
        Assert.Equal(new byte[] { 0, 255, 0, 255 }, s.Picture!.Pixels);
        File.Delete(path);
        ui.Click("save");
        Wait(ui, () => !s.Saving);
        Assert.Empty(s.FormError);
        ui.Within(ui.FindByTestId("rail")).FindByTestId("avatar-picture");
        var saved = Files;
        Assert.Equal(profile, Assert.Single(saved.Load()));
        Assert.Equal(new byte[] { 0, 255, 0, 255 }, saved.AvatarFor(profile.Id).Pixels);
        Assert.DoesNotContain(path, File.ReadAllText(Path.Combine(dir.FullName, "profiles.json")));
        ui.Click("manage");
        ui.Click("remove");
        ui.Click("confirm-remove");
        Wait(ui, () => !s.Saving);
        Assert.Equal(8, new FileInfo(Path.Combine(dir.FullName, "avatars")).Length);
    }
}
