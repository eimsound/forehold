using Forehold.Connections;
using Forehold.Hosting;
using Forehold.Runtime;
using Fuju.Platform;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    static readonly ColorToken Paper = ColorToken.Define(Color.Hex(0xffffff), Color.Hex(0x1f1f1f), HighContrastRole.Window);
    static readonly ColorToken Side = ColorToken.Define(Color.Hex(0xfafafa), Color.Hex(0x292929), HighContrastRole.Window);
    static readonly ColorToken Bar = ColorToken.Define(Color.Hex(0xf5f5f5), Color.Hex(0x141414), HighContrastRole.Window);
    static readonly ColorToken Tint = ColorToken.Define(Color.Hex(0xebf3fc), Color.Hex(0x0a2e4a), HighContrastRole.Highlight);
    static readonly ColorToken Blue = ThemeColors.Accent;
    static readonly ColorToken Muted = ThemeColors.ForegroundSecondary;
    static readonly ColorToken Line = ThemeColors.Divider;
    static readonly ColorToken ClearFill = ColorToken.Define(Color.Transparent, Color.Transparent);
    static Node HRule() => Row().Height(1).Background(Line).AlignSelf(Align.Stretch);
    static Node VRule() => Column().Width(1).Background(Line).AlignSelf(Align.Stretch);
    static Node Glyph(VectorPath path, float size = 18) => Icon(path).Width(size).Height(size);
#if FOREHOLD_WEB
    static Node Logo(float size) => Image(MainApp.Brand).Width(size).Height(size);
#else
    static readonly string LogoPath = OperatingSystem.IsMacOS() && AppContext.BaseDirectory.EndsWith("/Contents/MacOS/", StringComparison.Ordinal)
        ? "../Resources/Assets/forehold.png" : "Assets/forehold.png";
    static Node Logo(float size) => Image(LogoPath).Width(size).Height(size);
