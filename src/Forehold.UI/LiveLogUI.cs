namespace Forehold.Desktop;

internal sealed partial class Shell
{
    internal bool CanReviewLive(LogTab tab) =>
        IsActiveWorkspace && tab.Snapshot.Value != null && tab.Live.Value == null && !tab.Ended.Value &&
        (tab.Pod == null ? CanReviewEngineLive(tab) : CanReviewPodLive(tab));

    bool CanReviewEngineLive(LogTab tab) =>
        Engine is { } engine && engine.Lease == tab.Lease && !tab.Lease.Lifetime.IsCancellationRequested &&
        fixture == null && tab.Members.Length is >= 1 and <= MemberLimit &&
#if FOREHOLD_WEB
        !Loading && engine.CanFollow && LiveServer != null && tab.Members.All(m => m.Attempt is { } attempt &&
            m.Source.WorkloadId == attempt.WorkloadId && engine.CanFollowAttempt(attempt));
#else
        VerifiedReader(engine) && tab.Members.All(m => m.Attempt is { } attempt &&
            m.Source.WorkloadId == attempt.WorkloadId && attempt.Generation == tab.Lease.Generation &&
            attempt.Profile == tab.Lease.ProfileId.ToString());
#endif

    Task ReviewLive(LogTab tab)
    {
        if (!CanReviewLive(tab) || tab.Busy.Value || tab.Paused.Value || !Attached(tab) ||
            ActiveLog != tab || Screen != Surface.Workspace || LogsCollapsed) return Task.CompletedTask;
        return tab.Pod == null ? ReviewEngineLive(tab) : ReviewPodLive(tab);
    }

    async Task ReviewEngineLive(LogTab tab)
    {
        if (Engine is not { } engine) return;
        var lease = tab.Lease;
        using var request = tab.Request = CancellationTokenSource.CreateLinkedTokenSource(lease.Lifetime);
        var token = request.Token;
        tab.Busy.Value = true;
        var attempts = tab.Members.Select(m => m.Attempt!).ToArray();
        bool Current() => !token.IsCancellationRequested && tab.Request == request && Attached(tab) &&
            Engine == engine && ActiveLog == tab && Screen == Surface.Workspace && !LogsCollapsed &&
            CanReviewLive(tab) && !tab.Paused.Value && attempts.SequenceEqual(tab.Members.Select(m => m.Attempt));
        try
        {
            if (!SafeText(lease.Endpoint) || !SafeText(Name(LiveProfile(lease))) ||
                attempts.Distinct().Count() != attempts.Length) throw new InvalidDataException();
            var reviewSource = await ReviewLogSource(engine, tab, attempts, Current, token);
            if (reviewSource is not { } source || !Current()) return;
            var feed = new LiveLogFeed(source.Inputs(), lease.Lifetime, action => window.Post(action));
            Cancel(ref tab.Aging);
            tab.Live.Value = feed;
            tab.Snapshot.Value = null;
            _ = ObserveLive(tab, feed);
        }
        catch (Exception e)
        {
            if (!Current()) return;
            tab.Tried.Value = DateTimeOffset.UtcNow;
            tab.Error.Value = e is InvalidOperationException
                ? DockText("Attempt changed or no longer running", "实例已变更或未运行") :
#if FOREHOLD_WEB
                    Words.EngineVerificationFailed;
#else
                    VerificationFailure;
#endif
        }
        finally
        {
            if (tab.Request == request)
            {
                tab.Busy.Value = false;
                tab.Request = null;
                UpdateTasks();
            }
        }
    }

    async Task ObserveLive(LogTab tab, LiveLogFeed feed)
    {
        await feed.Completion;
        if (!Attached(tab) || tab.Live.Value != feed) return;
        tab.Ended.Value = true;
        tab.Paused.Value = false;
        UpdateTasks();
    }

    Node LivePane(LogTab tab, LiveLogFeed feed)
    {
        Fuju.Effect.Start(() => feed.SetVisible(IsActiveWorkspace && Screen == Surface.Workspace && !LogsCollapsed && ActiveLog == tab));
        string Status()
        {
            _ = feed.Revision.Value;
            string status = feed.Stopped ? Words.Stopped : tab.Ended.Value ? DockText("Stream ended", "流已结束") :
                feed.Paused ? DockText("Paused · dropping lines", "已暂停 · 丢弃期间日志") : DockText("Live", "实时");
            for (int i = 0; i < (tab.Pod == null ? tab.Members.Length : 1); i++)
                if ((feed.Ended & (1 << i)) != 0)
                    status += $"  #{i + 1} " + ((feed.Failed & (1 << i)) != 0 ? DockText("Interrupted", "中断") : "EOF");
            return status;
        }
        string Retention()
        {
            _ = feed.Revision.Value;
            var count = feed.View.Count;
            var lost = feed.View.Evicted;
            var gap = feed.HadPause || feed.Failed != 0 ? DockText("Gaps · ", "有间断 · ") : "";
            return gap + DockText($"{lost} evicted · {count} retained · New output only · Check before sharing",
                $"已淘汰 {lost} 行 · 保留 {count} 行 · 仅新输出 · 分享前请核对");
        }
        return Column(
            Row(Icon(I.Circle20Filled).Width(8).Height(8)
                    .Color(() => tab.Ended.Value ? Muted : tab.Paused.Value ? ThemeColors.Caution : ThemeColors.Success),
                Text(Status).Grow().MaxLines(1).ToolTip(() => Text(Status)).FontWeight(600).LiveRegion().TestId("live-status"),
                Show(() => !tab.Ended.Value, () => Row(
                    CheckBox(DockText("Pause collection", "暂停采集"), () => tab.Paused.Value, value =>
                    {
                        feed.Pause(value);
                        tab.Paused.Value = feed.Paused;
                    }).TestId("live-pause"),
                    Button(DockText("Stop", "停止"), feed.Stop).TestId("live-stop")).AlignItems(Align.Center).Gap(10)))
                .AlignItems(Align.Center).Gap(8),
            Text(Retention).FontSize(12).MaxLines(1).Color(Muted).ToolTip(() => Text(Retention)).TestId("live-retention"),
            new TailViewer(this, feed.View, "dock-lines", 128, tab, feed).Grow())
            .Padding(12, 3).Gap(3).Grow().Visible(() => ActiveLog == tab);
    }
}
