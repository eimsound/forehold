using System.Runtime.InteropServices.JavaScript;
using Fuju.Imaging;

[assembly: System.Runtime.Versioning.SupportedOSPlatform("browser")]
namespace Forehold.Desktop;

[Main]
public sealed class MainApp : App
{
    internal static WebMessages.Snapshot Web => WebMessages.For(Locale);
    internal static readonly ImageSource Brand = ImageSource.FromResource(typeof(MainApp).Assembly, "forehold.png");

    protected override Window MainWindow()
    {
        using var navigator = JSHost.GlobalThis.GetPropertyAsJSObject("navigator")!;
        var startup = DesktopFiles.AppearanceSettings();
        var language = navigator.GetPropertyAsString("language");
        UiText.Start(startup.Language, language);
        var reason = WebApi.Start(Locale.Language);
        return new Window("Forehold", new Size(1320, 820), () => new Login(startup, reason, language))
        {
            Language = Locale.Language
        };
    }
}

internal sealed partial class Login(Appearance startup, string reason, string? language) : Component
{
    [State] private partial string Password { get; set; } = "";
    [State] private partial string Error { get; set; } = reason switch
    {
        "expired" => MainApp.Web.Expired,
        "logout-failed" => MainApp.Web.LogoutFailed,
        _ => ""
    };
    [State] private partial bool Busy { get; set; }
    [State] private partial DesktopFiles? Session { get; set; }
    [State] private partial bool Authorized { get; set; }

    async Task Enter(bool resume)
    {
        if (Busy || (!resume && !Authorized && Password.Length == 0)) return;
        Busy = true;
        Error = "";
        try
        {
            if (!Authorized)
            {
                var login = WebApi.Authenticate(resume ? null : Password, Unmounted);
                Password = "";
                Authorized = await login;
                if (!Authorized)
                {
                    if (!resume) Error = MainApp.Web.Denied;
                    return;
                }
            }
            var catalog = await WebApi.Post("profiles", new(), Unmounted);
            Session = new DesktopFiles(catalog);
        }
        catch { Error = MainApp.Web.Failed; }
        finally { Busy = false; }
    }

    protected override Node Build()
    {
        AppTheme.Mode = startup.Theme;
        AppTheme.Accent = Color.Hex(0x0f6cbd);
        var web = MainApp.Web;
        if (reason == "") _ = Enter(true);
        var window = AppWindow.Current;

        return Dynamic(() => Session is { } files ? new Shell.WorkspaceHost(files, null, startup, language) :
            ScrollView(Column(Column(
                Image(MainApp.Brand).Width(62).Height(62).AlignSelf(Align.Center),
                Text("Forehold").FontWeight(600).FontSize(25).AlignSelf(Align.Center),
                Show(() => !Busy && !Authorized && reason != "logout-failed", () =>
                    PasswordBox(() => Password, value => Password = value).Header(web.Password).RevealButton(false)
                        .AlignSelf(Align.Stretch)
                        .Shortcut(new(Key.Enter), () => _ = Enter(false)).TestId("password")),
                Show(() => Error.Length > 0, () => Text(() => Error).Color(ThemeColors.Critical).Wrap()),
                Show(() => Busy, () => Text(Words.Loading).AlignSelf(Align.Center),
                    () => reason == "logout-failed" ? Button(Words.Retry, WebApi.Logout) :
                        Column(AccentButton(() => Authorized ? Words.Retry : web.SignIn, () => Enter(false))
                                .AlignSelf(Align.Stretch).Enabled(() => Authorized || Password.Length > 0).TestId("login"),
                            Show(() => Authorized, () => Button(web.SignOut, WebApi.Logout))).Gap(8).AlignSelf(Align.Stretch)),
                Text(web.SessionHint).Color(ThemeColors.ForegroundSecondary).FontSize(12).Wrap())
                .Gap(16).Padding(28).Width(() => Math.Min(384, window.Size.Width - 32))
                .Background(ThemeColors.Surface).Border(1, ThemeColors.SurfaceBorder).CornerRadius(10))
                .Padding(16).MinHeight(() => window.Size.Height).Justify(Justify.Center).AlignItems(Align.Center)).Grow())
            .Provide(UiLocale.Key, UiText.Locale).Grow();
    }
}