#endif
    static Node Caption(string text) => Text(text).FontSize(12).Color(Muted).MaxLines(1);
    static Node Title(string text) => Text(text).FontSize(14).FontWeight(600).MaxLines(1);
    static Node Pill(string text) => Text(text).FontSize(12).FontWeight(600).Color(Blue)
        .Padding(7, 2).Background(Tint).CornerRadius(4);
    static Node Hit(Node content, Action onClick) => content.Clickable(onClick)
        .Hover(s => s.Background(ThemeColors.HoverFill)).Pressed(s => s.Background(Tint)).FocusVisible(s => s.FocusVisual());
    static Node ActionIcon(VectorPath path, string label, Action onClick) =>
        SubtleIconButton(path, label, onClick).Width(29).Height(29);
    static Node Center(params Node[] content) => Column(content).Gap(12)
        .AlignItems(Align.Center).Justify(Justify.Center).Grow().AlignSelf(Align.Stretch).Padding(24);

    AppWindow window = null!;
    [State] internal partial string CommandQuery { get; set; } = "";

    protected override Node Build()
    {
        window = AppWindow.Current;
        tasks.ActiveChanged += ActivitiesChanged;
        uiContext = SynchronizationContext.Current!;
        Effect.Start(TrackCollection);
        if (family != null) Effect.Start(() => { if (family.Active == this) RestoreFocus(); });
        if (!Reactive.Untracked(() => Ready)) _ = Initialize();
        return Dynamic(() =>
        {
            _ = Presentation;
            return Layout();
        }).Grow();
    }

    Node Layout()
    {
        return Column(TitleBar(), HRule(), WorkspaceTabs(),
            Show(() => Notice.Length > 0, () => Row(Text(() => Notice).Wrap().Grow(),
                Show(() => !Ready, () => Button(Words.Retry, Initialize),
                    () => ActionIcon(I.Dismiss20Regular, Words.Dismiss, () => Notice = "")))
                .Padding(12, 5).Background(Tint).AlignItems(Align.Center)),
            Show(() => Ready, () => Row(Rail(), VRule(),
                Dynamic(() => Screen switch
                {
                    Surface.Settings => Settings(),
                    Surface.Commands => Commands(),
                    _ => Workspace()
                })).Grow().Enabled(() => !Saving), () => Center(Text(Words.LoadingLocalConnections))),
            Show(() => Browser != null, LogDock), HRule(), Status())
            .OnKeyDown(LogKey)
            .OnKeyDown(FilterKey)
            .Provide(UiLocale.Key, UiText.Locale)
            .Theme(t => t.Variant == ThemeVariant.HighContrast ? t :
                t.With(b => b.Set(Tint, t.Get(ThemeColors.Accent).WithAlpha(t.IsDark ? .18f : .09f))))
            .Background(Paper).FontSize(13).Font(() => Options.Interface)
            .Shortcut(new(',', KeyModifiers.Primary), () => { if (IsActiveWorkspace && Ready && !Saving) Screen = Surface.Settings; })
            .Shortcut(new('k', KeyModifiers.Primary), OpenCommands)
            .Shortcut(new(Key.ArrowLeft, KeyModifiers.Alt), () => Travel(-1))
            .Shortcut(new(Key.ArrowRight, KeyModifiers.Alt), () => Travel(1))
            .Shortcut(new(Key.Escape), () =>
            {
                if (!IsActiveWorkspace || Saving) return;
                if (Screen != Surface.Workspace) Screen = Surface.Workspace;
                else if (ClusterBack()) return;
                else if (Selected != null) CloseDetail();
                else Dock = false;
            });
    }

    void OpenCommands()
    {
        if (!IsActiveWorkspace || !Ready || Saving) return;
        CommandQuery = "";
        Screen = Surface.Commands;
    }

    internal const float TitleBarHeight = 40;

    Node TitleBar()
    {
#if !FOREHOLD_WEB
        Node Frame(VectorPath path, FrameHit hit, string label) =>
            Row(Glyph(path, 14)).AlignItems(Align.Center).Justify(Justify.Center)
                .Width(OperatingSystem.IsWindows() ? 46 : 24).Height(OperatingSystem.IsWindows() ? TitleBarHeight : 24)
                .Background(OperatingSystem.IsWindows() ? ClearFill : ThemeColors.HoverFill)
                .CornerRadius(OperatingSystem.IsWindows() ? 0 : 12)
                .WindowButton(hit).AccessibleName(label).Hover(s => s.Background(
                    hit == FrameHit.CloseButton ? ThemeColors.Critical : Line));
#endif
        return Row(
            Row(Show(() => !window.SystemDrawsWindowButtons, () => Row(Logo(21), Title("Forehold")).Gap(9)
                    .AlignItems(Align.Center).Padding(start: 16)),
                Spacer(),
                ActionIcon(I.ArrowLeft20Regular, Words.Back, () => Travel(-1)).TestId("back")
                    .Enabled(() => !Saving && (KBack || Selected != null || Position > 0 || Screen != Surface.Workspace)),
                ActionIcon(I.ArrowRight20Regular, Words.Forward, () => Travel(1)).TestId("forward")
                    .Enabled(() => !Saving && (KForward != null || ForwardRow != null || Position < Last) && Screen == Surface.Workspace))
                .Padding(() => new Insets(window.TitleBarInsets.Start, 0, 0, 0)).AlignItems(Align.Center).Grow(),
            Show(() => family != null && family.Active == this && Target != null, () =>
                openTab = ActionIcon(I.Add20Regular, Separate, () => { if (Target is { } p) OpenSeparately(p); })
                    .Enabled(() => family!.CanOpen).TestId("workspace-open")),
            focusFallback = Hit(Row(Glyph(I.Search20Regular, 16), Text(Words.SearchResourcesAndCommands).MaxLines(1).Grow(),
                    Text(OperatingSystem.IsMacOS() ? "⌘ K" : "Ctrl K").FontSize(11).Border(1, Line).Padding(4, 1).CornerRadius(3))
                    .Gap(8).Padding(10, 0).Height(28).Width(() => Math.Min(520, window.Size.Width * .44f))
                    .AlignItems(Align.Center).Foreground(Muted).Background(Paper).Border(1, Line).CornerRadius(6),
                OpenCommands).TestId("commands").Enabled(() => Ready && !Saving),
#if FOREHOLD_WEB
            Row(Spacer(), SubtleButton(MainApp.Web.SignOut, SignOut).TestId("logout"))
                .Padding(end: 12).Grow().AlignItems(Align.Center))
            .AlignItems(Align.Center).Gap(8).Height(40).Background(Bar);
#else
            Row(Spacer(), Show(() => !window.SystemDrawsWindowButtons, () => Row(
                Frame(I.Subtract20Regular, FrameHit.MinimizeButton, Words.Minimize),
                Frame(I.Square20Regular, FrameHit.MaximizeButton, Words.Maximize),
                Frame(I.Dismiss20Regular, FrameHit.CloseButton, Words.Close))
                .Gap(OperatingSystem.IsWindows() ? 0 : 8).Padding(end: OperatingSystem.IsWindows() ? 0 : 12)))
                .Grow().AlignItems(Align.Center))
            .AlignItems(Align.Center).Gap(8).Height(TitleBarHeight).WindowDrag().Background(Bar);
