using Forehold.Application;
using Forehold.Diagnostics;

namespace Forehold.Desktop;

internal enum DetailTab { Summary, Evidence, Logs, Metrics, Environment }
internal sealed record FactLine(string Label, string Value);

internal static class Tail
{
    internal static LogSnapshot Snapshot(IEnumerable<LogEntry> entries)
    {
        var ring = new LiveLogRing();
        LiveLogLines? lines = null;
        bool gap = false;
        foreach (var entry in entries)
        {
            if (entry.Gap != null)
            {
                gap = true;
                lines?.Finish();
                lines = null;
                ring.Append(Words.LogsTruncated);
                continue;
            }
            lines ??= new(entry.Source, (channel, text, _) => ring.Append($"[{channel}]  {text}"));
            lines.Push(entry, 0);
        }
        lines?.Finish();
        return new(ring.Count, i => ring.GetText(ring.KeyAt(i)), gap || ring.Evicted > 0);
    }
}

internal sealed partial class Shell
{
    [State] internal partial DetailTab Tab { get; set; }
    [State] internal partial string DetailError { get; set; } = "";
    [State] internal partial bool Inspecting { get; set; }
    [State] internal partial FactLine[] Facts { get; set; } = [];
    [State] internal partial LogSnapshot? Lines { get; set; }
    string logSearch = "";
    Overview? overview;

    void CloseDetail()
    {
        ActiveWrite?.Revoke();
        Sampling = false;
        metricHistory = null;
        Cancel(ref inspecting);
        ForwardRow = Selected = null;
        Selection = new HashSet<ResourceRow>();
        PickingLogs = null;
        overview = null;
        Facts = [];
        Lines = null;
        logSearch = DetailError = "";
        Inspecting = false;
        Tab = DetailTab.Summary;
    }

    static FactLine[] EvidenceFacts(Overview value, DetailTab tab)
    {
        var e = value.Evidence;
        if (tab == DetailTab.Environment)
        {
            var values = e.EnvironmentState == EvidenceState.Known && e.Environment != null
                ? e.Environment.Select(pair => $"{pair.Key}={pair.Value}")
                : e.Environment == null && e.EnvironmentState is EvidenceState.Unread or EvidenceState.Known
                    ? e.EnvironmentKeys : null;
            if (values == null) return [new(Words.Environment, e.EnvironmentState.ToString())];
            return values.Order(StringComparer.Ordinal).Select(v => new FactLine(Words.EnvironmentVariable, v))
                .DefaultIfEmpty(new FactLine(Words.Environment, Words.None)).ToArray();
        }
        var facts = new List<FactLine>
        {
            new(Words.Status, EngineState(Known(value.State))),
            new(Words.Health, EngineHealth(Known(value.Health))),
            new(Words.RestartCount, value.Restarts?.ToString() ?? Words.Unknown),
            new(Words.ExecutionID, e.Source.ContainerInstanceId == e.Source.WorkloadId ? Words.Unknown : e.Source.ContainerInstanceId),
            new(Words.Image, Known(e.Tag)),
            new(e.Digest?.Kind switch
            {
                DigestKind.Manifest => Words.ManifestDigest,
                DigestKind.Configuration => Words.ConfigDigest,
                DigestKind.Index => Words.IndexDigest,
                _ => Words.Digest
            }, Known(e.Digest?.Value)),
            new(Words.Platform, Known(e.Digest?.Platform))
        };
        if (e.Ports is { Count: > 0 })
        {
            facts.Add(PortScope());
            facts.AddRange(e.Ports.Select(p => new FactLine(Words.PublishedAt, Publication(p.Address, p.Published, p.Target, p.Protocol))));
        }
        else facts.Add(new(Words.PublishedPorts, e.Ports == null ? Words.Unknown : Words.None));
        foreach (var port in value.ExposedPorts)
            facts.Add(new(e.Ports == null ? Insight("Declared port", "声明端口") : ExposedLabel, Inventory.Exposure(port)));
        if (e.MountsState != EvidenceState.Known) facts.Add(new(Words.Mount, e.MountsState.ToString()));
        if (e.Mounts is { Count: > 0 })
            facts.AddRange(e.Mounts.Select(m => new FactLine(m.Kind switch
            {
                "volume" => Words.Volume, "bind" => Words.BindMount, "tmpfs" => Words.TmpfsMount, _ => m.Kind
            }, $"{MountSource(m)} → {m.Target}  {(m.ReadOnly ? Words.ReadOnly : Words.Writable)}")));
        else if (e.MountsState == EvidenceState.Known) facts.Add(new(Words.Mount, e.Mounts == null ? Words.Unknown : Words.None));
        facts.Add(new(Words.Environment, e.EnvironmentState == EvidenceState.Known ? e.Environment?.Count.ToString() ?? Words.Unknown : e.EnvironmentState.ToString()));
        return facts.ToArray();
    }

