using System.Net.WebSockets;

namespace Forehold;

internal static class ExecWebSocket
{
    // Disposing an open socket can reset the connection before the client reads channel 3.
    internal static async Task CloseAsync(WebSocket ws, CancellationToken ct)
    {
        try
        {
            await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, ct);
            var buf = new byte[256];
            while (ws.State == WebSocketState.CloseSent &&
                   (await ws.ReceiveAsync(buf.AsMemory(), ct)).MessageType != WebSocketMessageType.Close) { }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or IOException)
        {
            // The client can disconnect as soon as it consumes the exit status.
        }
    }
}
