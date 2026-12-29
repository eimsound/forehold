using Forehold.Diagnostics;

namespace Forehold.Desktop;

// Open supplies decoded UTF-8 chunks with their exact source and channel.
internal sealed record LiveLogInput(Instance Attempt, string Label,
    Func<CancellationToken, IAsyncEnumerable<LogEntry>> Open);

// One lifetime and one open per member. A stalled dispatcher holds at most one callback.
internal sealed class LiveLogFeed
{
    const int BatchMilliseconds = 100;
    readonly Lock gate = new();
    readonly LiveLogRing producer = new();
    readonly Action<Action> post;
    readonly CancellationTokenSource stop;
    readonly CancellationToken lease;
    bool visible, scheduled, dirty, released, stopped;
    int epoch, ended, failed;
    internal readonly LiveLogRing View = new();
    internal readonly Signal<int> Revision = new(0);
    internal event Action? Refreshed;
    internal bool Paused => (epoch & 1) != 0;
    internal bool HadPause => epoch != 0;
    internal bool Stopped => stopped;
    internal int Ended { get; private set; }
    internal int Failed { get; private set; }
    internal Task Completion { get; }

    internal LiveLogFeed(LiveLogInput[] inputs, CancellationToken lease, Action<Action> post)
    {
        if (inputs.Length is < 1 or > Shell.MemberLimit || inputs.Select(i => i.Attempt).Distinct().Count() != inputs.Length)
            throw new ArgumentException(nameof(inputs));
        this.post = post;
        this.lease = lease;
        stop = CancellationTokenSource.CreateLinkedTokenSource(lease);
        Completion = Task.WhenAll(inputs.Select((input, index) => Task.Run(() => Read(input, index, stop.Token))));
    }

    async Task Read(LiveLogInput input, int index, CancellationToken token)
    {
        string prefix = $"[{index + 1} {input.Label}] ";
        var lines = new LiveLogLines(input.Attempt, (channel, text, start) =>
        {
            // Discard lines touching a pause, even if split over a resume.
            lock (gate)
                if (!released && !stopped && !Paused && epoch == start && !token.IsCancellationRequested)
                    Append($"{prefix}[{channel}]  {text}");
        });
        bool error = false;
        try
        {
            token.ThrowIfCancellationRequested();
            int chars = 0, frames = 0;
            await foreach (var entry in input.Open(token).WithCancellation(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                lines.Push(entry, Volatile.Read(ref epoch));
                // Apply backpressure to hot streams when the UI is behind.
                // Keep draining normal traffic without polling idle streams.
                chars += entry.Text!.Length;
                if (++frames >= DockTail.MaxLines || chars >= DockTail.MaxChars)
                {
                    chars = frames = 0;
                    bool behind;
                    lock (gate) behind = !visible || producer.Evicted > View.Evicted + View.Count;
                    if (behind) await Task.Delay(BatchMilliseconds, token).ConfigureAwait(false);
                }
            }
            lines.Finish();
        }
        catch (Exception) { error = true; } // never expose transport errors or unfinished fragments
        lock (gate)
        {
            if (released || stopped || token.IsCancellationRequested) return;
            ended |= 1 << index;
            if (error) failed |= 1 << index;
            Append(prefix + (error ? (Chinese ? "流中断 · 日志可能不完整" : "Stream interrupted · possible gap")
                : (Chinese ? "流已结束" : "End of stream")));
        }
    }

    void Append(string line)
    {
        producer.Append(line);
        dirty = true;
        Schedule();
    }

    internal void SetVisible(bool value)
    {
        lock (gate)
        {
            visible = value;
            Schedule();
        }
    }

    void Schedule()
    {
        if (scheduled || !visible || !dirty || released || lease.IsCancellationRequested) return;
        scheduled = true;
        _ = Deliver();
    }

    async Task Deliver()
    {
        await Task.Delay(BatchMilliseconds).ConfigureAwait(false);
        lock (gate)
        {
            if (released || lease.IsCancellationRequested) return;
        }
        post(Flush);
    }

    void Flush()
    {
        lock (gate)
        {
            scheduled = false;
            if (!visible || released || lease.IsCancellationRequested) return;
            View.CatchUp(producer);
            dirty = false;
            Ended = ended;
            Failed = failed;
        }
        Refreshed?.Invoke();
        Revision.Value++;
    }

    internal void Pause(bool value)
    {
        lock (gate)
        {
            if (released || stopped || Paused == value || Completion.IsCompleted) return;
            Interlocked.Increment(ref epoch);
            Append(Chinese ? (value ? "— 暂停采集，期间日志将丢弃 —" : "— 恢复采集 · 有间断 —")
                : (value ? "— Collection paused · dropping lines —" : "— Collection resumed · gap —"));
        }
        Revision.Value++;
    }

    internal void Stop()
    {
        lock (gate)
        {
            if (released || stopped || Completion.IsCompleted) return;
            stopped = true;
            Append(Chinese ? "— 采集已停止 —" : "— Collection stopped —");
        }
        _ = stop.CancelAsync();
        Revision.Value++;
    }

    internal void Release()
    {
        lock (gate)
        {
            released = true;
            producer.Clear();
            View.Clear();
        }
        Refreshed = null;
        _ = DisposeAsync();
    }

    async Task DisposeAsync()
    {
        await stop.CancelAsync().ConfigureAwait(false);
        await Completion.ConfigureAwait(false);
        stop.Dispose();
    }
}