    void RelabelDetail()
    {
        if (Facts.Length == 0) return;
        if (Tab is DetailTab.Evidence or DetailTab.Environment && overview != null) Facts = EvidenceFacts(overview, Tab);
        else if (Tab == DetailTab.Metrics && metricHistory != null) Facts = metricHistory.Facts();
    }

    async Task Inspect(DetailTab tab, bool repeat = false)
    {
        if (Engine is not { } engine || Selected?.Container is not { } row) return;
        if (tab == DetailTab.Metrics && (MetricBusy || !MetricsVisible(engine, row))) return;
        if (repeat && (Tab != DetailTab.Metrics || metricHistory == null || DetailError != "")) return;
        if (Sampling) StopMetrics();
        Cancel(ref inspecting);
        Tab = tab;
        Inspecting = false;
        DetailError = logSearch = "";
        Lines = null;
        Facts = tab == DetailTab.Metrics && metricHistory != null ? metricHistory.Facts() : [];
        if (tab == DetailTab.Summary) return;
        Inspecting = !repeat;
        Sampling = repeat;
        if (tab == DetailTab.Metrics) MetricBusy = true;
        using var request = inspecting = CancellationTokenSource.CreateLinkedTokenSource(engine.Lease.Lifetime);
        var token = request.Token;

        try
        {
#if FOREHOLD_WEB
            using (await DetailRead(engine, row.Source, null, token))
#endif
            {
                // Pin the attempt even if a subsequent log or metric read fails.
                var current = overview ?? await Task.Run(() => engine.OverviewAsync(row.Source, token));
                if (inspecting != request || Engine != engine) return;
                engine.Lease.ThrowIfExpired();
                overview = current;
            }
            var pinned = overview;
            if (tab == DetailTab.Metrics)
            {
                await SampleMetrics(engine, row, pinned.Evidence.Source, request, repeat);
                return;
            }
#if FOREHOLD_WEB
            using var read = tab == DetailTab.Logs ? await DetailRead(engine, row.Source, pinned.Evidence.Source, token) : null;
#endif
            var language = UiText.Locale;
            var result = await Task.Run(async () =>
            {
                var source = pinned.Evidence.Source;
                LogSnapshot? logs = null;
                FactLine[] facts = [];
                if (tab is DetailTab.Evidence or DetailTab.Environment) facts = EvidenceFacts(pinned, tab);
                else if (source == row.Source) throw new InvalidOperationException();
                else if (tab == DetailTab.Logs) logs = Tail.Snapshot(await engine.LogsAsync(source, token));
                return (facts, logs);
            });
            if (inspecting != request || Engine != engine) return;
            engine.Lease.ThrowIfExpired();
            (Facts, Lines) = result;
            if (language != UiText.Locale) RelabelDetail();
        }
        catch (Exception e)
        {
            if (inspecting == request)
            {
                if (tab == DetailTab.Metrics) metricHistory?.Interrupt();
                DetailError = Describe(e);
            }
        }
        finally
        {
            if (tab == DetailTab.Metrics) MetricBusy = false;
            if (inspecting == request) { inspecting = null; Sampling = Inspecting = false; UpdateTasks(); }
        }
    }

    static Node Fact(FactLine line) => Column(Row(Text(line.Label).Color(Muted).FontSize(12).Wrap().Width(98),
            Text(line.Value).Wrap().Grow().ToolTip(line.Value)).Padding(14, 10).Gap(6), HRule());

