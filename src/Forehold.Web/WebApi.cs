using System.Net;
using System.Runtime.InteropServices.JavaScript;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Forehold.Desktop;

internal static partial class WebApi
{
    static readonly Guid Page = Guid.NewGuid();
    static readonly CancellationTokenSource Lifetime = new();
    internal static CancellationToken PageLifetime => Lifetime.Token;
    static DateTimeOffset renewAfter;
    static Task? renewal;
    static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        BaseAddress = Origin(),
        Timeout = TimeSpan.FromSeconds(65),
        MaxResponseContentBufferSize = 48 * 1024 * 1024
    };

    static Uri Origin()
    {
        using var location = JSHost.GlobalThis.GetPropertyAsJSObject("location")!;
        return new Uri(location.GetPropertyAsString("origin")!);
    }

    [JSImport("globalThis.forehold.start")]
    internal static partial string Start(string language);

    [JSImport("globalThis.forehold.open")]
    internal static partial void Open(string tab);

    [JSImport("globalThis.forehold.forget")]
    internal static partial void Forget(string tab);

    [JSImport("globalThis.forehold.hide")]
    static partial void Hide();

    [JSImport("globalThis.forehold.reset")]
    static partial void Reset(string reason);

    internal static async Task<bool> Authenticate(string? password, CancellationToken token)
    {
        try
        {
            await Send(password == null ? "/auth/session" : "/auth/login",
                password == null ? new() : new() { ["password"] = password }, null, token);
            renewAfter = DateTimeOffset.UtcNow.AddDays(1);
            Open(Page.ToString("D"));
            return true;
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized) { return false; }
    }

    internal static async Task Logout()
    {
        if (Lifetime.IsCancellationRequested) return;
        Hide();
        _ = Lifetime.CancelAsync();
        try { await Send("/auth/logout", new(), null, default); }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized) { }
        catch { Reset("logout-failed"); return; }
        Reset("signed-out");
    }

    // Long-lived tabs renew on the first workspace action of the day. No background
    // timer extends an idle login. The service alone issues and expires the cookie.
    static async Task Renew()
    {
        await Send("/auth/session", new(), null, Lifetime.Token);
        renewAfter = DateTimeOffset.UtcNow.AddDays(1);
    }

    public static async Task<JsonObject> Post(string route, JsonObject request, CancellationToken token = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, Lifetime.Token);
        return await Post(Page, route, request, linked.Token);
    }

    internal static async Task<JsonObject> Post(Guid tab, string route, JsonObject request, CancellationToken token)
    {
        if (route.Split('/').Any(part => part.Length == 0 ||
            part.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_'))))
            throw new ArgumentException(nameof(route));

        try
        {
            token.ThrowIfCancellationRequested();
            if (DateTimeOffset.UtcNow >= renewAfter)
            {
                if (renewal is not { IsCompleted: false }) renewal = Renew();
                await renewal.WaitAsync(token);
                token.ThrowIfCancellationRequested();
            }
            var result = await Send("/workspace/" + route, request, tab, token);
            token.ThrowIfCancellationRequested();
            return result;
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            // A dialog or editor can outlive its shell. Discard the whole WASM instance.
            if (!Lifetime.IsCancellationRequested)
            {
                _ = Lifetime.CancelAsync();
                Reset("expired");
            }
            throw;
        }
    }

    static async Task<JsonObject> Send(string path, JsonObject body, Guid? tab, CancellationToken token)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
        };
        message.Headers.Add("X-Forehold-Web", "1");
        if (tab is Guid id) message.Headers.Add("X-Forehold-Tab", id.ToString("D"));
        HttpStatusCode? status = null;
        try
        {
            using var response = await Client.SendAsync(message, token);
            if (response.StatusCode == HttpStatusCode.OK)
            {
                using var stream = await response.Content.ReadAsStreamAsync(token);
                return await JsonNode.ParseAsync(stream, cancellationToken: token) as JsonObject
                    ?? throw new JsonException();
            }
            status = response.StatusCode;
        }
        catch (OperationCanceledException) { throw new OperationCanceledException(token); }
        catch (Exception e) when (e is HttpRequestException or IOException or JsonException) { }
        // Never forward response bodies, exception details or untrusted reason phrases to the UI.
        throw new HttpRequestException(Words.ResponseUnverified, null, status);
    }
}
