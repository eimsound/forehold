using Forehold.Connections;
using Fuju.Styling;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    WorkspaceHost? family;
    SynchronizationContext uiContext = null!;

    // Host close requests can arrive outside a Fuju callback, even on the UI thread.
    // Enter the mounted scope before reading any state so all cleanup awaits return there.
    static Task<bool> CloseOnUI(SynchronizationContext context, Func<Task<bool>> close)
    {
        if (SynchronizationContext.Current == context) return close();
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        context.Post(async _ =>
        {
            try { result.SetResult(await close()); }
            catch (Exception error) { result.SetException(error); }
        }, null);
        return result.Task;
    }

    WeakReference<Node>? remembered;
    Node? focusFallback, strip, openTab;
    int number;
    bool retired;

    // UI thread snapshot. Call ActivateWorkspace before dispatching any target-specific command.
    internal IReadOnlyList<Shell> LiveWorkspaces => family?.Live ?? (IsMounted && !retired ? [this] : []);
    internal bool IsActiveWorkspace => IsMounted && !retired && (family == null || family.Active == this);
    internal bool ActivateWorkspace(Shell target) => IsActiveWorkspace &&
        (family?.Activate(target) ?? target == this);

    bool BlocksTabChange => Saving || Dispatching || EngineSubmitting;
    static string Separate => Chinese ? "在独立工作区打开" : "Open separately";
    string TabLabel => Target is { } p ? $"{number}  {Name(p)}"
        : $"{number}  {Words.Workspace}";

    void RememberFocus()
    {
        bool Remember(Node? node)
        {
            for (var n = node; n != null; n = n.Parent)
            {
                if (n == strip || n == openTab) break;
                if (n != this) continue;
                remembered = new(node!);
                return true;
            }
            return false;
        }
        if (!Remember(window.FocusedNode)) Remember(WindowHost?.LastFocused);
        openTab = null;
    }

    void RestoreFocus() => window.Post(() =>
    {
        if (!IsActiveWorkspace) return;
        if (remembered?.TryGetTarget(out var node) == true && node.IsMounted && node.Focus()) return;
        focusFallback?.Focus();
    });

    internal sealed partial class WorkspaceHost(DesktopFiles files, Func<HttpMessageHandler>? fixture,
        Appearance? startup, string? language) : Component
    {
        const int Limit = 6;
        int serial;
        Scope owner = null!;
        SynchronizationContext context = null!;
        [State] internal partial Shell[] Tabs { get; set; } = [];
        [State] internal partial Shell Active { get; set; } = null!;
        [State] private partial bool Closing { get; set; }

        internal IReadOnlyList<Shell> Live => Tabs.Where(s => s.IsMounted && !s.retired).ToArray();
        internal bool CanChange => !Closing && !Active.BlocksTabChange && Active.connectionDialog == null;
        internal bool CanOpen => CanChange && Tabs.Length < Limit;

        // A menu, list row or outgoing tab can be disposed immediately after opening a sibling.
        // Construct in the host scope, never in the initiating event handler's scope.
        Shell Create(Profile? profile) => owner.Run(() => new Shell(files, fixture, startup, language)
        {
            family = this, number = ++serial, pages = Active.pages, Environments = Active.Environments,
            Options = Active.Options, Target = profile, Ready = true
        });

        protected override void OnMount()
        {
            Tabs = [Active = new Shell(files, fixture, startup, language) { family = this, number = ++serial }];
            base.OnMount();
        }

        protected override Node Build()
        {
            owner = Scope.CurrentScope!;
            context = SynchronizationContext.Current!;
            return Column(For(() => Tabs, s => s, s => s.Grow().Visible(() => s == Active).Enabled(() => s == Active)))
                .Grow().Enabled(() => !Closing && !Active.retired)
                .Shortcut(new(Key.PageUp, KeyModifiers.Control), () => Cycle(-1))
                .Shortcut(new(Key.PageDown, KeyModifiers.Control), () => Cycle(1));
        }

        void Cycle(int delta) => Activate(Tabs[(Array.IndexOf(Tabs, Active) + delta + Tabs.Length) % Tabs.Length]);

        internal bool Activate(Shell target)
        {
            if (!CanChange || Active.ActiveWrite is { IsDismissed: false } ||
                !Tabs.Contains(target) || !target.IsMounted || target.retired) return false;
            if (Active != target)
            {
                Active.RememberFocus();
                Active = target;
                target.RememberPage();
            }
            return true;
        }

        internal void Open(Shell source, Profile profile)
        {
            if (source != Active || !source.IsActiveWorkspace || !CanOpen || !source.Environments.Contains(profile)) return;
            var next = Create(profile);
            source.RememberFocus();
            Tabs = [.. Tabs, next];
            Active = next;
        }

        internal void Remove(Shell[] affected, Profile? fallback = null)
        {
            var others = Tabs.Except(affected).ToArray();
            if (others.Length == 0) others = [Create(fallback)];
            if (affected.Contains(Active))
                Active = others[Math.Min(Array.IndexOf(Tabs, Active), others.Length - 1)];
            Active.RememberPage();
            if (others.Length == 1) Active.strip = null;
            Tabs = others;
        }

        internal Task<bool> CloseAsync(Shell? target = null) =>
            CloseOnUI(context, () => CloseCore(target));

        async Task<bool> CloseCore(Shell? target)
        {
            if (!IsMounted || Closing || Tabs.Any(s => s.BlocksTabChange || s.retired) ||
                target != null && !Tabs.Contains(target)) return false;
            var affected = target == null ? Tabs : [target];
            Closing = true;
            try
            {
                if (!await ApproveStop(affected) || !IsMounted) return false;
                if (affected.Any(s => s.BlocksTabChange)) return false;
                var results = await Task.WhenAll(affected.Select(s => s.RetireWorkspaceAsync()));
                if (!IsMounted) return false;
                bool clean = results.All(ok => ok);
                if (target == null && clean) return true;
                Remove(affected);
                if (!clean) Active.Notice = Words.CleanupIncomplete;
                return target != null;
            }
            finally { Closing = false; }
        }
    }

    static async Task<bool> ApproveStop(Shell[] affected)
    {
        var forwards = affected.SelectMany(s => s.Forwards.Select(h => (Owner: s, Handle: h))).ToArray();
        if (forwards.Length == 0) return true;
        var answer = await Dialog.Show(new ContentDialog
        {
            Title = Chinese ? "停止端口转发？" : "Stop port forwarding?",
            Content = () => List(() => forwards, entry => entry.Handle, entry =>
            {
                var h = entry.Handle;
                return Column(Title(entry.Owner.TabLabel),
                    Caption($"{h.Address}:{h.LocalPort} → {h.Target.Pod.Namespace}/{h.Target.Pod.Name}:{h.Target.Remote}"))
                    .Height(48).Gap(3);
            }).ItemExtent(48).Height(Math.Min(5, forwards.Length) * 48).Width(400),
            PrimaryButtonText = Chinese ? "停止并继续" : "Stop and continue",
            CloseButtonText = Words.Cancel
        });
        if (answer != ContentDialogResult.Primary ||
            !affected.SelectMany(s => s.Forwards.Select(h => (s, h))).SequenceEqual(forwards)) return false;
        foreach (var (owner, handle) in forwards)
            await owner.Stop(handle);
        var running = affected.FirstOrDefault(s => s.Forwards.Length != 0);
        if (running == null) return true;
        if (running.family is { } family)
            family.Active.Notice = $"{running.TabLabel} · {Words.StopUnverified}";
        return false;
    }

    async Task<bool> RetireWorkspaceAsync()
    {
        if (retired) return true;
        retired = true;
        EndConnection();
        Disconnect();
        bool clean = true;
        try { await Task.WhenAll(retiring.ToArray()); }
        catch { clean = false; }
#if FOREHOLD_WEB
        try { await CloseServerWorkspace(); }
        catch { clean = false; }
#endif
        if (!clean) Notice = Words.CleanupIncomplete;
        return clean;
    }

    // A lease pins connection identity. Only use current metadata from that same connection.
    Profile LiveProfile(SessionLease lease) =>
        Target is { } target && SameConnection(target, lease.Profile) ? target :
        Environments.FirstOrDefault(p => SameConnection(p, lease.Profile)) ?? lease.Profile;

    string ConnectionLabel(SessionLease lease) => Name(LiveProfile(lease));

    // Block edits that could silently retire a live listener. Stop it in its owning tab first.
    internal static bool SameConnection(Profile? current, Profile? next) =>
        current != null && next != null && current.Id == next.Id && current.LocalPath == next.LocalPath &&
        current.Context == next.Context && current.Target == next.Target;

    bool CanChangeProfiles(Profile? previous, Action<string>? report = null, Profile? next = null)
    {
        if (!IsActiveWorkspace) return false;
        if (SameConnection(previous, next)) return true;
        foreach (var shell in LiveWorkspaces)
        {
            bool affected = previous == null ? shell == this : shell.Target?.Id == previous.Id;
            if (!affected && shell != this) continue;
            string problem;
            if (affected && shell.Forwards.Length != 0)
                problem = Chinese ? $"请先停止工作区 {shell.number} 中的端口转发。"
                    : $"Stop port forwarding in workspace {shell.number} first.";
            else if (shell.Dispatching || shell.EngineSubmitting)
                problem = Chinese ? $"请等待工作区 {shell.number} 中的提交完成。"
                    : $"Wait for the submission in workspace {shell.number} to finish.";
            else continue;
            if (report == null) Notice = problem;
            else report(problem);
            return false;
        }
        return true;
    }

    async Task PublishProfiles(Profile[] profiles, Profile? previous, Profile? next)
    {
        if (!IsActiveWorkspace) return;
        var live = LiveWorkspaces;
        bool Changed(Profile? p) => p != null && !profiles.Any(candidate => SameConnection(p, candidate));
        if (previous != null && (Changed(previous) || previous.PreferredNamespace != next?.PreferredNamespace)
            && pages.Pages.Remove(previous.Id)) SavePages();
        var affected = live.Where(s => Changed(s.Target)).ToArray();
        foreach (var shell in live)
        {
            shell.Environments = profiles;
            if (profiles.FirstOrDefault(p => SameConnection(shell.Target, p)) is { } updated)
                shell.Target = updated;
            if (shell == this || Changed(shell.editing)) shell.EndConnection(animate: shell == this);
        }
        Screen = Surface.Workspace;
        var fallback = next ?? profiles.FirstOrDefault();
        // The original single-workspace flow reuses its Shell and replaces the lease.
        if (family != null && live.Count > 1 && affected.Length > 0)
        {
            // Keep the save guard mounted until every old channel has drained.
            var results = await Task.WhenAll(affected.Select(s => s.RetireWorkspaceAsync()));
            if (!IsMounted) return;
            family.Remove(affected, fallback);
            if (results.Contains(false)) family.Active.Notice = Words.CleanupIncomplete;
        }
        if (!retired && (previous == null || Changed(Target) || Target == null))
        {
            Disconnect();
            Target = fallback;
            OpenRequested = true;
        }
        else if (!retired && next == Target && !Connected && !Connecting) OpenRequested = true;
    }

    void OpenSeparately(Profile profile) => family?.Open(this, profile);

    // TabView owns the strip. Keep the actual workspaces and dock panes in
    // their keyed For hosts since TabView disposes its content on selection.
    const float TabStripHeight = TabViewNode.StripTop + TabViewNode.TabHeight;

    static T[] MoveTab<T>(T[] tabs, T tab, int index)
    {
        var order = tabs.ToList();
        if ((uint)index >= order.Count || !order.Remove(tab)) return tabs;
        order.Insert(index, tab);
        return [.. order];
    }

    static void ConfigureTab(Node header, string id, Func<Node> hint) =>
        header.TestId(id).ToolTip(hint).Transition(StyleProperties.Background, FluentMotion.ButtonBackground);

    Node WorkspaceTabs() => Show(() => family != null && family.Tabs.Length > 1, () =>
    {
        var host = family!;
        return strip = TabView(() => host.Tabs, s => s,
                s => TabViewItem(Slot(() => s.TabLabel), static () => Row(),
                    () => { if (IsActiveWorkspace && host.CanChange) _ = host.CloseAsync(s); },
                    Slot(() => Icon(I.Circle20Filled).Width(8).Height(8)
                        .Color(() => s.Connected ? ThemeColors.Success : Muted))),
                () => host.Active, s => ActivateWorkspace(s),
                move: (s, index) =>
                {
                    if (IsActiveWorkspace && host.CanChange) host.Tabs = MoveTab(host.Tabs, s, index);
                })
            .ItemContainer((s, header) => ConfigureTab(header, $"workspace-{s.number}",
                () => Text(() => s.Target is { } p ? $"{Name(p)} · {Description(p)}" : Words.Workspace)))
            .Height(TabStripHeight).Background(Bar).TestId("workspace-tabs")
            .Enabled(() => host.CanChange);
    });
}
