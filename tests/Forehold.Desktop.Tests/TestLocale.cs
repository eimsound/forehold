global using static Forehold.Desktop.Tests.TestLocale;
using System.Runtime.CompilerServices;
using Fuju.Accessibility;
using Fuju.Testing;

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

    // The close button belongs to Fuju. Scope the lookup to a tab so its
    // localized name and the framework's internal header layout can change.
    internal static void CloseTab(UITest ui, Fuju.Node tab) =>
        ui.Click(ui.Within(tab).FindByRole(SemanticRole.Button));

    internal static void RetireOnlyWorkspace(Fuju.Testing.UITest ui)
    {
        var host = ui.Find<Shell.WorkspaceHost>();
        Xunit.Assert.Single(host.Tabs);
        Xunit.Assert.True(ui.Await(host.CloseAsync(host.Active)));
    }

    internal static void ViewContainers(Fuju.Testing.UITest ui, Shell shell)
    {
        ui.RunUntil(() => !shell.Connecting && !shell.Loading && shell.Engine != null);

        ChooseSection(ui, Section.Containers, shell);
        ui.RunUntil(() => !shell.Loading && !shell.Filtering);
        ui.RunUntilIdle();
    }

    internal static void ChooseSection(UITest ui, Section section, Shell? shell = null)
    {
        var name = section switch
        {
            Section.Overview => UiText.Words.Overview,
            Section.Containers => UiText.Words.Containers,
            Section.Projects => "Compose",
            Section.Images => UiText.Words.Images,
            Section.Networks => UiText.Words.Networks,
            Section.Volumes => UiText.Words.Volumes,
            Section.Pods => UiText.Words.Pods,
            _ => throw new ArgumentOutOfRangeException(nameof(section))
        };
        var pane = ui.Within(shell ?? ui.FindAll<Shell>().Single(s => s.IsActiveWorkspace)).FindByRole(SemanticRole.Navigation, UiText.Words.ResourceNavigation);
        ui.Click(ui.Within(pane).FindByRole(SemanticRole.ListBoxOption, name));
    }

    internal static void ChooseSetting(UITest ui, string name, Shell? shell = null)
    {
        var pane = ui.Within(shell ?? ui.FindAll<Shell>().Single(s => s.IsActiveWorkspace)).FindByRole(SemanticRole.Navigation, UiText.Words.Settings);
        var menu = ui.Within(pane);
        if (menu.FindAllContainingText(name).Count == 0)
        {
            ui.Click(menu.FindByRole(SemanticRole.TreeItem, UiText.Words.Appearance));
            ui.RunAnimations();
        }
        ui.Click(menu.FindByRole(SemanticRole.TreeItem, name));
    }

    internal static string Expected(string english, string chinese) => Language == "en-US" ? english : chinese;
}