    Node Summary(ResourceRow row)
    {
        if (row.Container is { } container) return ContainerSummary(row, container);
        if (row.Entries != null) return ProjectSummary(row);
        var labels = Headers(Area);
        var facts = row.Cells.Select((s, i) => new FactLine(labels[i],
            i == 0 && row.Tags is { Length: 0 } ? Words.Untagged :
            i == 1 && Area == Section.Pods ? EngineState(s) : s)).ToList();
        if (Area == Section.Pods) facts.Add(new("ID", row.Id));
        if (row.Tags is { Length: > 1 })
            facts.AddRange(row.Tags.Select(tag => new FactLine(Words.ImageTag, tag)));
        return List(() => facts.Select((fact, i) => (fact, i)), item => item.i,
            item => Fact(item.fact)).SelectionArea().Grow();
    }

    Node LogPanel() => Column(
        Text(Words.EngineLogsWarning).Wrap()
            .FontSize(12).Color(Muted).Padding(12, 8),
        Lines is { } lines ? new TailViewer(this, lines, "lines", 100).Padding(12, 0).Grow()
            : Center(Caption(Words.NoLogs))).Grow();

    Node Detail(ResourceRow row)
    {
        Node Switch(string label, DetailTab tab) => Hit(Column(Text(label).FontWeight(600).Padding(6, 6),
            Row().Height(2).AlignSelf(Align.Stretch).Background(() => Tab == tab ? Blue : ClearFill))
            .Foreground(() => Tab == tab ? Blue : Muted), () => _ = Inspect(tab)).TestId($"tab-{tab}");
        var pane = Column(
            Row(Glyph(Label(Area).Icon), Title(row.Cells[0]).Grow(),
                TerminalButton(row),
                Show(() => row.Container != null || row.Members != null, () => LogButton(() =>
                {
                    if (row.Members != null) PickingLogs = row;
                    else OpenEngineLog(row);
                }).Enabled(() => !Inspecting)),
                Show(() => Tab is DetailTab.Metrics or DetailTab.Logs,
                    () => ActionIcon(I.ArrowSync20Regular, Words.Reload, () => _ = Inspect(Tab))
                        .Enabled(() => !Inspecting && (Tab != DetailTab.Metrics || !MetricBusy)).TestId("reload-detail")),
                ActionIcon(I.Dismiss20Regular, Words.CloseDetails, CloseDetail).TestId("close-detail"))
                .Height(44).Padding(12, 0).Gap(7).AlignItems(Align.Center),
            Show(() => row.Container is { ManagedBy: not ContainerManager.None }, () =>
                Text($"{Insight("Management hints", "管理线索")} · {Management(row.Container!)}")
                    .FontSize(12).Color(Muted).Wrap().Padding(12, 5)),
            Dynamic(() => EngineActions(row)),
            Show(() => row.Container != null, () => Row(
                Switch(Words.Summary, DetailTab.Summary), Switch(Insight("Inspect", "检查"), DetailTab.Evidence),
                Switch(Insight("Env", "环境"), DetailTab.Environment),
                Switch(Words.Logs, DetailTab.Logs), Switch(Words.Metrics, DetailTab.Metrics)).Gap(2).Padding(8, 0)),
            HRule(), Dynamic(() =>
            {
                if (Tab == DetailTab.Metrics) return new MetricPanel(this, row).Grow();
                if (PickingLogs == row) return new ProjectLogPicker(this, row).Grow();
                if (Inspecting) return Center(Caption(Words.Loading), Button(Words.Cancel, () => _ = Inspect(DetailTab.Summary)));
                if (DetailError != "") return Center(Text(DetailError).Wrap().Color(ThemeColors.Critical));
                return Tab switch
                {
                    DetailTab.Summary => Summary(row),
                    DetailTab.Logs => LogPanel(),
                    _ => new InspectPane(this, overview!, Tab == DetailTab.Environment).Grow()
                };
            })).Background(Side).Grow();
        return Row(VRule(), pane).Width(() => window.Size.Width >= 1080 ? Math.Min(480, window.Size.Width * .33f)
            : window.Size.Width - (window.Size.Width < 1000 ? 231 : 280)).TestId("detail");
    }
}
