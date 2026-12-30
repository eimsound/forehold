using System.Collections.Immutable;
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

    internal double? MemoryPercent => latest is { MemoryBytes: { } usage, LimitBytes: > 0 }
        ? 100d * usage / latest.LimitBytes.Value : null;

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
                        () => AccentButton(Insight("Start sampling", "开始采样"), () => _ = owner.Inspect(DetailTab.Metrics, true))
                            .Enabled(() => !owner.MetricBusy && owner.DetailError == "" && owner.Facts.Length != 0)
                            .TestId("start-sampling")),
                    Show(() => owner.Inspecting, () => SubtleButton(Words.Cancel, owner.StopMetrics),
                        () => Text(() => owner.Sampling ? Insight("Sampling · 3 s", "采样中 · 3 秒") :
                            Insight("Snapshot", "快照")).Color(Muted).FontSize(12)))
                    .Gap(10).Padding(12, 8).AlignItems(Align.Center),
                Show(() => owner.DetailError != "", () =>
                    Text(() => owner.DetailError).Wrap().Color(ThemeColors.Critical).Padding(12, 4)),
                ScrollView(Show(() => owner.Facts.Length == 5 && owner.metricHistory != null, Charts,
                    () => Show(() => owner.Inspecting, () => Center(ProgressRing(), Caption(Words.Loading)),
                        () => Center(Caption(Words.Unknown))))).Grow()).Grow();
        }

        readonly record struct Snapshot(ImmutableArray<Sample> Cpu, ImmutableArray<Sample> Memory, double? Usage);
        readonly Signal<Snapshot> snapshot = new(new([], [], null));
        // Both series append in lockstep. Pin the CPU sample by identity, even for
        // gaps sharing a timestamp. Null follows the latest point.
        readonly Signal<Sample?> pinned = new(null);

        int FocusIndex()
        {
            var samples = snapshot.Value.Cpu;
            if (pinned.Value is not { } point) return samples.Length - 1;
            for (int i = 0; i < samples.Length; i++)
                if (ReferenceEquals(samples[i], point)) return i;
            return 0; // The pinned point aged out of the rolling window.
        }

        void SelectSample(int index)
        {
            var samples = snapshot.Value.Cpu;
            if (samples.IsEmpty)
            {
                pinned.Value = null;
                return;
            }
            index = Math.Clamp(index, 0, samples.Length - 1);
            pinned.Value = index == samples.Length - 1 ? null : samples[index];
        }

        string Value(int index) => owner.Facts is { Length: 5 } facts ? facts[index].Value : Words.Unknown;

        Node Charts()
        {
            // Read each bounded series once per update, shared by paint and text.
            Effect.Start(() =>
            {
                if (owner.Facts.Length != 5 || owner.metricHistory is not { } history) return;
                snapshot.Value = new(history.Cpu.Read(), history.Memory.Read(), history.MemoryPercent);
            });
            return Column(
                Dynamic(() => Row(Caption($"{Words.Samples} · {snapshot.Value.Cpu.Length} / {MetricHistory.Capacity}"), Spacer(),
                    Caption($"{snapshot.Value.Cpu[0].At.ToLocalTime():HH:mm:ss} – {Value(0)}")).AlignItems(Align.Center)),
                Chart(Insight("CPU · % of one core", "CPU · 单核占比"), Metric.CpuPercentOfOneCore, Blue),
                Chart(Insight("Memory · raw usage", "内存 · 原始用量"), Metric.MemoryBytesIncludingCache, ThemeColors.Success),
                Dynamic(() => Row(Caption(Words.MemoryLimit), Title(Value(3)), Spacer(),
                    Caption(Words.Processes), Title(Value(4))).Gap(6).AlignItems(Align.Center)),
                Show(() => snapshot.Value.Usage.HasValue, () => Row(
                        ProgressBar(() => snapshot.Value.Usage ?? 0, showError: () => snapshot.Value.Usage >= 100)
                            .Grow().TestId("memory-use"),
                        Text(() => $"{snapshot.Value.Usage:0.#}%").FontSize(12).Color(Muted)).Gap(8).AlignItems(Align.Center)),
                Show(() => snapshot.Value.Cpu.Any(p => p.Gap.HasValue) || snapshot.Value.Memory.Any(p => p.Gap.HasValue), () =>
                    Text(Insight("Gaps mark missing or interrupted samples.", "断点表示缺样或采样中断。")).FontSize(12).Color(Muted).Wrap()))
                .AlignItems(Align.Stretch).Gap(10).Padding(12, 4);
        }

        Node Chart(string label, Metric metric, ColorToken color)
        {
            var cpu = metric == Metric.CpuPercentOfOneCore;
            var fact = cpu ? 1 : 2;
            ImmutableArray<Sample> Series() => cpu ? snapshot.Value.Cpu : snapshot.Value.Memory;
            string Format(double? value) => value == null ? Words.Unknown : cpu
                ? $"{value:0.##}%" : Inventory.Size(value);
            string Readout()
            {
                var sample = Series()[FocusIndex()];
                return $"{sample.At.ToLocalTime():HH:mm:ss}   {Format(sample.Value)}";
            }
            var chart = Canvas(ctx =>
                {
                    var samples = Series();
                    var peak = samples.Max(s => s.Value);
                    var ceiling = peak is > 0 ? peak.Value : 1;
                    var width = ctx.Size.Width - 8;
                    var height = ctx.Size.Height - 8;
                    var ink = ctx.Resolve(color);
                    for (var i = 0; i <= 2; i++)
                    {
                        var y = 4 + i * height / 2;
                        ctx.DrawLine(new(4, y), new(width + 4, y), ctx.Resolve(Line), 1);
                    }
                    var focus = FocusIndex();
                    var cursor = 4 + width * focus / Math.Max(1, samples.Length - 1);
                    ctx.DrawLine(new(cursor, 4), new(cursor, height + 4), ctx.Resolve(Muted), 1);
                    Point? previous = null;
                    for (int i = 0; i < samples.Length; i++)
                    {
                        var x = 4 + width * i / Math.Max(1, samples.Length - 1);
                        if (samples[i].Value is not { } value)
                        {
                            previous = null;
                            ctx.DrawLine(new(x, height + 1), new(x, height + 7), ctx.Resolve(Muted), 1);
                            continue;
                        }
                        var point = new Point(x, 4 + height * (1 - (float)(value / ceiling)));
                        if (previous is { } from) ctx.DrawLine(from, point, ink, 2);
                        ctx.FillCircle(point, i == focus ? 4 : 2, ink);
                        previous = point;
                    }
                }).AlignSelf(Align.Stretch).Height(66).AccessibleName(() => $"{label} · {Value(fact)}").TestId("metric-chart");
            chart.Focusable().FocusVisible(s => s.FocusVisual()).OnPointerPressed(e =>
                {
                    var fraction = (e.Position.X - 4) / Math.Max(1, chart.Bounds.Width - 8);
                    SelectSample((int)Math.Round(fraction * (Series().Length - 1)));
                })
                .OnKeyDown(e =>
                {
                    if (e.Modifiers != KeyModifiers.None) return;
                    int delta = e.Key.Named switch { NamedKey.ArrowLeft => -1, NamedKey.ArrowRight => 1, _ => 0 };
                    if (delta == 0) return;
                    SelectSample(FocusIndex() + delta);
                    e.Handled = true;
                }).ToolTip(Insight("Click or use ← / → to inspect a sample.", "点击图表或按 ← / → 查看采样值。"));
            return Column(Row(Caption(label).Grow(), Text(() => Value(fact)).FontSize(16).FontWeight(600).Color(color))
                    .AlignItems(Align.Center), chart,
                Row(Text(() => $"{Insight("Peak", "峰值")} · {Format(Series().Max(s => s.Value))}")
                        .FontSize(12).Color(Muted), Spacer(),
                    Text(Readout).FontSize(12).TestId("sample-value")).AlignItems(Align.Center))
                .AlignItems(Align.Stretch).Background(Paper).CornerRadius(6).Border(1, Line).Padding(10, 6).Gap(3);
        }
    }
}
