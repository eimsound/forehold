using Forehold.Diagnostics;
using Xunit;

namespace Forehold.Desktop.Tests.LiveLogs;

[Collection(nameof(DesktopScreenshotCollection))]
public sealed class BufferTests
{
    readonly Instance source = new("profile", Guid.NewGuid(), "one", "one/1");
    LogEntry Chunk(string text, Channel channel = Channel.Stdout) => new(source, default, null, channel, text, null);

    [Fact]
    public void FramesAndChannelsPreserveRawOutput()
    {
        List<string> output = [];
        var lines = new LiveLogLines(source, (_, text, _) => output.Add(text));
        void Send(string text) => lines.Push(Chunk(text), 0);
        Send("authoriz");
        Assert.Empty(output);
        Send("ation: hidden\r\n-----BE");
        Send("GIN PRIVATE KEY-----\nhidden\n-----END WRONG-----\nhidden\n");
        lines.Push(Chunk("other\n", Channel.Stderr), 0);
        Send("-----END PRIVATE KEY-----\r");
        Send("\nvalid 🌍\nmalformed\ufffdhidden\n\ud800hidden\n\u202ehidden\n\u001bhidden\n");
        Send(new string('a', 500_000) + "-----BE");
        Send("GIN X-----\nhidden");
        lines.Finish();
        Assert.Equal("authorization: hidden", output[0]);
        Assert.Equal("-----BEGIN PRIVATE KEY-----", output[1]);
        Assert.Equal("hidden", output[2]);
        Assert.Equal("other", output[5]);
        Assert.Equal("valid 🌍", output[7]);
        Assert.EndsWith(UiText.Words.LogsTruncated, output[^2]);
        Assert.Equal("hidden", output[^1]);
        Assert.Throws<InvalidDataException>(() => SendWrong(Chunk("foreign") with { Source = new("profile", source.Generation, "two", "two/1") }));
        Assert.Throws<InvalidDataException>(() => SendWrong(Chunk("hidden") with { Gap = LogGap.Dropped }));
        Assert.Throws<InvalidDataException>(() => SendWrong(Chunk("hidden", (Channel)42)));
        void SendWrong(LogEntry e) => lines.Push(e, 0);
    }

    [Fact]
    public void StableKeysAndBoundedCharacterBudget()
    {
        var source = new LiveLogRing();
        var view = new LiveLogRing();
        for (int i = 0; i < 2000; i++) source.Append(i.ToString());
        view.CatchUp(source);
        var key = view.KeyAt(10);
        source.Append("next");
        view.CatchUp(source);
        Assert.Equal(1, view.Evicted);
        Assert.Equal(key, view.KeyAt(9));
        Assert.Equal("10", view.GetText(key));
        for (int i = 0; i < 500; i++) source.Append(new string('界', 2047));
        view.CatchUp(source);
        Assert.Equal(128, view.Count);
        Assert.Equal(2501 - 128, view.Evicted);
        Assert.Throws<ArgumentOutOfRangeException>(() => view.GetText(key));
    }

    [Fact]
    public async Task HiddenAndDelayedDispatcherDoNotQueueHistory()
    {
        var posts = new System.Collections.Concurrent.ConcurrentQueue<Action>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async IAsyncEnumerable<LogEntry> Read()
        {
            for (int i = 0; i < 5000; i++) yield return Chunk($"row {i}\n");
            await release.Task;
            for (int i = 0; i < 20000; i++) yield return Chunk($"row {i}\n");
        }
        var feed = new LiveLogFeed([new(source, "api", _ => Read())], default, posts.Enqueue);
        await Task.Delay(200);
        Assert.Empty(posts);
        feed.SetVisible(true);
        Assert.True(SpinWait.SpinUntil(() => !posts.IsEmpty, 5000));
        release.SetResult();
        await feed.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, feed.View.Count);
        Assert.Single(posts)();
        Assert.Equal(2000, feed.View.Count);
        Assert.Equal(23001, feed.View.Evicted);
        Assert.Contains("row 19999", feed.View.GetText(feed.View.KeyAt(1998)));
        feed.Release();
        Assert.Equal(0, feed.View.Count);
    }

    [Fact]
    public async Task LeaseRevokesEverySourceAndFencesPendingDelivery()
    {
        using var lease = new CancellationTokenSource();
        var posts = new System.Collections.Concurrent.ConcurrentQueue<Action>();
        int started = 0, canceled = 0;
        async IAsyncEnumerable<LogEntry> Read(Instance pin, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            Interlocked.Increment(ref started);
            yield return Chunk("body\n") with { Source = pin };
            try { await Task.Delay(Timeout.Infinite, ct); }
            finally { Interlocked.Increment(ref canceled); }
        }
        LiveLogInput Input(int i)
        {
            var pin = new Instance(source.Profile, source.Generation, i.ToString(), $"{i}/1");
            return new(pin, $"member-{i}", ct => Read(pin, ct));
        }
        var inputs = Enumerable.Range(1, 5).Select(Input).ToArray();
        Assert.Throws<ArgumentException>(() => new LiveLogFeed(inputs, lease.Token, posts.Enqueue));
        Assert.Throws<ArgumentException>(() => new LiveLogFeed([inputs[0], inputs[0]], lease.Token, posts.Enqueue));
        var feed = new LiveLogFeed(inputs[..4], lease.Token, posts.Enqueue);
        feed.SetVisible(true);
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref started) == 4 && !posts.IsEmpty, 5000));
        lease.Cancel();
        await feed.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(4, canceled);
        Assert.Single(posts)();
        Assert.Equal(0, feed.View.Count);
        feed.Release();
    }

    [Fact]
    public async Task PausedFramesDiscardPartialLines()
    {
        var stream = System.Threading.Channels.Channel.CreateUnbounded<LogEntry>();
        var posts = new System.Collections.Concurrent.ConcurrentQueue<Action>();
        var feed = new LiveLogFeed([new(source, "api", ct => stream.Reader.ReadAllAsync(ct))], default, posts.Enqueue);
        feed.Pause(true);
        stream.Writer.TryWrite(Chunk("dropped\n-----BEGIN KEY-----\nhid"));
        stream.Writer.TryWrite(Chunk("dropped", Channel.Stderr));
        // A subsequent MoveNext confirms previous processing.
        stream.Writer.TryWrite(Chunk(""));
        Assert.True(SpinWait.SpinUntil(() => stream.Reader.Count == 0, 5000));
        feed.Pause(false);
        stream.Writer.TryWrite(Chunk("den\nhidden\n-----END KEY-----\nready\n"));
        stream.Writer.TryWrite(Chunk("suffix\n", Channel.Stderr));
        stream.Writer.Complete();
        await feed.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        feed.SetVisible(true);
        Assert.True(SpinWait.SpinUntil(() => !posts.IsEmpty, 5000));
        Assert.Single(posts)();
        var rows = Enumerable.Range(0, feed.View.Count).Select(i => feed.View.GetText(feed.View.KeyAt(i))).ToArray();
        Assert.Contains(rows, r => r.Contains("ready"));
        Assert.DoesNotContain(rows, r => r.Contains("dropped") || r.Contains("suffix"));
        Assert.Single(rows, r => r.Contains("hidden"));
        feed.Release();
    }
}
