using Forehold.Application;
using Forehold.Diagnostics;
using Reading = Forehold.Runtime.Metrics;

namespace Forehold.Desktop;

// Owned by the selected detail on the UI thread. A missing value breaks just that series.
internal sealed class MetricHistory(Instance source)
{
    internal const int Capacity = 60;
    internal readonly Metrics Cpu = new(source, Metric.CpuPercentOfOneCore, Capacity);
    internal readonly Metrics Memory = new(source, Metric.MemoryBytesIncludingCache, Capacity);
    DateTimeOffset? last;
    Reading? latest;
    bool interrupted;

    internal void Interrupt() => interrupted = true;

    internal void Append(Instance attempt, Reading value, DateTimeOffset at)
    {
        if (source != attempt || value.Id != source.WorkloadId || at < last ||
            value.CpuPercent is double cpu && (cpu < 0 || !double.IsFinite(cpu)))
            throw new InvalidDataException();
        if (last != null && (interrupted || Cpu.Status(at, TimeSpan.FromSeconds(15)) == Freshness.Stale ||
            Memory.Status(at, TimeSpan.FromSeconds(15)) == Freshness.Stale))
        {
            Cpu.Append(new(source, Cpu.Metric, at, TimeSpan.Zero, null, MetricGap.Interrupted));
            Memory.Append(new(source, Memory.Metric, at, TimeSpan.Zero, null, MetricGap.Interrupted));
        }
        Cpu.Append(new(source, Cpu.Metric, at, TimeSpan.Zero, value.CpuPercent,
            value.CpuPercent == null ? MetricGap.MissingBaseline : null));
        Memory.Append(new(source, Memory.Metric, at, TimeSpan.Zero, value.MemoryBytes,
            value.MemoryBytes == null ? MetricGap.Interrupted : null));
        last = at;
        latest = value;
        interrupted = false;
    }

    internal FactLine[] Facts() => latest is not { } m ? [] : [
        new(Words.SampleTime, last!.Value.ToLocalTime().ToString("HH:mm:ss")),
        new("CPU", m.CpuPercent is { } cpu ? $"{cpu:0.##}%" : Words.Unknown),
        new(Words.Memory, m.MemoryBytes == null ? Words.Unknown : Inventory.Size(m.MemoryBytes)),
        new(Words.MemoryLimit, m.LimitBytes == null ? Words.Unknown : Inventory.Size(m.LimitBytes)),
        new(Words.Processes, m.Processes?.ToString() ?? Words.Unknown)
    ];
}

internal sealed partial class Shell
{
    [State] internal partial bool Sampling { get; set; }
    // Remains true until even a cancelled operation has actually unwound.
    [State] internal partial bool MetricBusy { get; set; }
    MetricHistory? metricHistory;

    bool MetricsVisible(EngineSession engine, EngineRow row) =>
        IsActiveWorkspace && window.IsOnScreen && Screen == Surface.Workspace && Area == Section.Containers &&
        Selected?.Container == row && Engine == engine && !engine.Lease.Lifetime.IsCancellationRequested;

    void StopMetrics()
    {
        if (Tab != DetailTab.Metrics) return;
        metricHistory?.Interrupt();
        Cancel(ref inspecting);
        Sampling = Inspecting = false;
    }

    async Task SampleMetrics(EngineSession engine, EngineRow row, Instance attempt,
        CancellationTokenSource request, bool repeat)
    {
        if (attempt == row.Source) throw new InvalidOperationException();
        var token = request.Token;
        bool Current() => inspecting == request && Tab == DetailTab.Metrics && MetricsVisible(engine, row);
        // Release the Web execution pin between samples so dock refreshes can run.
        async Task<Reading> ReadSample()
        {
#if FOREHOLD_WEB
            using var read = await DetailRead(engine, row.Source, attempt, token);
#endif
            return await Task.Run(() => engine.MetricsAsync(attempt, token), token);
        }
        while (Current())
        {
            var value = await ReadSample();
            engine.Lease.ThrowIfExpired();
            if (!Current()) return;
            metricHistory ??= new(attempt);
            metricHistory.Append(attempt, value, DateTimeOffset.UtcNow);
            Facts = metricHistory.Facts();
            if (!repeat) return;
            UpdateTasks();
            await Task.Delay(TimeSpan.FromSeconds(3), token);
        }
    }

    sealed class MetricPanel(Shell owner, ResourceRow row) : Component
    {
        protected override void OnUnmount()
        {
            if (owner.Selected == row) owner.StopMetrics();
            base.OnUnmount();
        }

