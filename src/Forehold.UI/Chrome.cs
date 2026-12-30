using Fuju.Animation;
using Forehold.Connections;
using Forehold.Hosting;
using Forehold.Runtime;
using Fuju.Platform;
using Fuju.Styling;
using Fuju.Accessibility;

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
    static Node HRule() => Separator();
    static Node VRule() => Separator(Orientation.Vertical);
    static Node PageEntrance(Node page) =>
        page.Enter(static style => style.Translate(0, 6).Opacity(0), FluentMotion.ControlFast);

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
        Effect.Start(OpenSelection);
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
            Show(() => Notice.Length > 0, () => Dynamic(() => Ready
                ? InfoBar(InfoBarSeverity.Informational, null, Slot(() => Notice), closed: () => Notice = "")
                : InfoBar(InfoBarSeverity.Error, null, Slot(() => Notice), action: Button(Words.Retry, Initialize)))),
            Show(() => Ready, () => ConnectionNavigation(() => Screen switch
                {
                    Surface.Settings => Settings(),
                    Surface.Commands => Commands(),
                    _ => Workspace()
                }).Visible(() => !DockMaximized).Enabled(() => !Saving),
                () => Center(ProgressRing(), Text(Words.LoadingLocalConnections))),
            // Commands, settings and navigation can replace the page. Its dock
            // belongs to the connection and keeps log selection and scroll state.
            Show(() => Browser != null || Engine != null, () => LogDock().Enabled(() => !Saving)), HRule(), Status())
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
                else if (DockMaximized) LogsMaximized = false;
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

    internal const float TitleBarHeight = TitleBarStyles.ExtendedHeight;

    Node TitleBar()
    {
        var history = Row(
            ActionIcon(I.ArrowRight20Regular, Words.Forward, () => Travel(1)).TestId("forward")
                .Enabled(() => !Saving && !DockMaximized && Screen == Surface.Workspace &&
                    (KForward != null || ForwardRow != null || Position < Last)),
            Show(() => family != null && family.Active == this && Target != null, () =>
                openTab = ActionIcon(I.Add20Regular, Separate, () => { if (Target is { } p) OpenSeparately(p); })
                    .Enabled(() => family!.CanOpen).TestId("workspace-open"))).Gap(4);
        focusFallback = Button(Slot(() => Row(Glyph(I.Search20Regular, 16),
                    Text(Words.SearchResourcesAndCommands).MaxLines(1).Grow(),
                    Text(OperatingSystem.IsMacOS() ? "⌘ K" : "Ctrl K").FontSize(11).Border(1, Line).Padding(4, 1).CornerRadius(3))
                .Gap(8).AlignItems(Align.Center).AlignSelf(Align.Stretch, Align.Center).Foreground(Muted),
                Words.SearchResourcesAndCommands), OpenCommands)
            .MaxWidth(520).TestId("commands").Enabled(() => Ready && !Saving);
        var bar = FluentUI.TitleBar("Forehold", icon: Logo(16), leftHeader: history, content: focusFallback,
#if FOREHOLD_WEB
            rightHeader: SubtleButton(MainApp.Web.SignOut, SignOut).TestId("logout"),
#endif
            onBack: () => Travel(-1),
            isBackEnabled: () => !Saving && (DockMaximized || KBack || Selected != null || Position > 0 || Screen != Surface.Workspace))
            .ContentAlignment(Align.Stretch).Background(Bar);
        bar.BackButton!.TestId("back");
#if FOREHOLD_WEB
        bar.CaptionButtons.Visible(false);
#endif
        return bar.TestId("title-bar");
    }

    bool Connected => Engine != null || Browser != null || NativeConnected;

    sealed record RailEntry(string Key, Profile? Profile = null, Avatar? Avatar = null);

    IEnumerable<RailEntry> RailItems()
    {
        var groups = Environments.GroupBy(ProfileGroup).OrderBy(g => g.Key).ToArray();
        foreach (var group in groups)
        {
            if (groups.Length > 1 || group.Key == 2)
#if FOREHOLD_WEB
                yield return new(group.Key switch
                {
                    0 => Words.K8s, 1 => MainApp.Web.Engines, _ => LocalText("Nodes", "诊断")
                });
#else
                yield return new(GroupTitle(group.Key));
#endif
            foreach (var item in group)
                yield return new(item.Id.ToString(), item, item.Target is KubeconfigTarget ? files.AvatarFor(item.Id) : null);
        }
    }

    int IssueCount => !Options.ShowIssues ? 0 : Browser != null ? Snapshot?.Value?.Issues ?? 0
        : Engine == null ? 0 : (Data?.Totals ?? Data?.Source?.Totals ?? containers?.Totals)?.Issues ?? 0;

    Node ConnectionBadge(Profile profile, Avatar? picture)
    {
        bool Selected() => Target?.Id == profile.Id;
        var avatar = picture != null ? AvatarView(Name(profile), picture, 32, Selected)
            : Row(Glyph(IsNative(profile) ? I.Server20Regular : ApiName(profile) == "Docker"
                ? I.BoxMultiple20Regular : I.CubeMultiple20Regular, 22))
                .Width(32).Height(32).CornerRadius(8).Justify(Justify.Center).AlignItems(Align.Center)
                .Background(() => Selected() ? Blue : ClearFill)
                .Foreground(() => Selected() ? ThemeColors.OnAccent : Muted);
        return Stack(avatar.Transition(StyleProperties.Background, FluentMotion.ButtonBackground)
                .AlignSelf(Align.Center, Align.Center),
            Show(() => Selected() && Connected, () => Absolute(
                Show(() => IssueCount > 0,
                    () => InfoBadge(() => IssueCount, InfoBadgeSeverity.Critical).End(0).Top(0).TestId("issues"),
                    () => InfoBadge(InfoBadgeSeverity.Success).End(2).Bottom(2).TestId("connected-dot")))
                .AlignSelf(Align.Stretch, Align.Stretch))).Height(42);
    }

    Node ConnectionNavigation(Func<Node> content)
    {
        NavigationEntry Item(RailEntry entry)
        {
            if (entry.Key is "add" or "settings")
            {
                bool add = entry.Key == "add";
                return NavigationViewItem(add ? Words.AddConnection : Words.Settings)
                    .RowContent(() => Stack(Glyph(add ? I.Add20Regular : I.Settings20Regular))
                        .AlignItems(Align.Center).Height(36))
                    .ItemContainer(row => row.TestId(entry.Key));
            }
            if (entry.Profile is not { } profile)
                return NavigationViewItemHeader(Slot(() => Text(entry.Key).FontSize(11).MaxLines(1)
                    .Color(Muted).TextAlign(TextAlignment.Center), entry.Key));

            // The framework keeps the container by ID across alias and avatar edits.
            // Resolve menu actions against the current profile, not its old label.
            Profile Current() => Environments.FirstOrDefault(p => p.Id == profile.Id) ?? profile;
            return NavigationViewItem(Name(profile)).RowContent(() => ConnectionBadge(profile, entry.Avatar))
                .ItemContainer(row => row.TestId($"profile-{profile.Id}")
                    .ToolTip(() => Text(() => $"{Name(Current())} · {Description(Current())}"))
                    .ContextMenu(MenuFlyoutItem(Separate, () => OpenSeparately(Current()), I.Add20Regular,
                            isEnabled: () => family?.CanOpen == true && IsActiveWorkspace),
                        MenuFlyoutItem(Words.ManageConnection, () => ManageProfile(Current()), I.Edit20Regular),
                        MenuFlyoutItem(Words.RemoveConnection, () => ManageProfile(Current(), true), I.Delete20Regular)));
        }

        void Select(string key)
        {
            if (key == "add") Edit(null);
            else if (key == "settings") Screen = Screen == Surface.Settings ? Surface.Workspace : Surface.Settings;
            else if (Guid.TryParse(key, out var id) && Environments.FirstOrDefault(p => p.Id == id) is { } profile)
                Choose(profile);
        }

        string? Selected() => Screen == Surface.Settings ? "settings" : (family?.Active.Target ?? Target)?.Id.ToString();
        var navigation = NavigationView<RailEntry, string>(Selected, Select, RailItems, entry => entry.Key, Item, content,
                footerItems: () => [new("add"), new("settings")], paneMode: NavigationPaneMode.Left)
            .PaneToggleButtonVisible(false).PaneAccessibleName(Words.Connections)
            .OpenPaneLength(72).Background(Bar).Grow().TestId("rail");
        Effect.Start(() =>
        {
            if (IsActiveWorkspace && Target is { } target)
                navigation.BringItemIntoView(target.Id.ToString());
        });
        return navigation;
    }

    static (string Title, VectorPath Icon) Label(Section section) => section switch
    {
        Section.Overview => (Words.Overview, I.Home20Regular),
        Section.Containers => (Words.Containers, I.Box20Regular),
        Section.Projects => ("Compose", I.Folder20Regular),
        Section.Images => (Words.Images, I.ImageMultiple20Regular),
        Section.Networks => (Words.Networks, I.VirtualNetwork20Regular),
        Section.Volumes => (Words.Volumes, I.HardDrive20Regular),
        _ => (Words.Pods, I.CubeMultiple20Regular)
    };

    Node EngineNavigation(Profile profile, Func<Node> content)
    {
        NavigationViewItem Item(Section section)
        {
            var (label, icon) = Label(section);
            return NavigationViewItem(section.ToString(), label, icon,
                section == Section.Overview ? null :
                    InfoBadge(() => Area == section ? Data?.Rows.Length ?? -1 : -1, InfoBadgeSeverity.Informational),
                () => Engine != null);
        }

        var entries = new List<NavigationEntry> { Item(Section.Overview), Item(Section.Containers), Item(Section.Projects) };
        if (Engine?.Kind == EngineKind.Podman) entries.Add(Item(Section.Pods));
        entries.AddRange([NavigationViewItemSeparator(), Item(Section.Images), Item(Section.Volumes), Item(Section.Networks)]);
        string CaptionText(bool compact)
        {
            var kind = ApiName(profile);
#if FOREHOLD_WEB
            return kind;
#else
            var target = EngineTarget(profile);
            var access = !SupportsTransport(target) ? Words.Unsupported :
                Engine is { } reader && !VerifiedReader(reader) ? Words.ReadOnly : TransportName(target);
            // A remote profile name need not identify its engine. Keep both
            // the engine and the short transport name in the compact pane.
            return compact && access is not ("SSH" or "mTLS") ? access : $"{kind} · {access}";
#endif
        }

        // Alias edits must not remount the resource list, editor or dock.
        var caption = Text("").FontSize(12).Color(Muted).MaxLines(1)
            .ToolTip(() => Text(() => CaptionText(false))).TestId("engine-caption");
        var header = Row(Column(Text(() => Name(Target ?? profile)).FontSize(14).FontWeight(600).MaxLines(1)
                    .ToolTip(() => Text(() => Name(Target ?? profile))), caption).Grow(),
            ActionIcon(I.MoreHorizontal20Regular, Words.ManageConnection, () => Edit(Target ?? profile)).TestId("manage"))
            .AlignItems(Align.Center);
        var navigation = NavigationView(() => Area.ToString(), key => Navigate(Enum.Parse<Section>(key)),
                [.. entries], content, paneMode: NavigationPaneMode.Left, paneHeader: header)
            .OpenPaneLength(218).PaneResizable(168, 300)
            .PaneAccessibleName(Words.ResourceNavigation).Background(Side).Grow().TestId("engine-navigation");
        header.Width(() => navigation.OpenPaneLength - 62);
        caption.FontSize(() => navigation.OpenPaneLength < 210 ? 11 : 12);
        Effect.Start(() => caption.Content = CaptionText(navigation.OpenPaneLength < 210));
        Effect.Start(() =>
        {
            var compact = window.Size.Width < 1000;
            var width = Reactive.Untracked(() => navigation.OpenPaneLength);
            if (width is 178 or 218) navigation.OpenPaneLength = compact ? 178 : 218;
        });
        return navigation;
    }

    Node Workspace()
    {
        // Keep the selected project and any open reference dialog mounted across metadata edits.
        if (Engine is { } engine)
        {
            Node Content() => Column(Dynamic(() => PageEntrance(Resources())), Show(() => Dock, ActivityDock))
                .Background(Paper).Grow();
            return Show(() => Options.Navigation, () => EngineNavigation(engine.Lease.Profile, Content), Content);
        }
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
        return Show(() => Options.Navigation, () => EngineNavigation(profile, () => ConnectionState(profile)),
            () => ConnectionState(profile));
    }

    Node ConnectionState(Profile profile) => Show(() => Connecting || OpenRequested,
        () => Center(ProgressRing(), Text(Words.Connecting).LiveRegion().TestId("connecting")),
        () => Center(profile.Target is KubeconfigTarget ? Image(ConnectionMarks.Kubernetes).Width(54).Height(54) : Logo(58),
            Text(Name(profile)).FontSize(22).FontWeight(600).MaxLines(2),
            Text(Description(profile)).Wrap().MaxLines(6).SelectionArea(),
            Text(() => Error.Length > 0 ? Error : Words.Disconnected).Wrap().Color(ThemeColors.Critical).LiveRegion(),
            Row(AccentButton(Words.Retry, () => Choose(profile)).TestId("retry-connection"),
                Button(Words.Edit, () => ManageProfile(profile)).TestId("edit-connection")).Gap(8)));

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
        SubtleButton(Slot(() => Row(Show(() => Target != null, () => Icon(I.Circle20Filled).Width(8).Height(8)
                    .Color(() => Connected ? ThemeColors.Success : Muted)),
                Text(StatusLabel).MaxLines(1).MaxWidth(() => window.Size.Width * .42f).TestId("target"),
                Show(() => Target != null, () => Glyph(I.ChevronUp20Regular, 12)))
            .AlignItems(Align.Center).Gap(7), Words.ConnectionDetails), ShowSessionDetails)
            .Padding(6, 0).Height(26).Enabled(() => Target != null).ToolTip(Words.ConnectionDetails)
            .TestId("session-details"),
        Spacer(),
        Show(() => LogTabs.Length > 0, () =>
            SubtleButton(Slot(() => Row(Glyph(I.PanelBottom20Regular, 15), Text(() => $"{Words.Logs} ({LogTabs.Length})"))
                .AlignItems(Align.Center).Gap(5), Words.Logs), ToggleLogs).Height(26).Padding(5, 0).TestId("logs-toggle")),
        Show(() => Connected || NativeLease != null, () =>
            SubtleButton(Slot(() => Row(Glyph(I.TaskListSquareLtr20Regular, 15),
                    Text(() => Activities.Length == 0 ? Words.Tasks : $"{Words.Tasks} ({Activities.Length})"))
                .AlignItems(Align.Center).Gap(5), Words.Tasks), () =>
                {
                    if (!IsActiveWorkspace) return;
                    Dock = !Dock;
                    if (Dock) { LogsCollapsed = true; LogsMaximized = false; }
                    Screen = Surface.Workspace;
                    UpdateTasks();
                }).Height(26).Padding(5, 0).TestId("dock")))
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
