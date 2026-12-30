using Forehold.Nodes;
using Member = Forehold.Projects.Instance;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    sealed partial class NativeDetails(NativeSession session, Observation row, Func<bool> live, Action close,
        Shell shell) : Component
    {
        [State] private partial bool Busy { get; set; }
        [State] private partial Read<Nodes.Detail>? Result { get; set; }

        bool CanInspect(Instance container) =>
#if FOREHOLD_WEB
            session.CanInspect(container) &&
#endif
            SafeText(container.Id) && !string.IsNullOrWhiteSpace(container.Id);

        async Task Inspect(Instance container)
        {
            if (!shell.IsActiveWorkspace || !IsMounted || Busy || !live() || !CanInspect(container)) return;
            var token = Unmounted;
            Busy = true;
            Result = null;
            try
            {
#if FOREHOLD_WEB
                var detail = await session.DetailAsync(container, token);
#else
                var detail = await Task.Run(() => session.DetailAsync(container.Id, token), token);
#endif
                if (token.IsCancellationRequested || !live()) return;
                session.Check();
                Result = detail;
            }
#if FOREHOLD_WEB
            catch (Exception e) when (session.Lease.Lifetime.IsCancellationRequested)
            {
                shell.NativeFailed(session, e);
            }
#endif
            catch (Exception)
            {
                if (!token.IsCancellationRequested && live()) Result = new(ReadState.Failed);
            }
            finally { if (!token.IsCancellationRequested) Busy = false; }
        }

        static Node Field(string label, string? text) => Column(Caption(label),
            Text(Display(text)).Wrap(TextWrapping.WrapAnywhere).SelectionArea()).Gap(3);

        Node Status() => Result is { State: ReadState.Available, Value: { } detail }
            ? Column(Field(Words.Status, NativeState(detail.State)),
                Field(LocalText("Exit code", "退出码"), detail.ExitCode?.ToString()),
                Field(Words.Reason, detail.Reason), Field(Words.Details, detail.Message)).Gap(10)
            : Text(() => Result == null ? "" : ReadText(Result.State)).Wrap().Color(ThemeColors.Critical);

        static LinearLayout MemberInfo(Member m) => Column(Field(Words.ContainerID, m.Id),
            Field(Words.Status, NativeState(m.Status)),
            Show(() => m.Health != null, () => Field(Words.Health, EngineHealth(m.Health!))),
            Show(() => m.Project != null || m.Service != null, () => Column(
                Field(Words.Project, m.Project), Field(Words.Service, m.Service),
                Field(LocalText("Replica", "副本"), m.Number),
                Field(LocalText("One-off", "一次性容器"), m.OneOff switch
                {
                    true => LocalText("Yes", "是"), false => LocalText("No", "否"), _ => null
                })).Gap(10))).Gap(10);

        // Collection details have their own virtual list. Even a single image may have many tags.
        static Node Related(int count, Func<int, string> value) => Column(
            List(() => Enumerable.Range(0, count), i => i,
                i => Text(value(i)).MaxLines(1).Height(30).ToolTip(value(i)).SelectionArea())
                .ItemExtent(30).Grow()).Height(190);

        LinearLayout Body() => row.Source switch
        {
            Nodes.Engine e => Column(Field(Words.Name, e.Name), Field(LocalText("Version", "版本"), e.Version), Field("API", e.ApiVersion)),
            Condition c => Column(Field(Words.Name, c.Type), Field(Words.Status, NativeState(row.State)),
                Field(Words.Reason, c.Reason), Field(Words.Details, c.Message)),
            Sandbox s => Column(Field(Words.Name, s.Name), Field(Words.Namespace, s.Namespace), Field("Pod UID", s.PodUid),
                Field("ID", s.Id), Field(Words.Status, NativeState(s.State))),
            Instance c => Column(Field(Words.Name, c.Name), Field(Words.ContainerID, c.Id),
                Field(Words.Status, NativeState(c.State)), Field(Words.Image, c.ImageRef),
                Field(LocalText("Pod sandbox ID", "Pod 沙箱 ID"), c.SandboxId),
                Row(Button(Words.CheckStatus, () => Inspect(c))
                        .Enabled(() => !Busy && CanInspect(c)).TestId("native-status"),
                    Show(() => Busy, () => ProgressRing().Width(16).Height(16).AccessibleName(Words.Loading)))
                    .AlignItems(Align.Center).Gap(8),
                Dynamic(Status)),
            NodeImage i => Column(Field(Words.ImageID, i.Id), Field(Words.Size, Inventory.Size(i.Bytes)),
                Related(i.Tags.Length + i.Digests.Length, n => n < i.Tags.Length ?
                    $"{Words.ImageTag} · {Display(i.Tags[n])}" : $"{Words.Digest} · {Display(i.Digests[n - i.Tags.Length])}")),
            Usage u => Column(Field(Words.ContainerID, u.Id),
                Field(LocalText("Cumulative CPU · core ns", "累计 CPU · 核纳秒"), u.CpuCoreNs?.ToString()),
                Field("CPU · Unix ns", u.CpuTimestampNs?.ToString()),
                Field(LocalText("Working set · bytes", "工作集 · 字节"), u.WorkingSetBytes?.ToString()),
                Field($"{Words.Memory} · Unix ns", u.MemoryTimestampNs?.ToString())),
            StoredContainer c => Column(Field(Words.ContainerID, c.Id), Field(Words.Image, c.Image),
                Field(NativeLabel(Sheet.Version), c.Runtime), Field(Words.Status, NativeState(row.State))),
            StoredImage i => Column(Field(Words.Name, i.Name), Field(Words.Digest, i.Digest)),
            TaskInfo t => Column(Field("ID", t.Id), Field(Words.ContainerID, t.ContainerId),
                Field("PID", t.Pid.ToString()), Field(Words.Status, NativeState(t.State))),
#if FOREHOLD_WEB
            string ns => Column(Field(Words.Namespace, ns), Text(LocalText(
                "This connection lists names only. Ask your administrator for access to a specific namespace.",
                "此连接仅列出名称。如需访问特定命名空间，请联系管理员。")).Wrap().Color(Muted)),
#else
            string ns => Column(Field(Words.Namespace, ns), Button(Words.SelectNamespace, () =>
            {
                if (!live() || shell.Saving || !ScopeValid(ns)) return;
                shell.Disconnect();
                shell.SuggestedScope = ns;
            }).Enabled(() => ScopeValid(ns)).TestId("native-select-scope")),
#endif
            Member m => MemberInfo(m),
            Member[] group => Column(Field(Words.Project, row.Name), Field(Words.Service, row.Subtitle),
                Text(Words.ComposeLabelsHint).Wrap(), Related(group.Length, i =>
                    $"{NativeState(group[i].Status)} · {Display(group[i].Id)}")),
            _ => Column()
        };

        protected override Node Build() => Column(Row(
                Column(Caption(Words.Details), Title(Display(row.Name)).ToolTip(Display(row.Name))).Grow(),
                ActionIcon(I.Dismiss20Regular, Words.CloseDetails, close).TestId("native-close-detail"))
                .Height(52).AlignItems(Align.Center).Gap(8).Padding(16, 0),
            HRule(), ScrollView(Body().Gap(12).Padding(14)).Grow()).Background(Side).Grow();
    }
}
