using Fuju;
using Fuju.Accessibility;
using Fuju.Fluent;
using Fuju.Testing;
using Xunit;

namespace Forehold.Desktop.Tests;

public sealed partial class WorkspaceTests
{
    internal static int IndicatorCenter(UITest ui, Node first, Node last)
    {
        var area = UITest.BoundsOf(first);
        var screen = ui.Capture();
        var pixels = Enumerable.Range((int)area.Y, (int)(UITest.BoundsOf(last).Bottom - area.Y))
            .Where(y =>
            {
                var color = screen[(int)area.X + 1, y];
                return color.B > color.R && color.B > color.G;
            }).ToArray();
        Assert.NotEmpty(pixels);
        return (pixels[0] + pixels[^1]) / 2;
    }

    [Fact]
    public void RailAndFluentSelectionMoveThroughIntermediateFrames()
    {
        var one = Seed("one");
        var two = Seed("two");
        using var ui = Mount();
        var shell = Ready(ui);
        Loaded(ui, shell);
        ui.RunAnimations();
        void Check(Node from, Node to)
        {
            int start = IndicatorCenter(ui, from, to);
            ui.Click(to);
            ui.AdvanceTime(TimeSpan.FromMilliseconds(80));
            int midway = IndicatorCenter(ui, from, to);
            Loaded(ui, shell);
            ui.RunAnimations();
            int finish = IndicatorCenter(ui, from, to);
            Assert.InRange(midway, start + 1, finish - 1);
            Assert.InRange(Math.Abs(finish - UITest.BoundsOf(to).Y - UITest.BoundsOf(to).Height / 2), 0, 2);
        }
        Assert.IsType<TitleBarNode>(ui.FindByTestId("title-bar"));
        var rail = ui.FindByTestId<NavigationViewNode>("rail");
        Check(ui.FindByTestId($"profile-{one.Id}"), ui.FindByTestId($"profile-{two.Id}"));
        var nav = ui.FindByTestId<NavigationViewNode>("engine-navigation");
        Check(ui.Within(nav).FindByRole(SemanticRole.ListBoxOption, UiText.Words.Overview),
            ui.Within(nav).FindByRole(SemanticRole.ListBoxOption, UiText.Words.Images));
        Assert.Same(rail, ui.FindByTestId("rail"));
        Assert.Same(nav, ui.FindByTestId<NavigationViewNode>("engine-navigation"));
        Assert.Equal(Section.Images, shell.Area);
        ui.Window.Resize(new Size(800, 560), 1);
        ui.RunUntilIdle();
        ui.Expect("engine-caption").HasText(UiText.Words.ReadOnly);
        Assert.False(ui.FindByTestId<TextNode>("engine-caption").IsTrimmed);
        nav.OpenPaneLength = 245;
        ui.RunUntilIdle();
        ui.Expect("engine-caption").HasText($"Docker · {UiText.Words.ReadOnly}");
        nav.TogglePane();
        ui.RunAnimations();
        Assert.False(nav.IsPaneOpen);
        ChooseSection(ui, Section.Containers);
        Loaded(ui, shell);
        Assert.Equal(Section.Containers, shell.Area);
    }

    [Fact]
    public void ClosingOverlayFadesWithoutHoldingFocusAndRespectsReducedMotion()
    {
        using var ui = Mount();
        Ready(ui);
        ui.RunAnimations();
        int Lightness() => ui.Capture()[4, 60].R;
        var plain = Lightness();
        ui.Focus("welcome-add");
        ui.Press(Key.Enter);
        ui.RunAnimations();
        var dimmed = Lightness();
        Assert.True(dimmed < plain);
        ui.Press(Key.Escape);
        ui.Expect("welcome-add").IsFocused();
        ui.AdvanceTime(TimeSpan.FromMilliseconds(40));
        Assert.InRange(Lightness(), dimmed + 1, plain - 1);
        ui.RunAnimations();
        ui.Expect("connection-dialog").IsAbsent();
        Assert.Equal(plain, Lightness());
        ui.Appearance = ui.Appearance with { ReducesMotion = true };
        ui.Click("welcome-add");
        ui.AdvanceTime(TimeSpan.FromMilliseconds(80));
        ui.Click("connection-close");
        ui.Expect("connection-dialog").IsAbsent();
    }

    [Fact]
    public void OnlyBackDismissesSettingsAndCommandsDuringHistoryNavigation()
    {
        Seed("workshop");
        using var ui = Mount();
        var shell = Ready(ui);
        Loaded(ui, shell);

        void Check(Surface screen)
        {
            Assert.Equal(screen, shell.Screen);
            ui.Expect("forward").IsDisabled();
            ui.Press(Key.ArrowRight, KeyModifiers.Alt);
            Assert.Equal(screen, shell.Screen);
            ui.Press(Key.ArrowLeft, KeyModifiers.Alt);
            Assert.Equal(Surface.Workspace, shell.Screen);
        }

        ui.Click("settings");
        Check(Surface.Settings);
        ui.PressShortcut('k');
        Check(Surface.Commands);
    }

    [Fact]
    public void SettingsKeepTheToggleMountedDuringPreferenceWrites()
    {
        Seed("workshop");
        using var ui = Mount();
        var shell = Ready(ui);
        Loaded(ui, shell);
        ui.Click("settings");
        var toggle = ui.FindByTestId("confirm-changes");
        ui.Click(toggle);
        ui.RunUntil(() => !shell.Saving);
        Assert.Same(toggle, ui.FindByTestId("confirm-changes"));
        Assert.False(shell.Options.ConfirmChanges);
        ChooseSetting(ui, UiText.Words.Connections);
        ui.Type("connection-filter", "unrelated");
        ui.ExpectText(UiText.Words.NoMatchingResources).IsVisible();
        ui.PressShortcut('a');
        ui.Press(Key.FromNamed(NamedKey.Delete));
        ui.Type("connection-filter", "shop");
        ui.Expect("settings-profiles").IsVisible();
        Assert.Equal(3, calls.Count);
    }
}
