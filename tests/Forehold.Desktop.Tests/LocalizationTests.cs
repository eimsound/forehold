using Fuju;
using Xunit;

namespace Forehold.Desktop.Tests;

[Collection(nameof(DesktopScreenshotCollection))]
public sealed class LocalizationTests
{
    [Theory]
    [InlineData(":zh_CN", null, null, "en_US", "zh-CN")]
    [InlineData("::invalid!:fr: ZH_hant_HK.UTF-8 :en", null, null, null, "zh-CN")]
    [InlineData("fr:en_GB:zh_CN", null, null, "zh_CN", "en-US")]
    [InlineData("zhish:de:ja", null, null, "fr_FR", "en-US")]
    [InlineData("fr:ja", null, null, "zh_TW", "zh-CN")]
    [InlineData("::", "", "zh_CN", "en_US", "zh-CN")]
    [InlineData(null, "en_US", "zh_CN", "zh_CN", "en-US")]
    [InlineData(null, "zh_CN", "en_US", "en_US", "zh-CN")]
    [InlineData(null, null, "fr_FR", "zh_CN", "en-US")]
    [InlineData("zh_CN", "C", "zh_CN", "zh_CN", "en-US")]
    [InlineData("zh_CN", null, "POSIX", "zh_CN", "en-US")]
    [InlineData("zh_CN", "en_US", "C", "POSIX", "zh-CN")]
    [InlineData(null, null, null, null, "en-US")]
    public void LinuxMessagePreferences(string? language, string? lcAll, string? lcMessages, string? lang, string expected)
    {
        Assert.Equal(expected, UiText.LinuxLanguage(language, lcAll, lcMessages, lang));
    }

    [Theory]
    [InlineData("zh-Hans-CN", "en-US", "zh-CN")]
    [InlineData("en-CN", "zh-Hans-CN", "en-US")]
    [InlineData("ja-JP", "zh-Hant-TW", "zh-CN")]
    [InlineData("zh_Hans_CN@calendar=gregorian", "en", "zh-CN")]
    [InlineData("fr-FR", "ja-JP", "en-US")]
    public void MacPreferredLanguagesRespectOrderAndIgnoreRegion(string first, string second, string expected)
    {
        Assert.Equal(expected, UiText.PreferredLanguage([first, second]));
        Assert.Equal("en-US", UiText.PreferredLanguage([]));
    }

    [Theory]
    [InlineData(0, 8)]
    [InlineData(28, 10)]
    [InlineData(32, 8)]
    [InlineData(48, 0)]
    public void MacTrafficLightsCenterInCustomTitleBar(float nativeHeight, float down)
    {
        var offset = MainApp.TrafficLightOffset(nativeHeight);
        Assert.Equal(4, offset.X);
        Assert.Equal(down, offset.Y);
    }

    [Fact]
    public void PodFilterMatchesDisplayAndSourceWithoutChangingRows()
    {
        var pod = new ResourceRow("pod-id", ["原名", "Running", "infra-id"]);
        var other = new ResourceRow("other-id", ["Running", "custom status", "infra"]);
        var inventory = new Inventory([pod, other], DateTime.UnixEpoch);
        ResourceRow[] Filter(string query, Section section = Section.Pods) =>
            inventory.Filter(query, TableViewSort.None, section, InventoryFilter.All, default).Rows;

        try
        {
            UiText.Start(LanguageChoice.Chinese, null);
            Assert.Same(pod, Assert.Single(Filter("运行中")));
            Assert.Empty(Filter("运行中", Section.Networks));
            Assert.Equal([pod, other], Filter("running"));
            Assert.Same(other, Assert.Single(Filter("custom status")));
            Assert.Equal(["原名", "Running", "infra-id"], pod.Cells);
            Assert.Equal(["Running", "custom status", "infra"], other.Cells);
        }
        finally { ResetLanguage(); }
    }
}
