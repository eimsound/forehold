using System.Runtime.CompilerServices;

namespace Forehold.Runtime;

public enum RefreshReason { Connected, Activity, Periodic, Disconnected }
public sealed record Refresh(RefreshReason Reason, Inventory Snapshot);

public sealed partial class RuntimeClient
{
    public async IAsyncEnumerable<Refresh> WatchAsync([EnumeratorCancellation] CancellationToken token = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(session, token);
        var ct = linked.Token;
        var bytes = new byte[8192];
        while (true)
        {
            using var deadline = Deadline(ct);
            HttpResponseMessage? response = null;
            try
            {
                response = await http.GetAsync(prefix + "events", HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            }
            catch (HttpRequestException) { ct.ThrowIfCancellationRequested(); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            using (response)
            {
                if (response != null)
                {
                    response.EnsureSuccessStatusCode();
                    await using var stream = await response.Content.ReadAsStreamAsync(ct);
                    // Bytes only invalidate. Keep one read pending across each full reconciliation.
                    var pending = Activity(stream, bytes, ct);
                    yield return new(RefreshReason.Connected, await InventoryAsync(ct));
                    while (true)
                    {
                        try { await pending.WaitAsync(TimeSpan.FromMinutes(1), ct); }
                        catch (TimeoutException) { }
                        var reason = RefreshReason.Periodic;
                        if (pending.IsCompleted)
                        {
                            if (!await pending) break;
                            await Task.Delay(100, ct);
                            pending = Activity(stream, bytes, ct);
                            reason = RefreshReason.Activity;
                        }
                        yield return new(reason, await InventoryAsync(ct));
                    }
                }
            }
            yield return new(RefreshReason.Disconnected, await InventoryAsync(ct));
            await Task.Delay(1000, ct);
        }
    }

    private static async Task<bool> Activity(Stream stream, byte[] buffer, CancellationToken token)
    {
        try { return await stream.ReadAsync(buffer, token) > 0; }
        catch (IOException) { return false; }
        catch (HttpRequestException) { return false; }
    }
}
