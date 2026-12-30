using Forehold.Desktop.Cluster;
using KState = Forehold.Clusters.State;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    static string OverviewText(string en, string zh) => Chinese ? zh : en;
    static readonly ResourceType OverviewEvents = RelatedReads.TypeFor(Relation.Events);
    static readonly ResourceType[] OverviewTypes = [ResourceType.Deployments, ResourceType.Pods,
        OverviewEvents, .. ResourceType.BuiltIns.Where(t => t.Section == Cluster.Section.Workloads &&
            t != ResourceType.Deployments && t != ResourceType.Pods), RelatedReads.TypeFor(Relation.Services)];
    OverviewReading? nodeAccess;
    int overviewRequest;
    readonly Dictionary<ResourceType, CancellationTokenSource> projecting = [];
    internal readonly Dictionary<ResourceType, OverviewReading> Readings = [];
    [State] internal partial int OverviewVersion { get; set; }
    [State] internal partial ResourceType? OverviewBusy { get; set; }
    [State] internal partial bool OverviewIdentity { get; set; }

    bool OverviewScopeAllowed(string scope) => ValidScope(scope);

    void LeaveOverview()
    {
        overviewRequest++;
        OverviewBusy = null;
        OverviewIdentity = false;
    }

    void ResetOverview()
    {
        foreach (var task in projecting.Values) task.Cancel();
        projecting.Clear();
        Readings.Clear();
        LeaveOverview();
        OverviewVersion++;
    }

    void ExpirePodOverview(string ns)
    {
        if (ScopeName != ns && ScopeName != ResourceView.All) return;
        var pods = ResourceType.Pods;
        // A projection started before the log response must not restore freshness.
        if (projecting.Remove(pods, out var request)) request.Cancel();
        if (Readings.TryGetValue(pods, out var old))
            Readings[pods] = old with { Expired = static () => true };
        OverviewVersion++;
    }

    void RememberList(ClusterBrowser owner, ResourceView view)
    {
        if (view.Type.Gvr == ("", "v1", "nodes") && Snapshot is { } nodes && !Loading)
            nodeAccess = new(nodes.State, nodes.AttemptedAt, nodes.ObservedAt, null, owner.OverviewExpiry(nodes));
        if (!OverviewScopeAllowed(view.Namespace) || view.Namespace != ScopeName ||
            OverviewTypes.FirstOrDefault(t => t.Gvr == view.Type.Gvr && t.Kind == view.Type.Kind) is not { } type) return;
        if (Snapshot is { } page && !Loading)
            _ = Summarize(owner, type, page);
        else if (Readings.TryGetValue(type, out var old))
            Readings[type] = old with { Expired = static () => true };
    }

    async Task Summarize(ClusterBrowser owner, ResourceType type, Observation<ResourcePage> page)
    {
        if (projecting.Remove(type, out var prior)) prior.Cancel();
        var scope = ScopeName;
        var expired = owner.OverviewExpiry(page);
        var summary = Readings.GetValueOrDefault(type)?.Summary;
        using var request = projecting[type] = new();
        var token = request.Token;
        try
        {
            if (page.Value is { } data && summary?.Stamp != data.Stamp)
                summary = await Task.Run(() => OverviewSummary.Project(data, scope, token), token);
            if (token.IsCancellationRequested || !Live(owner) || scope != ScopeName) return;
            Readings[type] = new(page.State, page.AttemptedAt, page.ObservedAt ?? Readings.GetValueOrDefault(type)?.Success,
                summary, expired);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (projecting.GetValueOrDefault(type) == request)
            {
                projecting.Remove(type);
                OverviewVersion++;
            }
        }
    }

    async Task LoadOverview(bool refresh = false)
    {
        if (Browser is not { } owner || !OverviewScopeAllowed(ScopeName)) return;
        var scope = ScopeName;
        // A manual refresh also checks types the user has already opened, never all discovered kinds.
        ResourceType[] defaults = [ResourceType.Deployments, OverviewEvents, ResourceType.Pods];
        var types = refresh ? defaults.Union(Readings.Keys).ToArray() : defaults;
        foreach (var type in types)
        {
            if (Browser != owner || ScopeName != scope || !IsActiveWorkspace || Screen != Surface.Workspace ||
                View != null || Picking || OverviewBusy != null) return;
            if (!refresh && Readings.ContainsKey(type)) continue;
            await ReadOverview(type);
            if (Browser != owner || ScopeName != scope || View != null) return;
            if (Readings.TryGetValue(type, out var result) && result.State is KState.Unavailable or KState.Unauthorized &&
                Readings.Values.All(r => r.State == result.State))
            {
                Disconnect();
                Error = Problem(result.State.Value);
                return;
            }
        }
    }

    internal async Task ReadOverview(ResourceType type)
    {
        if (!IsActiveWorkspace || Browser is not { } owner || !Live(owner) || View != null || Picking || OverviewBusy != null ||
            !OverviewScopeAllowed(ScopeName) || !OverviewTypes.Contains(type) || projecting.ContainsKey(type)) return;
        var scope = ScopeName;
        int id = ++overviewRequest;
        OverviewBusy = type;
        try
        {
            var view = owner.Select(type, scope);
            var page = await view.RowsAsync(refresh: Readings.ContainsKey(type));
            if (!Live(owner) || overviewRequest != id || View != null || !view.IsCurrent || !page.IsCurrent) return;
            _ = Expire(page);
            await Summarize(owner, type, page);
        }
        catch
        {
            if (!Live(owner) || overviewRequest != id || scope != ScopeName) return;
            var old = Readings.GetValueOrDefault(type);
            Readings[type] = new(null, DateTimeOffset.UtcNow, old?.Success, old?.Summary, static () => true);
            OverviewVersion++;
        }
        finally
        {
            if (Browser == owner && overviewRequest == id)
            {
                OverviewBusy = null;
                UpdateTasks();
            }
        }
    }

    Node ClusterOverview()
    {
        var context = Review?.Context;
        return Column(Row(Text(Words.Overview).FontSize(20).FontWeight(600).MaxLines(1).Grow(),
            Show(() => OverviewBusy != null, () => ProgressRing().Width(18).Height(18),
                () => ActionIcon(I.ArrowSync20Regular, Local("Refresh summaries", "刷新摘要"), () => _ = LoadOverview(true))
                    .Enabled(() => !OverviewIdentity && OverviewScopeAllowed(ScopeName)).TestId("overview-refresh")),
            ToggleButton(Words.Context, () => OverviewIdentity, value => OverviewIdentity = value).TestId("overview-identity"),
            NamespaceButton()).Gap(10).Height(52).Padding(16, 0).AlignItems(Align.Center),
            Show(() => OverviewIdentity, () => ScrollView(Column(
                TrustLine(Words.Cluster, context?.Cluster ?? ""), TrustLine(Words.User, context?.User ?? ""),
                TrustLine(Words.ApiServer, context?.Server ?? ""), TrustLine(Words.Context, Target!.Context!),
                TrustLine(Words.ConfigSHA256, Review?.Fingerprint ?? ""),
                TrustLine(Words.Session, Browser!.Lease.Generation.ToString())).Padding(20).Gap(12)).Grow(),
                () => Dynamic(OverviewBody))).Grow();
    }

    Node OverviewBody()
    {
        _ = OverviewVersion;
        _ = AgeVersion;
        var scope = ScopeName;
        var allowed = OverviewScopeAllowed(scope);
        if (!allowed)
            return Center(Glyph(I.Folder20Regular, 30).Foreground(Muted),
                Title(Local("Choose a namespace to view its overview", "选择一个命名空间查看概览")),
                Button(Words.SelectNamespace, () => OpenNamespaces(null)).TestId("overview-choose-namespace"));
        var busy = OverviewBusy;
        var namespaces = Browser?.OverviewNamespaces;
        var nodes = nodeAccess;
        var denied = Readings.Values.Count(r => r.State == KState.Denied) +
            (namespaces?.State == KState.Denied ? 1 : 0) + (nodes?.State == KState.Denied ? 1 : 0);
        var hasSnapshot = Readings.Values.Any(r => r.Summary != null);
        Node Stat(ResourceType type, string label, bool readiness = false)
        {
            var sample = Readings.GetValueOrDefault(type);
            var stale = sample?.Summary != null && sample.Expired();
            var summary = sample?.Summary;
            int? count = readiness ? summary?.Ready : summary?.Issues;
            var tone = stale || count == null ? Muted : summary?.Issues > 0 ? ThemeColors.Caution : ThemeColors.Foreground;
            var hint = stale ? Words.Stale : summary is { Unknown: > 0 } ? $"{Words.Unknown} {summary.Unknown}" : "";
            var total = summary?.Total ?? 0;
            return Button(Slot(() => Column(
                Row(Show(() => window.Size.Width >= 990, () => Glyph(ResourceIcon(type), 17).Foreground(Muted)),
                    Caption(label).Grow(),
                    Show(() => window.Size.Width >= 990, () => Glyph(I.ChevronRight20Regular, 14).Foreground(Muted)))
                    .Gap(7).AlignItems(Align.Center),
                Row(Text(count?.ToString() ?? "—").Color(tone).FontSize(24).FontWeight(600),
                    Caption(summary == null ? "" : $"/ {total}"), Spacer(), Caption(hint)).Gap(6).AlignItems(Align.Center),
                Show(() => busy == type, () => ProgressBar(), () => ProgressBar(
                    () => total == 0 ? 0 : 100d * (count ?? 0) / total, showPaused: () => !readiness && count > 0)
                    .Enabled(!stale)))
                .Gap(7).AlignSelf(Align.Stretch, Align.Center), label),
                () =>
                {
                    if (ScopeName != scope) return;
                    Visit(new(type, scope) { IssuesOnly = !readiness && count > 0 });
                }).Grow().Padding(12, 10).ToolTip(label).TestId($"overview-{type.Resource}");
        }

        var issues = OverviewTypes.SelectMany(type => Readings.GetValueOrDefault(type)?.Summary?.Examples
            .Select(issue => (type, issue)) ?? []).ToArray();
        int total = Readings.Values.Sum(x => x.Summary?.Issues ?? 0);
        var entries = OverviewTypes.Select(type => (type, sample: Readings.GetValueOrDefault(type))).ToArray();
        var attention = Column(Row(Title(OverviewText("Needs attention", "需要关注")).Grow(),
            Caption(!hasSnapshot ? "—" : issues.Length == total ? total.ToString() : $"{issues.Length} / {total}"))
            .Height(32).AlignItems(Align.Center), HRule(),
            issues.Length > 0 ? List(() => issues, x => x.issue, x => OverviewRow(x.type, x.issue))
                .ItemExtent(68).Grow() :
            Center(Show(() => busy != null, () => ProgressRing().Width(22).Height(22),
                    () => Glyph(hasSnapshot ? I.CheckmarkCircle20Regular : I.CubeMultiple20Regular, 24).Foreground(Muted)),
                Text(busy != null ? Words.Loading :
                    hasSnapshot ? OverviewText("No issues in loaded snapshots", "已载入的快照中没有异常") :
                    OverviewText("Select a resource type to load its summary.", "选择资源类型查看摘要。"))
                    .Wrap().Color(Muted))).Gap(4).Grow();
        var access = Column(Row(Title(OverviewText("Resource summaries", "资源摘要")).Grow(),
            Caption(denied == 0 ? "" : $"{OverviewText("Denied", "拒绝")} {denied}"))
            .Height(32).AlignItems(Align.Center).Gap(8), HRule(),
            List(() => entries, x => x.type, x => OverviewAccess(x.type, x.sample, allowed, busy)).ItemExtent(44).Grow(),
            Show(() => namespaces != null, () => Text($"{Words.NavNamespace} · {Problem(namespaces!.State)} {Freshness(namespaces)}")
                .FontSize(12).Color(Muted).Wrap()),
            Show(() => nodes != null, () => Text($"{Words.NavNode} · {Problem(nodes!.State!.Value)} {OverviewTime(nodes)}")
                .FontSize(12).Color(Muted).Wrap())).Gap(4).Grow();
        return Column(Row(Stat(ResourceType.Deployments, OverviewText("Deployment readiness", "Deployment 就绪"), true),
                Stat(ResourceType.Pods, OverviewText("Pod issues", "异常 Pod")),
                Stat(OverviewEvents, OverviewText("Warning events", "警告事件"))).Gap(12),
            window.Size.Width < 1050 ? Column(attention, access).Gap(10).Grow() :
                Row(attention, access).Gap(24).Grow())
            .Gap(14).Padding(start: 16, end: 16, bottom: 12).Grow();
    }

    Node OverviewAccess(ResourceType type, OverviewReading? sample, bool allowed, ResourceType? busy)
    {
        var reading = busy == type || projecting.ContainsKey(type);
        var stale = sample?.Expired() == true;
        var status = sample switch
        {
            _ when reading => Words.Reading,
            null => OverviewText("Load", "读取"),
            { State: KState.Ok, Summary: { } s } => Words.ItemCount(s.Total) +
                (stale ? $" · {Words.Stale}" : type.Projection == Projection.Metadata ? $" · {Words.MetadataOnly}" : ""),
            { State: { } state } => Problem(state),
            _ => Words.StaleReadFailure
        };
        var label = $"{(sample == null ? OverviewText("Load", "读取") : Words.Reload)} · {ResourceName(type)}";
        var hint = sample == null ? label : $"{label}\n{status} · {OverviewTime(sample)}";
        return SubtleButton(Slot(() => Row(Glyph(ResourceIcon(type), 17), Text(ResourceName(type)).MaxLines(1).Grow(),
                Text(status).FontSize(12).Color(sample != null && sample.State != KState.Ok ? ThemeColors.Caution : Muted)
                    .MaxLines(1),
                reading ? ProgressRing().Width(16).Height(16) :
                    Glyph(sample == null ? I.Add20Regular : I.ArrowSync20Regular, 16).Foreground(Muted))
            .Gap(9).AlignItems(Align.Center).AlignSelf(Align.Stretch, Align.Center), $"{label} {status}"),
            () => _ = ReadOverview(type)).Height(44).Padding(8, 0).ToolTip(hint)
            .Enabled(allowed && busy == null && !reading).TestId($"overview-read-{type.Kind}");
    }

    static string OverviewTime(OverviewReading sample) =>
        sample.Success == null ? Words.NoSnapshot(sample.Attempt.LocalDateTime.ToString("HH:mm:ss")) :
            $"{(sample.Expired() ? Words.Stale : Words.SnapshotLabel)} {sample.Success.Value.LocalDateTime:HH:mm:ss} · {Words.Tried} {sample.Attempt.LocalDateTime:HH:mm:ss}";

    Node OverviewRow(ResourceType type, OverviewIssue issue)
    {
        var id = issue.Id;
        var sample = Readings[type];
        var parts = new List<string>();
        if (issue.Phase != "") parts.Add(PodPhase(issue.Phase));
        if (issue.Reason != "" && issue.Reason != issue.Phase) parts.Add(issue.Reason);
        if (issue.Subject != "") parts.Add(issue.Subject);
        if (issue.Desired != null) parts.Add($"{Words.Ready} {issue.Ready?.ToString() ?? "—"}/{issue.Desired}");
        if (issue.Updated < issue.Desired) parts.Add($"{Words.Updated} {issue.Updated}");
        if (issue.Available < issue.Desired) parts.Add($"{Words.Available} {issue.Available}");
        if (issue.Misscheduled > 0) parts.Add($"{OverviewText("Misscheduled", "错调度")} {issue.Misscheduled}");
        if (issue.Unavailable > 0) parts.Add($"{OverviewText("Unavailable", "不可用")} {issue.Unavailable}");
        if (issue.Failed > 0) parts.Add($"{Words.Failed} {issue.Failed}");
        if (issue.Behind) parts.Add(OverviewText("Generation pending", "等待控制器观察"));
        if (issue.Count != null) parts.Add($"{(type == ResourceType.Pods ? Words.Restarts : Words.Count)} {issue.Count}");
        if (issue.Exit != null) parts.Add($"{Words.LastExitCode} {issue.Exit}");
        var text = string.Join(" · ", parts);
        var title = $"{type.Kind} · {id.Name}";
        bool Enabled() => id.Name != "" && id.Uid != "" && id.Namespace == ScopeName && OverviewScopeAllowed(id.Namespace) &&
            OverviewBusy == null && !projecting.ContainsKey(type) && Readings.GetValueOrDefault(type) == sample && !sample.Expired();
        return SubtleButton(Slot(() => Row(Glyph(ResourceIcon(type), 18).Foreground(Muted),
            Column(Row(Title(id.Name).Grow(), Caption(sample.Expired() ? Words.Stale : ResourceName(type)),
                Glyph(I.ChevronRight20Regular, 15).Foreground(Enabled() ? Blue : Muted)).Gap(6)
                .AlignItems(Align.Center), Text(text).FontSize(12).Color(ThemeColors.Caution).Wrap().MaxLines(2))
            .Gap(4).Grow()).AlignItems(Align.Center).Gap(12).AlignSelf(Align.Stretch, Align.Center),
            $"{Words.Details} · {title} · {text}"), () =>
            {
                if (Enabled()) Visit(new(type, id.Namespace, Target: new(id.Namespace, id.Name, id.Uid)));
            }).Height(68).Padding(8).ToolTip($"{title} · {id.Namespace} · {id.Uid}\n{text}")
            .Enabled(Enabled).TestId($"overview-issue-{id.Uid}");
    }
}
