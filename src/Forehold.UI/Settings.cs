using Forehold.Connections;
using Fuju.Editor;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    enum PreferencesPage { General, Connections, Theme, Fonts, Editor, Console, Shortcuts }
    [State] private partial PreferencesPage SettingsPage { get; set; }
    [State] private partial int Presentation { get; set; }

    void SetAppearance(Appearance options)
    {
        var previous = Options;
        Options = options;
        AppTheme.Mode = options.Theme;
        AppTheme.Accent = Color.Hex(Appearance.Accents[options.Accent]);
        if (previous.Language != options.Language)
        {
            UiText.Start(options.Language, systemLanguage);
            // Only rebuild local labels. Keep the selected rows, session and in-flight work.
            if (Browser != null) BuildSidebar();
            if (View != null) KColumns = KubeColumn.For(View, Snapshot?.Value);
            RelabelDetail();
            Presentation++;
        }
    }

    Node Settings()
    {
        var pages = new[] { Words.General, Words.Connections, Words.Theme, Words.Fonts, Words.Editor,
            Words.ConsoleOptions, Words.Shortcuts };
        NavigationViewItem Item(PreferencesPage page, VectorPath? icon = null) =>
            NavigationViewItem(page.ToString(), pages[(int)page], icon);
        return NavigationView(() => SettingsPage.ToString(), key =>
            {
                if (Enum.TryParse<PreferencesPage>(key, out var page)) SettingsPage = page;
            },
            [
                Item(PreferencesPage.General, I.Home20Regular),
                Item(PreferencesPage.Connections, I.PlugConnected20Regular),
                NavigationViewItem("appearance", Words.Appearance, I.Color20Regular, children:
                    [Item(PreferencesPage.Theme), Item(PreferencesPage.Fonts), Item(PreferencesPage.Editor), Item(PreferencesPage.Console)]),
                Item(PreferencesPage.Shortcuts, I.Keyboard20Regular)
            ],
            () => PageEntrance(Column(PageHeader(pages[(int)SettingsPage]), HRule(),
                SettingsPage == PreferencesPage.Connections ? ConnectionSettings() :
                ScrollView(Dynamic(() => Column(SettingsPage switch
                {
                    PreferencesPage.General => GeneralSettings(),
                    PreferencesPage.Theme => ThemeSettings(),
                    PreferencesPage.Fonts => FontSettings(),
                    PreferencesPage.Editor => EditorSettings(),
                    PreferencesPage.Console => ConsoleSettings(),
                    _ => ShortcutSettings()
                }).Padding(20).MaxWidth(900).AlignSelf(Align.Stretch))).Grow())
                .Background(Side).Grow()), paneMode: NavigationPaneMode.Left, paneHeader: Title(Words.Settings))
            .OpenPaneLength(208).PaneAccessibleName(Words.Settings)
            .Background(Side).TestId("settings-navigation").Grow();
    }

    static Node OpaqueComboBox(Func<string?> selected, Action<string> select, string[] choices)
    {
        var combo = ComboBox(selected, select, choices);
        var window = AppWindow.Current;
        Effect.Start(() =>
        {
            if (!combo.IsDropDownOpen) return;
            // The OS material can replace the popup root fill. Paint the list inside it as well.
            window.Post(() =>
            {
                if (combo.Popup.Popup?.Root is { } root)
                    foreach (var child in root.Children)
                        child.Background(FlyoutStyles.Background).CornerRadius(7);
            });
        });
        return combo;
    }

    static Node SelectSetting(string id, string label, string[] choices, Func<int> value, Action<int> select,
        string? hint = null, VectorPath? icon = null) =>
        SettingsCard(label, hint, icon, OpaqueComboBox(() => choices[value()], text => select(Array.IndexOf(choices, text)), choices)
            .Width(choices.Length > 10 ? 224 : 168).AccessibleName(label).TestId(id));

    static Node SwitchSetting(string id, string label, string hint, Func<bool> value, Action<bool> select, VectorPath icon) =>
        SettingsCard(label, hint, icon, ToggleSwitch(value, select).AccessibleName(label).TestId(id));

    Node GeneralSettings() => Column(
        SelectSetting("language", Words.Language, [Words.SystemLanguage, "简体中文", "English"], () => (int)Options.Language,
            i => _ = Apply(Options with { Language = (LanguageChoice)i }), Words.LanguageHint, I.LocalLanguage20Regular),
        Title(Words.Workspace).Padding(0, 8),
        SwitchSetting("navigation", Words.ResourceNavigation, Words.ResourceNavHint, () => Options.Navigation,
            v => _ = Apply(Options with { Navigation = v }), I.PanelLeft20Regular),
        SwitchSetting("confirm-changes", Words.ConfirmChanges, Words.ConfirmChangesHint, () => Options.ConfirmChanges,
            v => _ = Apply(Options with { ConfirmChanges = v }), I.Warning20Regular),
        SwitchSetting("show-issues", Words.IssueCounts, Words.IssueHint, () => Options.ShowIssues,
            v => _ = Apply(Options with { ShowIssues = v }), I.Warning20Regular),
        SelectSetting("density", Words.ListDensity, [Words.Standard, Words.Compact], () => Options.Compact ? 1 : 0,
            i => _ = Apply(Options with { Compact = i == 1 }), Words.CompactHint, I.TextBulletList20Regular)).Gap(6);

    void ManageProfile(Profile profile, bool remove = false)
    {
        if (!IsActiveWorkspace || Saving || !Environments.Contains(profile)) return;
        if (IsNative(profile)) { EditNative(profile, remove); return; }
        if (profile.Target is KubeconfigTarget) EditCluster(profile);
        else Edit(profile);
        Removing = remove;
    }

    Node ConnectionSettings()
    {
        Node ProfileRow(Profile profile)
        {
            bool cluster = profile.Target is KubeconfigTarget;
            var name = Name(profile);
            var description = Description(profile);
            var actions = Row(Show(() => Target == profile, () => Pill(Words.CurrentConnection)),
                Show(() => family != null, () =>
                    ActionIcon(I.Add20Regular, Separate, () => OpenSeparately(profile))
                        .Enabled(() => family!.CanOpen).TestId($"workspace-open-{profile.Id}")),
                ActionIcon(I.Edit20Regular, Words.EditConnection, () => ManageProfile(profile, false)).TestId($"edit-{profile.Id}"),
                ActionIcon(I.Delete20Regular, Words.RemoveConnection, () => ManageProfile(profile, true)).TestId($"remove-{profile.Id}"))
                .AlignItems(Align.Center).Gap(3);
            return Column(SettingsCard(Slot(() => Title(name).ToolTip(name), name),
                    Slot(() => Caption(description).ToolTip(description), description),
                    Slot(() => cluster ? ClusterAvatar(profile) : Glyph(IsNative(profile) ? I.Server20Regular : I.BoxMultiple20Regular)),
                    actions, () => Choose(profile)).TestId($"connection-card-{profile.Id}"))
                .AlignItems(Align.Stretch).Padding(bottom: 6);
        }
        var query = new Signal<string>("");
        bool Matches(Profile profile) => Name(profile).Contains(query.Value, StringComparison.OrdinalIgnoreCase) ||
            Description(profile).Contains(query.Value, StringComparison.OrdinalIgnoreCase);
        var search = TextField(() => query.Value, text => query.Value = text).MaxLength(128).ClearButton(true)
            .Placeholder(LocalText("Find a connection", "搜索连接")).AccessibleName(Words.Connections)
            .AlignSelf(Align.Stretch).TestId("connection-filter");
        return Column(Row(AccentButton(Words.AddConnection, () => Edit(null)).TestId("settings-add"),
                Button(Words.ImportKubeconfig, OpenImport)).Gap(8).AlignItems(Align.Center),
            search, Show(() => !Environments.Any(Matches),
                () => Center(Text(() => Environments.Length == 0 ? Words.NoConnections : Words.NoMatchingResources).Color(Muted)),
                () => List(() => Environments.Where(Matches).OrderBy(ProfileGroup), p => (p, files.AvatarFor(p.Id)), ProfileRow)
                    .ItemExtent(SettingsCardStyles.MinHeightWithDescription + 8).Grow().TestId("settings-profiles"))).Gap(12).Padding(20).Grow()
            .Shortcut(new('f', KeyModifiers.Primary), () => search.Focus());
    }

    Node ThemeSettings()
    {
        string[] colors = [Words.AccentBlue, Words.AccentIndigo, Words.AccentPurple, Words.AccentRose,
            Words.AccentCoral, Words.AccentOrange, Words.AccentGreen, Words.AccentTeal];
        return Column(SelectSetting("theme", Words.Theme, [Words.SystemTheme, Words.Light, Words.Dark], () => (int)Options.Theme,
                i => _ = Apply(Options with { Theme = (ThemeMode)i }), icon: I.Color20Regular),
            Title(Words.AccentColor).Padding(0, 8),
            Segmented(() => Options.Accent, i => _ = Apply(Options with { Accent = i }), colors.Select((name, i) =>
                SegmentedItem(Slot(() => Stack(CheckGlyph(() => Options.Accent == i, 18).Foreground(Color.White))
                        .Width(32).Height(32).Background(Color.Hex(Appearance.Accents[i])).CornerRadius(5)
                        .AlignItems(Align.Center).AlignSelf(Align.Center), name))
                    .ItemContainer(item => item.Padding(5, 0).ToolTip(name).TestId($"accent-{i}")))
                .ToArray()).Height(52).AlignSelf(Align.Start).AccessibleName(Words.AccentColor).TestId("accent-colors")).Gap(6);
    }

    Node FontSettings() => Column(
        new FontChoice(Words.UiFont, Options.UiFont, ["Segoe UI", "Microsoft YaHei UI", "PingFang SC", "Noto Sans CJK SC",
            "Source Han Sans SC", "Inter", "Arial"], value => _ = Apply(Options with { UiFont = value }), "ui-font"),
        Text($"{Words.Containers}   ·   Forehold   123").Font(() => Options.Interface).Padding(12),
        new FontChoice(Words.MonoFont, Options.MonoFont, ["Cascadia Code", "Consolas", "JetBrains Mono", "Fira Code",
            "Menlo", "DejaVu Sans Mono", "Courier New"], value => _ = Apply(Options with { MonoFont = value }), "mono-font"),
        Text("0O 1Il  </>  =>  {}  []     kubectl get pods").Font(() => Options.Mono).Padding(12),
        Text(Words.FontHint).FontSize(12).Color(Muted).Wrap()).Gap(6);

    sealed partial class FontChoice(string label, string font, string[] presets, Action<string> save, string id) : Component
    {
        [State] private partial bool Custom { get; set; } = font != "" && !presets.Contains(font);
        [State] private partial string Family { get; set; } = font;
        protected override Node Build()
        {
            string[] choices = [Words.SystemTheme, .. presets, Words.CustomFont];
            return Column(SettingsCard(label, content: OpaqueComboBox(() => Custom ? Words.CustomFont : Family == "" ? Words.SystemTheme : Family,
                text =>
                {
                    Custom = text == Words.CustomFont;
                    if (!Custom) save(Family = text == Words.SystemTheme ? "" : text);
                }, choices).Width(206).AccessibleName(label).TestId(id)),
                Collapsible(() => Custom, () => Row(
                    TextField(() => Family, value => Family = value).MaxLength(80).Placeholder(Words.FontFamilyName)
                        .Grow().TestId(id + "-name"),
                    Button(Words.ApplyFont, () => save(Family.Trim()))
                        .Enabled(() => Family.Trim().Length > 0 && Appearance.ValidFont(Family)).TestId(id + "-apply")
                ).Gap(8), ExpanderStyles.ExpandMotion, ExpanderStyles.CollapseMotion)).Gap(6);
        }
    }

    Node SchemeSetting(string id, string label, Func<Scheme> scheme, Action<Scheme> apply, string? hint = null) =>
        SelectSetting(id, label, [Words.FollowTheme, Words.Light, Words.Dark, .. Appearance.Palettes.Select(p => p.Name)],
            () => (int)scheme(), i => apply((Scheme)i), hint);

    Node SizeSetting(string label, Func<int> size, Action<int> apply) =>
        SelectSetting("font-size", label, ["11 px", "12 px", "13 px", "14 px", "15 px", "16 px"], () => size() - 11, i => apply(i + 11));

    Node Sample(string sample, Scheme scheme, int size) => Text(sample).Font(() => Options.Mono).FontSize(size)
        .Padding(16).AlignSelf(Align.Stretch).Background(EditorTokens.Background).Color(EditorTokens.Foreground).CornerRadius(6)
        .Theme(t => Options.CodeTheme(t, scheme, size));

    Node EditorSettings() => Column(
        SchemeSetting("editor-scheme", Words.EditorColors, () => Options.EditorScheme, v => _ = Apply(Options with { EditorScheme = v })),
        SizeSetting(Words.EditorSize, () => Options.EditorSize, v => _ = Apply(Options with { EditorSize = v })),
        Dynamic(() => Sample("services:\n  api:\n    image: nginx:alpine\n    ports: [\"8080:80\"]", Options.EditorScheme, Options.EditorSize))).Gap(6);

    Node ConsoleSettings() => Column(
        SizeSetting(Words.ConsoleSize, () => Options.ConsoleSize, v => _ = Apply(Options with { ConsoleSize = v })),
        SwitchSetting("line-numbers", Words.LineNumbers, Words.NumberHint, () => Options.LineNumbers,
            v => _ = Apply(Options with { LineNumbers = v }), I.TextNumberListLtr20Regular),
        SchemeSetting("log-scheme", Words.LogColors, () => Options.LogScheme, v => _ = Apply(Options with { LogScheme = v })),
        Dynamic(() => Sample(Options.LineNumbers ? "1  INFO  Listening on :8080\n2  INFO  GET /health 200" :
            "INFO  Listening on :8080\nINFO  GET /health 200", Options.LogScheme, Options.ConsoleSize)),
        SchemeSetting("terminal-scheme", Words.TerminalColors, () => Options.TerminalScheme,
            v => _ = Apply(Options with { TerminalScheme = v }), Words.TerminalHint),
        Dynamic(() => Sample("/app $ ls\nbin   config   server.js", Options.TerminalScheme, Options.ConsoleSize))).Gap(6);

    static Node ShortcutSettings()
    {
        var primary = OperatingSystem.IsMacOS() ? "⌘" : "Ctrl";
        static Node Keys(string label, string keys) => SettingsCard(label, content:
            Text(keys).Font(FontFamily.Monospace).Padding(8, 3).Border(1, Line).CornerRadius(4));
        return Column(Keys(Words.SearchAndCommands, primary + " K"), Keys(Words.Settings, primary + " ,"),
            Keys(Words.Back, "Alt ←"), Keys(Words.Forward, "Alt →"), Keys(Words.ClosePanel, "Esc"),
            Keys(Insight("Previous / next workspace", "上一个 / 下一个工作区"), "Ctrl PageUp / PageDown"),
            Keys(Words.FilterCurrentList, "/    " + primary + " F"),
            Keys(Insight("Choose / open a command or result", "选择 / 打开命令或结果"), "↑ ↓    Enter"),
            Keys(Insight("Pod / Deployment lists", "Pod / Deployment 列表"), ":pods    :deploy"),
            Keys(OpenLogLabel, "L"),
            Keys(Insight("Review terminal access (eligible targets only)", "核对终端访问权限（仅限符合条件的目标）"), "S"),
            Keys(Insight("Search terminal output", "搜索终端输出"), OperatingSystem.IsMacOS() ? "⌘ F" : "Ctrl Shift F"),
            Keys(Insight("Move focus out of terminal", "移出终端焦点"), "F6"),
            Keys(Words.YamlCheck, "F8"),
            Keys(Words.SaveCompose, primary + " S")).Gap(6);
    }
}