        protected override Node Build()
        {
            Effect.Start(() =>
            {
                if ((!owner.IsActiveWorkspace || !owner.window.IsOnScreen) && owner.Selected == row && owner.MetricBusy)
                    owner.StopMetrics();
            });
            return Column(
                Row(Show(() => owner.Sampling,
                        () => Button(Insight("Stop sampling", "停止采样"), owner.StopMetrics).TestId("stop-sampling"),
                        () => Button(Insight("Start sampling", "开始采样"), () => _ = owner.Inspect(DetailTab.Metrics, true))
                            .Enabled(() => !owner.MetricBusy && owner.DetailError == "" && owner.Facts.Length != 0)
                            .TestId("start-sampling")),
                    Show(() => owner.Inspecting, () => SubtleButton(Words.Cancel, owner.StopMetrics),
                        () => Text(() => owner.Sampling ? Insight("Sampling · 3 s", "采样中 · 3 秒") :
                            Insight("Snapshot", "快照")).Color(Muted).FontSize(12)))
                    .Gap(10).Padding(12, 8).AlignItems(Align.Center),
                Show(() => owner.DetailError != "", () =>
                    Text(() => owner.DetailError).Wrap().Color(ThemeColors.Critical).Padding(12, 4)),
                ScrollView(Dynamic(Charts)).Grow()).Grow();
        }

        Node Charts()
        {
            var facts = owner.Facts;
            if (owner.metricHistory is not { } history || facts.Length != 5)
                return Center(Caption(owner.Inspecting ? Words.Loading : Words.Unknown));
            var cpu = history.Cpu.Read();
            var memory = history.Memory.Read();
            return Column(
                Row(Caption($"{Words.Samples} · {cpu.Length} / {MetricHistory.Capacity}"), Spacer(),
                    Caption($"{cpu[0].At.ToLocalTime():HH:mm:ss} – {facts[0].Value}")).AlignItems(Align.Center),
                Chart(Insight("CPU · % of one core", "CPU · 单核占比"), facts[1].Value, cpu, Blue),
                Chart(Insight("Memory · raw usage", "内存 · 原始用量"), facts[2].Value, memory, ThemeColors.Success),
                Row(Caption(Words.MemoryLimit), Title(facts[3].Value), Spacer(),
                    Caption(Words.Processes), Title(facts[4].Value)).Gap(6).AlignItems(Align.Center),
                Text(Insight("Oldest to newest. Gaps mark missing or interrupted samples. No cache subtraction.",
                    "从左到右按采样顺序显示。断点表示缺样或中断。内存未扣除缓存。")).FontSize(12).Color(Muted).Wrap())
                .AlignItems(Align.Stretch).Gap(10).Padding(12, 4);
        }

        static Node Chart(string label, string current, IReadOnlyList<Sample> samples, ColorToken color)
        {
            var peak = samples.Max(s => s.Value);
            var ceiling = peak is > 0 ? peak.Value : 1;
            string scale = peak is null ? Words.Unknown : samples[0].Metric == Metric.CpuPercentOfOneCore
                ? $"{peak:0.##}%" : Inventory.Size(peak);
            return Column(Row(Caption(label).Grow(), Title(current).Foreground(color)).AlignItems(Align.Center),
                Canvas(ctx =>
                {
                    var width = ctx.Size.Width - 8;
                    var height = ctx.Size.Height - 8;
                    var ink = ctx.Resolve(color);
                    for (var i = 0; i <= 2; i++)
                    {
                        var y = 4 + i * height / 2;
                        ctx.DrawLine(new(4, y), new(width + 4, y), ctx.Resolve(Line), 1);
                    }
                    Point? previous = null;
                    for (int i = 0; i < samples.Count; i++)
                    {
                        var x = 4 + width * i / Math.Max(1, samples.Count - 1);
                        if (samples[i].Value is not { } value)
                        {
                            previous = null;
                            ctx.DrawLine(new(x, height + 1), new(x, height + 7), ctx.Resolve(Muted), 1);
                            continue;
                        }
                        var point = new Point(x, 4 + height * (1 - (float)(value / ceiling)));
                        if (previous is { } from) ctx.DrawLine(from, point, ink, 2);
                        ctx.FillCircle(point, 2.5f, ink);
                        previous = point;
                    }
                }).AlignSelf(Align.Stretch).Height(55).AccessibleName($"{label} · {current}").TestId("metric-chart"),
                Caption($"{Insight("Peak", "峰值")} · {scale}"))
                .AlignItems(Align.Stretch).Background(Paper).CornerRadius(6).Border(1, Line).Padding(10, 6).Gap(3);
        }
    }
}
