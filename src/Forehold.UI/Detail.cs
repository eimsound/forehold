using Forehold.Application;
using Forehold.Diagnostics;

namespace Forehold.Desktop;

internal enum DetailTab { Summary, Evidence, Logs, Metrics, Environment }
internal sealed record FactLine(string Label, string Value)
{
    public EvidenceState? Availability { get; }
    public FactLine(string label, EvidenceState state) : this(label, state.ToString()) => Availability = state;
}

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
        Sampling = ExpandedDetail = false;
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
            if (values == null) return [new(Words.Environment, e.EnvironmentState)];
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
        if (e.MountsState != EvidenceState.Known) facts.Add(new(Words.Mount, e.MountsState));
        if (e.Mounts is { Count: > 0 })
            facts.AddRange(e.Mounts.Select(m => new FactLine(m.Kind switch
            {
                "volume" => Words.Volume, "bind" => Words.BindMount, "tmpfs" => Words.TmpfsMount, _ => m.Kind
            }, $"{(m.SourceState == EvidenceState.Known ? m.Source : EvidenceLabel(m.SourceState))} → {m.Target}  {(m.ReadOnly ? Words.ReadOnly : Words.Writable)}")));
        else if (e.MountsState == EvidenceState.Known) facts.Add(new(Words.Mount, e.Mounts == null ? Words.Unknown : Words.None));
        facts.Add(e.EnvironmentState == EvidenceState.Known
            ? new(Words.Environment, e.Environment?.Count.ToString() ?? Words.Unknown)
            : new(Words.Environment, e.EnvironmentState));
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

    Node ResourceFact(FactLine line, string copyId, (string Id, Action Open)? link = null)
    {
        if (line.Value == Inventory.Unknown || string.IsNullOrWhiteSpace(line.Value)) return Fact(line);
        Node Value() => Text(line.Value).Wrap().Grow().ToolTip(line.Value);
        var copy = Insight($"Copy {line.Label}", $"复制{line.Label}");
        return Column(Row(Text(line.Label).Color(Muted).FontSize(12).Wrap().Width(98),
                link is { } action ? HyperlinkButton(Slot(() => Row(Value(), Glyph(I.ChevronRight20Regular, 14))
                        .Gap(5).AlignItems(Align.Center), $"{line.Label} · {line.Value}"), action.Open)
                    .AlignItems(Align.Stretch).Padding(0, 5).Grow().TestId(action.Id) : Value(),
                ActionIcon(I.Copy20Regular, copy, () => _ = CopyResourceValue(line.Value)).TestId(copyId))
            .AlignItems(Align.Center).Padding(14, 5).Gap(6), HRule());
    }

    void FilterResources(ResourceRow owner, Section target, string query)
    {
        if (!IsActiveWorkspace || Saving || Engine == null || Selected != owner) return;
        Navigate(target);
        FilterBy = InventoryFilter.All;
        Query = query;
        // A newly requested inventory applies the current query when it arrives.
        if (Data != null) _ = Project();
    }

    void ShowMember(ResourceRow owner, ResourceRow member)
    {
        if (!IsActiveWorkspace || Selected != owner || containers == null || Engine is not { } engine ||
            engine.Lease.Lifetime.IsCancellationRequested || Saving || !containers.Rows.Contains(member)) return;
        Navigate(Section.Containers);
        if (Area != Section.Containers) return;
        FilterBy = InventoryFilter.All;
        Query = member.Id;
        _ = Project(member: member);
    }

    Node Summary(ResourceRow row, string name)
    {
        if (row.Container is { } container) return ContainerSummary(row, container);
        if (row.Entries != null) return ProjectSummary(row);
        var labels = Headers(Area);
        var facts = row.Cells.Select((s, i) => new FactLine(labels[i],
            i == 0 ? name :
            i == 1 && Area == Section.Pods ? EngineState(s) : s)).ToList();
        if (Area == Section.Pods) facts.Add(new("ID", row.Id));
        if (row.Tags is { Length: > 1 })
            facts.AddRange(row.Tags.Where(tag => tag != name).Select(tag => new FactLine(Words.ImageTag, tag)));
        facts.AddRange(row.Digests.Select(digest => new FactLine(Words.Digest, digest)));

        // A pending write can invalidate the container cache while this detail stays open.
        var linkedAt = row.RelatedContainers.Length > 0 && !EngineSubmitting ? containers?.At : null;
        var links = linkedAt == null ? [] : row.RelatedContainers;
        Node Entry(int index)
        {
            if (index < facts.Count)
            {
                var field = facts[index];
                if (field.Label == "Compose" && row.ComposeProject is { } project)
                    return ResourceFact(field, "copy-project", ("asset-project",
                        () => FilterResources(row, Section.Projects, project)));
                if (row.Tags != null)
                {
                    if (index == 0 && row.Tags.Length > 0) return ResourceFact(field, "copy-image-tag");
                    if (field.Label == Words.ImageTag) return ResourceFact(field, "copy-image-alias");
                    if (field.Label == Words.Digest) return ResourceFact(field, "copy-digest");
                }
                if (index == 0 && row.Tags == null && field.Value != row.Id)
                    return ResourceFact(field, "copy-resource-name");
                if (Area == Section.Volumes && index == 3) return ResourceFact(field, "copy-mount-point");
                if (Area == Section.Pods && index == 2) return ResourceFact(field, "copy-infra-id");
                return Fact(field);
            }
            if (index == facts.Count) return Title(Insight(
                $"Containers · {links.Length} linked at {linkedAt:HH:mm:ss}",
                $"关联容器 · {links.Length} 个 · {linkedAt:HH:mm:ss}")).Padding(14, 12);
            var member = links[index - facts.Count - 1];
            return SubtleButton(Slot(() => Row(Title(member.Cells[0]).ToolTip(member.Cells[0]).Grow(),
                    Caption(EngineState(member.Cells[1])), Glyph(I.ChevronRight20Regular, 14))
                .Gap(6).AlignItems(Align.Center)), () => ShowMember(row, member))
                .AlignItems(Align.Stretch).Padding(14, 9).TestId("linked-container");
        }
        var count = facts.Count + (links.Length == 0 ? 0 : 1 + links.Length);
        return List(() => Enumerable.Range(0, count), i => i, Entry).SelectionArea().Grow();
    }

    async Task CopyResourceValue(string value)
    {
        bool copied;
        try { copied = window.Clipboard is { } clipboard && await clipboard.SetTextAsync(value); }
        catch (Exception) { copied = false; }
        if (!IsMounted || !IsActiveWorkspace) return;
        if (copied) Toast.Show(this, Insight("Copied to clipboard.", "已复制到剪贴板。"), InfoBarSeverity.Success, 1800);
        else Toast.Show(this, Words.CopyFailed, InfoBarSeverity.Error);
    }

    Node CopyIdentity(ResourceRow row) => ActionIcon(I.Copy20Regular,
        row.Id == row.Cells[0] ? Insight("Copy name", "复制名称") : Insight("Copy ID", "复制 ID"),
        () => _ = CopyResourceValue(row.Id)).Padding(5);

    Node LogPanel() => Column(
        Text(Words.EngineLogsWarning).Wrap()
            .FontSize(12).Color(Muted).Padding(12, 8),
        Lines is { } lines ? new TailViewer(this, lines, "lines", 100).Padding(12, 0).Grow()
            : Center(Caption(Words.NoLogs))).Grow();

    [State] private partial bool ExpandedDetail { get; set; }
    bool SplitDetail => !ExpandedDetail && window.Size.Width >= 1080;

    Node Detail(ResourceRow row)
    {
        var name = new Signal<string>(row.DisplayName(""));
        if (row.Tags is { Length: > 1 })
            Effect.Start(() => name.Value = row.DisplayName(Query));
        string Name() => name.Value;

        Node Tabs()
        {
            (DetailTab Key, string Label)[] tabs = [
                (DetailTab.Summary, Words.Summary), (DetailTab.Evidence, Insight("Inspect", "检查")),
                (DetailTab.Environment, Insight("Env", "环境")), (DetailTab.Logs, Words.Logs), (DetailTab.Metrics, Words.Metrics)
            ];
            return SelectorBar(() => tabs, tab => tab.Key,
                    tab => SelectorBarItem(tab.Label).ItemContainer(button => button.TestId($"tab-{tab.Key}")),
                    () => Tab, key => _ = Inspect(key))
                .AccessibleName(Words.Details).TestId("detail-tabs");
        }
        var pane = Column(
            Row(Glyph(row.Entries != null ? Label(Section.Projects).Icon : Label(Area).Icon),
                Text(Name).FontSize(14).FontWeight(600).MaxLines(1).ToolTip(() => Text(Name)).Grow(),
                CopyIdentity(row).TestId("copy-resource-id"),
                TerminalButton(row),
                Show(() => row.Container != null || row.Members != null, () => LogButton(() =>
                {
                    if (row.Members != null) PickingLogs = row;
                    else OpenEngineLog(row);
                }).Enabled(() => !Inspecting)),
                Show(() => Tab is DetailTab.Metrics or DetailTab.Logs,
                    () => ActionIcon(I.ArrowSync20Regular, Words.Reload, () => _ = Inspect(Tab))
                        .Enabled(() => !Inspecting && (Tab != DetailTab.Metrics || !MetricBusy)).TestId("reload-detail")),
                Show(() => window.Size.Width >= 1080, () => Dynamic(() =>
                    ActionIcon(ExpandedDetail ? I.ArrowMinimize20Regular : I.ArrowMaximize20Regular,
                        ExpandedDetail ? Insight("Show list", "显示列表") : Insight("Expand details", "展开详情"),
                        () => ExpandedDetail = !ExpandedDetail).TestId("expand-detail"))),
                ActionIcon(I.Dismiss20Regular, Words.CloseDetails, CloseDetail).TestId("close-detail"))
                .Height(44).Padding(12, 0).Gap(7).AlignItems(Align.Center),
            Dynamic(() => EngineActions(row)),
            Show(() => row.Container != null, Tabs),
            HRule(), Dynamic(() =>
            {
                if (Tab == DetailTab.Metrics) return PageEntrance(new MetricPanel(this, row).Grow());
                if (PickingLogs == row) return PageEntrance(new ProjectLogPicker(this, row).Grow());
                if (Inspecting) return Center(ProgressRing(), Caption(Words.Loading), Button(Words.Cancel, () => _ = Inspect(DetailTab.Summary)));
                if (DetailError != "") return Center(Text(DetailError).Wrap().Color(ThemeColors.Critical),
                    Button(Words.Retry, () => Inspect(Tab)).TestId("retry-detail"));
                return PageEntrance(Tab switch
                {
                    DetailTab.Summary => row.Tags == null ? Summary(row, row.Cells[0]) :
                        Dynamic(() => Summary(row, name.Value)).Grow(),
                    DetailTab.Logs => LogPanel(),
                    _ => new InspectPane(this, overview!, Tab == DetailTab.Environment).Grow()
                });
            })).Background(Side).Grow();
        return Row(VRule(), pane).Width(() => SplitDetail ? Math.Clamp(window.Size.Width * .35f, 390, 540)
            : float.NaN).Grow(() => SplitDetail ? 0 : 1).TestId("detail");
    }
}
