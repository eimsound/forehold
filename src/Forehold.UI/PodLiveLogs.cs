using System.Runtime.CompilerServices;
using System.Text;
using Forehold.Desktop.Cluster;
using Forehold.Diagnostics;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    [State] private partial bool ReviewingPodLogs { get; set; }

    bool CanReviewPodLive(LogTab tab) =>
        Browser is { } owner && owner.Lease == tab.Lease && CurrentItem is { } pod && tab.Pod is { } pin &&
        StreamAllowed(owner, pod, false) && ExactContainer(pod, pin);

    async Task ReviewPodLive(LogTab tab)
    {
        if (ReviewingPodLogs || pickingTerminal || reviewingTerminal != null || Browser is not { } owner ||
            CurrentItem is not { } row || tab.Pod is not { } pin) return;
        var target = new PodStreamTarget(this, owner, row, pin, false);
        var request = tab.Request = CancellationTokenSource.CreateLinkedTokenSource(tab.Lease.Lifetime);
        var token = request.Token;
        ReviewingPodLogs = true;
        tab.Busy.Value = true;
        PodConnection? connection = null;
        bool transferred = false;
        bool Current() => tab.Request == request && !token.IsCancellationRequested && Attached(tab) &&
            ActiveLog == tab && !LogsCollapsed && !tab.Paused.Value && !tab.Ended.Value && target.Current();
        try
        {
            var plan = await target.Prepare(null, token);
            if (!Current()) return;
            connection = await target.Start(plan, token);
            if (!Current()) return;
            var feed = FollowPod(connection, request, target.Attempt, pin.Container);
            transferred = true;
            Cancel(ref tab.Aging);
            tab.Live.Value = feed;
            tab.Snapshot.Value = null;
            _ = ObserveLive(tab, feed);
        }
        catch
        {
            if (Live(owner) && Attached(tab) && tab.Request == request && !tab.Ended.Value)
            {
                tab.Tried.Value = DateTimeOffset.UtcNow;
                tab.Error.Value = DockText("Live logs unavailable. Check access and reselect the running instance.",
                    "无法获取实时日志。请检查权限并重新选择运行实例。");
            }
        }
        finally
        {
            ReviewingPodLogs = false;
            if (tab.Request == request)
            {
                tab.Request = null;
                tab.Busy.Value = false;
                UpdateTasks();
            }
            if (!transferred)
            {
                request.Dispose();
                if (connection != null) await connection.DisposeAsync();
            }
        }
    }

    LiveLogFeed FollowPod(PodConnection stream, CancellationTokenSource lifetime, Instance attempt, string label)
    {
        var input = new LiveLogInput(attempt, label, token => PodEntries(stream, attempt, token));
        var feed = new LiveLogFeed([input], lifetime.Token, action => window.Post(action));
        // A close can cancel the feed before it enters the iterator.
        async Task Drain()
        {
            using (lifetime)
            await using (stream)
                await feed.Completion.ConfigureAwait(false);
        }
        var cleanup = Drain();
        retiring.Add(cleanup);
        _ = Observe(cleanup);
        return feed;
    }

    static async IAsyncEnumerable<LogEntry> PodEntries(PodConnection stream, Instance attempt,
        [EnumeratorCancellation] CancellationToken token)
    {
        if (stream.Terminal) throw new InvalidOperationException();
        var encoding = new UTF8Encoding(false, true);
        var decoder = encoding.GetDecoder();
        var bytes = new byte[4096];
        var chars = new char[encoding.GetMaxCharCount(bytes.Length)];
        while (true)
        {
            int count = await stream.ReadAsync(bytes, token).ConfigureAwait(false);
            int length = decoder.GetChars(bytes, 0, count, chars, 0, flush: count == 0);
            if (length != 0)
                yield return new(attempt, DateTimeOffset.UtcNow, null, Channel.Combined, new string(chars, 0, length), null);
            if (count == 0) yield break;
        }
    }
}
