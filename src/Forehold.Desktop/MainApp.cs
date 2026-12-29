namespace Forehold.Desktop;

[Main]
public sealed class MainApp : App
{
    internal static Window Create(DesktopFiles files, Func<HttpMessageHandler>? fixture = null,
        string? systemLanguage = null)
    {
        // Read only the small, bounded preference file before creating the first window.
        // Initialize handles unreadable settings with the usual error and retry UI.
        Appearance? startup = null;
        try { startup = files.Preferences(); }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException) { }
        var choice = startup?.Language ?? LanguageChoice.System;
        systemLanguage ??= SystemLanguage();
        UiText.Start(choice, systemLanguage);
        Shell.WorkspaceHost? shell = null;
        return new Window("Forehold", new Size(1320, 820), () =>
        {
            if (OperatingSystem.IsMacOS() && WindowHost.Current is { } host)
                AppWindow.Current.WindowButtonsOffset = TrafficLightOffset(host.Window.SystemTitleBarControls.Height);
            return shell = new Shell.WorkspaceHost(files, fixture, startup, systemLanguage);
        })
        {
            TitleBar = TitleBarStyle.Custom,
            MinSize = new Size(800, 560),
            Language = UiText.Locale.Language,
            CanCloseAsync = () => shell?.CloseAsync() ?? Task.FromResult(true)
        };
    }

    static string SystemLanguage()
    {
        if (OperatingSystem.IsMacOS()) return UiText.PreferredLanguage(MacLanguages.Read());
        if (!OperatingSystem.IsLinux()) return System.Globalization.CultureInfo.CurrentUICulture.Name;

        return UiText.LinuxLanguage(Environment.GetEnvironmentVariable("LANGUAGE"), Environment.GetEnvironmentVariable("LC_ALL"),
            Environment.GetEnvironmentVariable("LC_MESSAGES"), Environment.GetEnvironmentVariable("LANG"));
    }

    // Before any offset, Fuju reports the native buttons plus equal margins above and below.
    internal static Point TrafficLightOffset(float nativeHeight) =>
        new(4, (Shell.TitleBarHeight - (nativeHeight > 0 ? nativeHeight : 32)) / 2);

    protected override Window MainWindow() => Create(new DesktopFiles(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Forehold")));
}