#endif
    }

    bool Connected => Engine != null || Browser != null || NativeConnected;

    static IEnumerable<object> RailItems(Profile[] profiles)
    {
        var groups = profiles.GroupBy(ProfileGroup).OrderBy(g => g.Key).ToArray();
        foreach (var group in groups)
        {
#if FOREHOLD_WEB
            if (groups.Length > 1 || group.Key == 2) yield return group.Key switch
            {
                0 => Words.K8s, 1 => MainApp.Web.Engines, _ => LocalText("Nodes", "诊断")
            };
#else
            if (groups.Length > 1 || group.Key == 2) yield return GroupTitle(group.Key);
#endif
            foreach (var item in group) yield return item;
        }
    }

    int IssueCount => !Options.ShowIssues ? 0 : Browser != null ? Snapshot?.Value?.Issues ?? 0
        : Engine == null ? 0 : (Data?.Totals ?? Data?.Source?.Totals ?? containers?.Totals)?.Issues ?? 0;

    Node Rail()
    {
        Node Entry(Profile profile)
        {
            bool Selected() => Target == profile;
            var avatar = profile.Target is KubeconfigTarget ? ClusterAvatar(profile, 34, Selected)
                : Row(Glyph(IsNative(profile) ? I.Server20Regular : ApiName(profile) == "Docker"
                    ? I.BoxMultiple20Regular : I.CubeMultiple20Regular, 22))
                    .Width(34).Height(34).CornerRadius(9).Justify(Justify.Center).AlignItems(Align.Center)
                    .Background(() => Selected() ? Blue : ClearFill)
                    .Foreground(() => Selected() ? ThemeColors.OnAccent : Muted);
            return Hit(Stack(
                    avatar.AlignSelf(Align.Center, Align.Center),
                    Show(() => Selected() && Connected, () => Absolute(
                        Show(() => IssueCount > 0,
                            () => Text(() => IssueCount > 99 ? "99+" : IssueCount.ToString()).FontSize(10)
                                .Background(ThemeColors.Critical).Color(Color.White).FontWeight(600)
                                .Padding(4, 1).CornerRadius(8).Border(1, Bar).End(3).Top(1).TestId("issues"),
                            () => Row().Width(11).Height(11).CornerRadius(6).Background(ThemeColors.Success)
                                .Border(2, Bar).End(7).Bottom(4).TestId("connected-dot")))
                        .AlignSelf(Align.Stretch, Align.Stretch)))
                    .Height(46).CornerRadius(7),
                () => Choose(profile)).ToolTip($"{Name(profile)} · {Description(profile)}")
                .ContextMenu(MenuFlyoutItem(Separate, () => OpenSeparately(profile), I.Add20Regular,
                        isEnabled: () => family?.CanOpen == true && IsActiveWorkspace),
                    MenuFlyoutItem(Words.ManageConnection, () => ManageProfile(profile), I.Edit20Regular),
                    MenuFlyoutItem(Words.RemoveConnection, () => ManageProfile(profile, true), I.Delete20Regular))
                .AccessibleName(Name(profile)).TestId($"profile-{profile.Id}");
        }
        return Column(
            Show(() => window.SystemDrawsWindowButtons, () => Logo(26).AlignSelf(Align.Center)),
            List(() => RailItems(Environments),
                p => p is Profile { Target: KubeconfigTarget } k ? (k, files.AvatarFor(k.Id)) : p,
                p => p is Profile item ? Entry(item) : Row(Caption((string)p)).Height(46).AlignItems(Align.Center).Justify(Justify.Center)).ItemExtent(46).Grow().TestId("rail"),
            ActionIcon(I.Add20Regular, Words.AddConnection, () => Edit(null)).AlignSelf(Align.Center).TestId("add"),
            HRule(),
            ActionIcon(I.Settings20Regular, Words.Settings, () => Screen = Screen == Surface.Settings ? Surface.Workspace : Surface.Settings)
                .AlignSelf(Align.Center).TestId("settings"))
            .Width(55).Padding(0, 9).Gap(9).Background(Bar);
    }

    static (string Title, VectorPath Icon) Label(Section section) => section switch
    {
        Section.Overview => (Words.Overview, I.Home20Regular),
        Section.Containers => (Words.Containers, I.Box20Regular),
        Section.Projects => (Words.Projects, I.Folder20Regular),
        Section.Images => (Words.Images, I.ImageMultiple20Regular),
        Section.Networks => (Words.Networks, I.VirtualNetwork20Regular),
        Section.Volumes => (Words.Volumes, I.HardDrive20Regular),
        _ => (Words.Pods, I.CubeMultiple20Regular)
    };

    Node Nav(Section section)
    {
        var (text, icon) = Label(section);
        return Hit(Row(Row().Width(3).Height(20).CornerRadius(2).Background(() => Area == section ? Blue : ClearFill),
                Glyph(icon), Text(text).Grow(), Text(() => Area == section && section != Section.Overview ? Data?.Rows.Length.ToString() ?? "" : "")
                    .FontSize(12).Color(Muted))
            .Height(34).Gap(9).AlignItems(Align.Center).Padding(end: 12)
            .Background(() => Area == section ? ThemeColors.HoverFill : ClearFill)
            .CornerRadius(5), () => Navigate(section)).TestId($"nav-{section}");
    }

    Node Sidebar(Profile p)
    {
        var kind = ApiName(p);
#if !FOREHOLD_WEB
        string EngineCaption()
        {
            var target = EngineTarget(p);
            if (!SupportsTransport(target)) return $"{kind} · {Words.Unsupported}";
            if (Engine is { } reader && !VerifiedReader(reader)) return $"{kind} · {Words.ReadOnly}";
            return $"{kind} · {TransportName(target)}";
        }
#endif
        return Column(
            Row(Glyph(I.Server20Regular), Title(Name(p)).Grow(), Show(() => p.Production, () => Pill(Words.Prod)),
                ActionIcon(I.MoreHorizontal20Regular, Words.ManageConnection, () => Edit(p)).TestId("manage"))
                .Height(44).Padding(12, 0).Gap(7).AlignItems(Align.Center),
            HRule(),
#if FOREHOLD_WEB
            Column(Caption(kind).Padding(10, 6),
#else
            Column(Text(EngineCaption).FontSize(12).Color(Muted).MaxLines(1).Padding(10, 6).TestId("engine-caption"),
#endif
                Nav(Section.Overview), Nav(Section.Containers), Nav(Section.Projects),
                Show(() => Engine?.Kind == EngineKind.Podman, () => Nav(Section.Pods)),
                HRule(), Nav(Section.Images), Nav(Section.Volumes), Nav(Section.Networks))
                .Padding(6).Gap(3).Enabled(() => Engine != null),
            Spacer())
            .Width(() => window.Size.Width < 1000 ? 174 : 223).Background(Side);
    }

    Node Workspace()
    {
        // Keep the selected project and any open reference dialog mounted across metadata edits.
        if (Engine is { } engine)
            return Row(Show(() => Options.Navigation, () => Row(Dynamic(() => Sidebar(LiveProfile(engine.Lease))), VRule())),
                Column(Dynamic(Resources), Show(() => Dock, ActivityDock), LogDock()).Grow()).Grow();
        if (Target is not { } profile)
            return Center(Logo(78), Text(Words.WelcomeToForehold).FontSize(23).FontWeight(600),
#if FOREHOLD_WEB
                Text(MainApp.Web.CatalogHint).Wrap().Color(Muted),
                AccentButton(Words.AddConnection, () => Edit(null)).TestId("welcome-add"),
                Button(Words.ImportKubeconfig, OpenImport).TestId("welcome-import"),
#else
                Text(ConnectionText("Import Kubernetes or add an engine or node.", "导入 Kubernetes 集群，或添加引擎和节点。")).Color(Muted),
                Row(AccentButton(Words.AddConnection, () => Edit(null)).TestId("welcome-add"),
                    Button(Words.ImportKubeconfig, OpenImport).TestId("welcome-import")).Gap(8),
#endif
                Caption(Words.ConnectHint));
        if (profile.Target is KubeconfigTarget) return ClusterPanel(profile);
        if (IsNative(profile)) return NativeWorkspace(profile);
        return Row(Show(() => Options.Navigation, () => Row(Sidebar(profile), VRule())),
#if !FOREHOLD_WEB
                ReviewedEngine(profile) ? Dynamic(() => EngineApproval(profile)).Grow() :
#endif
                Center(Logo(58), Text(Name(profile)).FontSize(22).FontWeight(600).MaxLines(2),
                    Text($"{ApiName(profile)}  ·  {Destination(profile)}").Wrap().MaxLines(6).SelectionArea(),
                    Show(() => profile.Production, () => Pill(Words.Production)),
#if FOREHOLD_WEB
                    Text(MainApp.Web.Trust).Wrap().Color(Muted),
#else
                    Text(Words.SocketTrust).Wrap().Color(Muted),
#endif
                    Show(() => Error.Length > 0, () => Text(() => Error).Wrap().Color(ThemeColors.Critical)),
                    Show(() => Connecting, () => Button(Words.CancelConnection, DisconnectActive).TestId("cancel-open"),
                        () => Row(AccentButton(Words.Connect, Connect).TestId("connect"),
                            Button(Words.EditConnection, () => Edit(profile))).Gap(8)))).Grow();
    }

    string StatusLabel()
    {
        if (Target is not { } p) return Words.Workspace;
        string type = ApiName(p);
        if (Connecting || NativeBusy) return $"{type} · {Words.Connecting}";
        if (!Connected) return $"{type} · {Words.NotConnected}";
        if (Browser != null && ScopeName != "") return $"{type} · {ScopeName}";
        return !Options.Navigation && Name(p) != type ? $"{type} · {Name(p)}" : type;
    }

    void ShowSessionDetails()
    {
        if (!IsActiveWorkspace || Target is not { } p) return;
        Node Details() => ScrollView(Column(
            TrustLine(Words.ConnectionName, Name(p)),
            TrustLine("API", Engine == null ? ApiName(p) : $"{Engine.Kind} {Engine.ApiVersion}"),
#if !FOREHOLD_WEB
            Engine is { } reader ? TrustLine(Words.Source, EngineHost(reader.Lease)) :
#endif
            TrustLine(p.Target is KubeconfigTarget ? "kubeconfig" : Words.Source, Destination(p)),
            Show(() => p.Target is KubeconfigTarget, () => TrustLine(Words.Context, p.Context!)),
            Dynamic(() => Review is { } review ? ClusterIdentity(review) : Spacer()),
            Show(() => Connected, () => TrustLine(Words.Session,
#if FOREHOLD_WEB
                Engine?.CanWrite == true ? MainApp.Web.ServerAccess :
#endif
                ActivityLease?.Generation.ToString() ?? Words.Unknown)))
            .Gap(12).Padding(start: 24, end: 24, bottom: 22));
        ShowConnection(new(ConnectionStep.Details, Words.ConnectionDetails, Details, 584,
            p.Target is KubeconfigTarget && Review != null ? 504 : 304));
    }

    Node Status() => Row(
        Show(() => !Options.Navigation && Target != null, () =>
            ActionIcon(I.PanelLeft20Regular, Words.ResourceNavigation, () => _ = Apply(Options with { Navigation = true }))
                .Height(24).TestId("restore-sidebar")),
        Hit(Row(Show(() => Target != null, () => Icon(I.Circle20Filled).Width(8).Height(8)
                    .Color(() => Connected ? ThemeColors.Success : Muted)),
                Text(StatusLabel).MaxLines(1).MaxWidth(() => window.Size.Width * .42f).TestId("target"),
                Show(() => Target != null, () => Glyph(I.ChevronUp20Regular, 12)))
            .AlignItems(Align.Center).Gap(7).Padding(6, 3).CornerRadius(4), ShowSessionDetails)
            .Enabled(() => Target != null).AccessibleName(Words.ConnectionDetails).ToolTip(Words.ConnectionDetails)
            .TestId("session-details"),
        Spacer(),
        Show(() => LogTabs.Length > 0, () =>
            Hit(Row(Glyph(I.PanelBottom20Regular, 15), Text(() => $"{Words.Logs} ({LogTabs.Length})"))
                .AlignItems(Align.Center).Gap(5).Padding(5, 3), ToggleLogs).TestId("logs-toggle")),
        Show(() => Connected || NativeLease != null, () =>
            Hit(Row(Glyph(I.TaskListSquareLtr20Regular, 15),
                    Text(() => Activities.Length == 0 ? Words.Tasks : $"{Words.Tasks} ({Activities.Length})"))
                .AlignItems(Align.Center).Gap(5).Padding(5, 3).CornerRadius(4), () =>
                {
                    if (!IsActiveWorkspace) return;
                    Dock = !Dock;
                    if (Dock) LogsCollapsed = true;
                    Screen = Surface.Workspace;
                    UpdateTasks();
                }).TestId("dock")),
        Show(() => family != null && family.Tabs.Length == 1 && Target != null, () =>
            ActionIcon(I.Dismiss20Regular, CloseTab, () => _ = family!.CloseAsync(this))
                .Height(24).Enabled(() => family!.CanChange).TestId($"workspace-close-{number}")))
        .AlignItems(Align.Center).Padding(8, 0).Gap(8).Height(28).Background(Bar).Foreground(Muted).FontSize(12);

    Node ActivityDock() => Column(HRule(),
        Row(Glyph(I.TaskListSquareLtr20Regular), Title(Words.Tasks), Spacer(),
            ActionIcon(I.Dismiss20Regular, Words.Collapse, () => Dock = false)).Padding(10, 2).Gap(7).AlignItems(Align.Center),
        HRule(), Show(() => Activities.Length == 0,
            () => Center(Caption(Words.NoActiveTasks).LiveRegion().TestId("tasks-empty")),
            () => List(() => Activities, task => task, task => Row(
                Text(task.Target).MaxLines(1).Grow(),
                Caption(task.State == Outcome.Running ? Words.InProgress : Words.Canceling),
                Show(() => task.State == Outcome.Running, () => SubtleButton(Words.Cancel, () =>
                {
                    if (IsActiveWorkspace && ActivityLease is { } lease && lease.Generation == task.Generation &&
                        lease.ProfileId == task.ProfileId) tasks.Cancel(task.Id);
                    UpdateTasks();
                }).TestId($"cancel-task-{task.Id}")))
                .Height(32).Padding(14, 0).Gap(12).AlignItems(Align.Center)).ItemExtent(32).Grow()))
        .Height(() => Math.Min(220, window.Size.Height * .26f)).Background(Side).TestId("activity-dock");
}
