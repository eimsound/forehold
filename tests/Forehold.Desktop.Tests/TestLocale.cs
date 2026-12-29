global using static Forehold.Desktop.Tests.TestLocale;
using System.Runtime.CompilerServices;

namespace Forehold.Desktop.Tests;

// Pin the simulated OS language for all fixtures, including standalone plan tests.
internal static class TestLocale
{
    internal static readonly string Language = Environment.GetEnvironmentVariable("FOREHOLD_TEST_LANGUAGE") == "en"
        ? "en-US" : "zh-CN";

    [ModuleInitializer]
    internal static void ResetLanguage() => UiText.Start(LanguageChoice.System, Language);

    internal static Fuju.Window TestWindow(DesktopFiles files, Func<HttpMessageHandler>? fixture = null) =>
        MainApp.Create(files, fixture, Language);

    internal static string Expected(string english, string chinese) => Language == "en-US" ? english : chinese;
}
