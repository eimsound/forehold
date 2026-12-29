using System.Net.WebSockets;
using System.Runtime.InteropServices.JavaScript;
using System.Text.Json.Nodes;

namespace Forehold.Desktop;

internal sealed partial class WebStream
{
    // Only the browser supplies Origin and the HttpOnly cookie. Never take a URL
    // from a grant, target, or caller. The token covers the entire connection.
    public static async Task<WebStream> OpenAsync(JsonObject grant, Guid? tab = null, CancellationToken ct = default)
    {
        using var location = JSHost.GlobalThis.GetPropertyAsJSObject("location")!;
        var origin = new Uri(location.GetPropertyAsString("origin")!);
        if (origin.Scheme != Uri.UriSchemeHttps) throw new InvalidOperationException();
        var uri = new UriBuilder(origin) { Scheme = "wss", Path = "/workspace/stream" }.Uri;
        var socket = new ClientWebSocket();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await socket.ConnectAsync(uri, timeout.Token);
            return await AttachAsync(socket, grant, tab, ct);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
