using Fuju;
using Fuju.Fluent;
using Xunit;

namespace Forehold.Desktop.Tests;

public sealed partial class WorkspaceTests
{
    [Fact]
    public void AccentKeysAndConnectionCardsPreserveTheActiveSession()
    {
        var profile = Seed("Workshop");
        using var ui = Mount();
        var shell = Ready(ui);
        Loaded(ui, shell);
        var engine = shell.Engine;
        ui.Click("settings");
        ChooseSetting(ui, UiText.Words.Theme);
        var colors = ui.FindByTestId<SegmentedNode>("accent-colors");
        ui.FindByTestId("accent-0").Focus();
        ui.Press(Key.ArrowRight);
        ui.RunUntil(() => !shell.Saving);
        Assert.Same(colors, ui.FindByTestId("accent-colors"));
        Assert.Equal(1, colors.Selected);
        Assert.Equal(colors.Selected, Files.Preferences().Accent);
        ChooseSetting(ui, UiText.Words.Connections);
        var card = ui.FindByTestId<SettingsCardNode>($"connection-card-{profile.Id}");
        Assert.Equal("Workshop", card.Header);
        Assert.True(card.IsClickable);
        ui.Click($"edit-{profile.Id}");
        ui.Expect("connection-dialog").IsVisible();
        ui.Click("connection-close");
        ui.RunAnimations();
        Assert.Equal(Surface.Settings, shell.Screen);
        Assert.Same(engine, shell.Engine);
        Assert.Equal(3, calls.Count);
    }
}
