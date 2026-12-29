using System.Runtime.CompilerServices;
using Forehold.Diagnostics;

namespace Forehold.Desktop;

#if FOREHOLD_WEB
internal static partial class WebApi
{
    internal static string? LiveServer => Client.BaseAddress is { Scheme: "https" } server
        ? server.GetLeftPart(UriPartial.Authority) : null;
}
#endif

internal sealed partial class EngineSession
{
    // The gateway binds the observed identity to this reader and rechecks it
    // for every follow grant.
    internal async Task<string> FollowIdentityAsync(CancellationToken token)
    {
        if (!CanFollow) throw new UnauthorizedAccessException();
        var identity = await EngineIdentityAsync(token);
        return ValidIdentity(identity) ? identity : throw new InvalidDataException();
    }

    internal bool CanFollowAttempt(Instance attempt)
    {
        lock (streamGate)
            return CanFollow && attempt.Profile == Lease.ProfileId.ToString() && attempt.Generation == Lease.Generation &&
                streamRows?.Contains(attempt.WorkloadId) == true && Hex(attempt.WorkloadId) &&
                attempt.ContainerInstanceId.StartsWith(attempt.WorkloadId + "/", StringComparison.Ordinal);
    }

    internal async Task PinFollowAsync(Instance attempt, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!CanFollow) throw new UnauthorizedAccessException();
        if (!CanFollowAttempt(attempt)) throw new InvalidOperationException();
        var latest = await OverviewAsync(Source(attempt.WorkloadId), token);
        if (latest.State != "running" || latest.Evidence.Source != attempt) throw new InvalidOperationException();
        RequirePin(attempt, false);
    }

    async Task<WebEngineStream> OpenFollowAsync(Instance attempt, Func<CancellationToken, Task<IDisposable>>? enter,
        CancellationToken token)
    {
        // Keep the selection through the last pin check after WebSocket Ready.
        // Release it before the first read, which can remain idle indefinitely.
        using var guard = enter == null ? null : await enter(token);
        if (enter != null) await PinFollowAsync(attempt, token);
        return await AttachAsync(RequirePin(attempt, false), null, token);
    }

    internal async IAsyncEnumerable<LogEntry> FollowEntriesAsync(Instance attempt,
        Func<CancellationToken, Task<IDisposable>> enter, [EnumeratorCancellation] CancellationToken token)
    {
        int lines = 0, chars = 0;
        await foreach (var line in FollowLogsAsync(attempt, enter, token, includeNewline: true))
        {
            yield return new(attempt, DateTimeOffset.UtcNow, null, Forehold.Diagnostics.Channel.Combined, line, null);
            // Buffered frames can complete synchronously even while paused.
            // Yield to browser timers and input without polling an idle stream.
            chars += line.Length;
            if (++lines >= 64 || chars >= 8192)
            {
                lines = chars = 0;
                await Task.Delay(1, token);
            }
        }
    }
}
