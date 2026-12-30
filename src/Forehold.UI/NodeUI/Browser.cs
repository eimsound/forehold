using Forehold.Nodes;
using CliState = Forehold.Projects.State;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    static string NativeLabel(Sheet kind) => kind switch
    {
        Sheet.Version => LocalText("Runtime", "运行时"),
        Sheet.Conditions => Words.RuntimeStatus,
        Sheet.Sandboxes => LocalText("Pod sandboxes", "Pod 沙箱"),
        Sheet.Containers => Words.Containers,
        Sheet.Images => Words.Images,
        Sheet.Metrics => Words.Metrics,
        Sheet.Exited => Words.Exited,
        Sheet.Namespaces => Words.NavNamespace,
        Sheet.Projects => "Compose",
        _ => Words.Tasks
    };

    static string FailureText(NativeTable table) => table.CliFailure switch
    {
        CliState.Unsupported => LocalText("Missing CLI, unsupported platform or incompatible JSON.",
            "工具缺失、平台不支持或 JSON 格式不兼容。"),
        CliState.Invalid => Words.StateInvalid,
        CliState.Stale => Words.InstanceChanged,
        CliState.ReadOnly => Words.ReadOnly,
        CliState.TrustRequired => Words.AccessUnverified,
        CliState.Unknown => Words.UnknownOutcome,
        _ => ReadText(table.State)
    };

    static string NativeState(string? state) => state switch
    {
        "SandboxReady" or "Ready" => Words.Ready,
        "SandboxNotready" or "NotReady" => LocalText("Not ready", "未就绪"),
        "ContainerExited" => Words.Exited,
        "ContainerCreated" => Words.CreatedState,
        "ContainerRunning" => Words.Running,
        "ContainerUnknown" => Words.Unknown,
        null or "" => Inventory.Unknown,
        _ => EngineState(state)
    };

    static string Display(string? value) => string.IsNullOrEmpty(value) ? Inventory.Unknown :
        value;

    static VectorPath NativeIcon(Sheet sheet) => sheet switch
    {
        Sheet.Version => I.Server20Regular,
        Sheet.Conditions => I.Pulse20Regular,
        Sheet.Sandboxes => I.CubeMultiple20Regular,
        Sheet.Containers => I.Box20Regular,
        Sheet.Exited => I.Stop20Regular,
        Sheet.Images => I.ImageMultiple20Regular,
        Sheet.Metrics => I.DataLine20Regular,
        Sheet.Projects => I.BoxMultiple20Regular,
        Sheet.Namespaces => I.Folder20Regular,
        _ => I.TaskListSquareLtr20Regular
    };

    static ColorToken NativeTone(string? state) => state switch
    {
        "SandboxReady" or "Ready" or "ContainerRunning" or "Running" or "running" => ThemeColors.Success,
        "SandboxNotready" or "NotReady" or "dead" => ThemeColors.Critical,
        "paused" or "Paused" or "restarting" or "degraded" => ThemeColors.Caution,
        _ => Muted
    };

    sealed partial class NativeBrowser(Shell shell, NativeSession session, NativeSnapshot snapshot) : Component
    {
        [State] private partial NativeTable? Current { get; set; }
        [State] private partial string Search { get; set; } = "";
        [State] private partial Observation[] PageRows { get; set; } = [];
        [State] private partial int Start { get; set; }
        [State] private partial int Total { get; set; }
        [State] private partial bool Pending { get; set; }
        [State] private partial Observation? Selection { get; set; }
        [State] private partial TableViewSort Order { get; set; } = TableViewSort.None;
        Observation[] filtered = [];
        CancellationTokenSource? filter;
        bool Live => IsMounted && shell.Native == session && shell.NativeData == snapshot &&
            SameConnection(shell.Target, session.Binding.Profile) && shell.NativeConnected;

        protected override void OnUnmount()
        {
            Cancel(ref filter);
            if (shell.nativeList == this) shell.nativeList = null;
            base.OnUnmount();
        }

        void SelectSheet(NativeTable? table)
        {
            Cancel(ref filter);
            Search = "";
            Pending = false;
            Order = TableViewSort.None;
            Current = table;
            filtered = table?.Rows ?? [];
            SetRows(0);
        }

        void SetRows(int start)
        {
            Selection = null;
            Start = start;
            Total = filtered.Length;
            PageRows = filtered.Length <= Inventory.PageSize ? filtered :
                filtered[start..Math.Min(filtered.Length, start + Inventory.PageSize)];
        }

        async Task Filter(string query, NativeField[] columns, bool typing = false)
        {
            if (Current is not { } table) return;
            Cancel(ref filter);
            Selection = null;
            Search = query;
            var order = Order;
            using var source = filter = new();
            Pending = true;
            try
            {
                if (typing && query.Length > 0) await Task.Delay(140, source.Token);
                var rows = query.Length == 0 && order.Count == 0 ? table.Rows :
                    await Task.Run(() => table.Ordered(query, columns, order, source.Token), source.Token);
                if (source != filter || !Live) return;
                filtered = rows;
                SetRows(0);
            }
            catch (OperationCanceledException) { }
            finally { if (source == filter) { Pending = false; filter = null; } }
        }

        Node Overview()
        {
            Node Tile(NativeTable table)
            {
                var text = table.State != ReadState.Available ? FailureText(table) : table.Kind switch
                {
                    Sheet.Version when table.Rows.FirstOrDefault()?.Source is Nodes.Engine v =>
                        $"{Display(v.Name)} · {Display(v.Version)} · API {Display(v.ApiVersion)}",
                    Sheet.Conditions => string.Join("   ·   ", table.Rows.Take(3).Select(c =>
                        $"{Display(c.Name)}  {NativeState(c.State)}")),
                    Sheet.Containers or Sheet.Tasks when table.Rows.Length > 0 && table.Rows.All(r => !string.IsNullOrEmpty(r.State)) =>
                        $"{Words.Running}  {table.Rows.Count(r => r.State is "ContainerRunning" or "Running" or "running")} / {table.Rows.Length}",
                    _ => table.Rows.Length.ToString()
                };
                return Column(SubtleButton(Slot(() => Row(Glyph(NativeIcon(table.Kind)).Foreground(Muted),
                    Title(NativeLabel(table.Kind)).Width(140),
                    Text(text == "" ? Words.NoResourcesInScope : text).Wrap().Grow()
                        .Color(table.State == ReadState.Available ? ThemeColors.Foreground : ThemeColors.Critical),
                    Glyph(I.ChevronRight20Regular, 16).Foreground(Muted))
                    .Gap(10).AlignItems(Align.Center).AlignSelf(Align.Stretch, Align.Center),
                    NativeLabel(table.Kind)), () => SelectSheet(table)).Padding(10, 12), HRule());
            }
            return ScrollView(Column(Text(Words.Overview).FontSize(20).FontWeight(600),
                Text(session.Binding.Mode switch
                {
                    Access.Cri => LocalText("Independent CRI reads. Check container status to confirm an exit code.",
                        "CRI 各项独立读取。可查询容器状态以确认退出码。"),
                    Access.Containerd => LocalText("A container can have no task. Namespaces do not isolate permissions.",
                        "容器可以没有任务。命名空间不隔离权限。"),
#if FOREHOLD_WEB
                    _ => throw new InvalidOperationException()
#else
                    Access.Nerdctl => Words.ComposeLabelsHint,
                    _ => LocalText("Apple container · Current user inventory", "Apple container · 当前用户清单")
#endif
                }).Wrap().Color(Muted),
                Column(snapshot.Tables.Select(Tile).ToArray()),
#if FOREHOLD_WEB
                Text($"{session.Binding.Key} · {Description(session.Binding.Profile)}").Wrap().SelectionArea(),
#else
                Text(session.Lease!.Endpoint + (session.Binding.Tool == "" ? "" : $"\n{session.Binding.Tool}"))
                    .Wrap(TextWrapping.WrapAnywhere).SelectionArea(),
#endif
                Text(LocalText("The application confirms the selected path and scope. The underlying host identity is unverified.",
                    "应用核对所选路径和作用域，未验证背后的主机身份。")).Wrap().Color(Muted))
                .Gap(12).Padding(16)).Grow();
        }

        static string MetricTitle(Sheet sheet) => sheet switch
        {
            Sheet.Tasks => "PID",
            Sheet.Images => Words.Size,
            Sheet.Metrics => Words.Memory,
            Sheet.Projects => Words.Containers,
            _ => Words.Health
        };

        NativeField[] Fields(Sheet kind)
        {
            List<NativeField> result = [NativeField.Name];
            if (kind is Sheet.Sandboxes or Sheet.Containers or Sheet.Exited or Sheet.Conditions or Sheet.Tasks)
                result.Add(NativeField.State);
            if (kind is Sheet.Tasks or Sheet.Metrics or Sheet.Projects ||
                kind == Sheet.Images && session.Binding.Mode == Access.Cri)
                result.Add(NativeField.Metric);
#if !FOREHOLD_WEB
            if (kind == Sheet.Containers && session.Binding.Mode == Access.Nerdctl)
                result.Add(NativeField.Metric);
#endif
            if (session.Binding.Mode == Access.Cri &&
                kind is Sheet.Sandboxes or Sheet.Containers or Sheet.Exited or Sheet.Images)
                result.Add(NativeField.Id);
            return [.. result];
        }

        Node Table(NativeTable table)
        {
            if (table.State != ReadState.Available)
                return Center(Glyph(I.Warning20Regular, 28).Foreground(ThemeColors.Caution),
                    Title(NativeLabel(table.Kind)), Text(FailureText(table)).Wrap().Color(Muted),
                    Button(Words.RefreshList, () => _ = shell.LoadNative(session, false)).Enabled(() => !shell.NativeBusy));

            bool compact = shell.Options.Compact;
            var fields = Fields(table.Kind);
            Node NameCell(Observation row)
            {
                var label = Display(row.Name);
                var description = row.Subtitle ?? (row.Name == row.Id || fields.Contains(NativeField.Id) ? null : row.Id);
                return Column(Title(label),
                    Show(() => !compact && description != null, () => Caption(Display(description))))
                    .Gap(2).ToolTip(description == null ? label : $"{label}\n{description}").TestId("native-row");
            }
            Node StateCell(Observation row)
            {
                var tone = NativeTone(row.State);
                var state = NativeState(row.State);
                return Row(Icon(I.Circle20Filled).Color(tone).Width(8).Height(8),
                    Text(state).MaxLines(1)).Gap(6).AlignItems(Align.Center).ToolTip(state);
            }
            TableViewColumn<Observation> Field(NativeField field) => field switch
            {
                NativeField.State => TableViewColumn<Observation>(Words.Status, StateCell, 128).Sortable(),
                NativeField.Id => TableViewColumn("ID", (Observation row) =>
                    Caption(Display(row.Id)).ToolTip(Display(row.Id)), 162).Sortable(),
                NativeField.Metric => TableViewColumn(MetricTitle(table.Kind), (Observation row) =>
                    Text(Display(table.Kind == Sheet.Containers && row.Metric != null
                        ? EngineHealth(row.Metric) : row.Metric)).MaxLines(1), 118).Sortable(),
                _ => TableViewColumn<Observation>(Words.Name, NameCell, Star.AtLeast(184)).Sortable()
            };

            var search = TextField(() => Search, q => _ = Filter(q, fields, true)).Placeholder(Words.FilterCurrentList)
                .ClearButton(true)
                .AccessibleName(Words.FilterCurrentList).MaxLength(160).TestId("native-filter")
                .Width(() => AppWindow.Of(this).Size.Width < 1050 ? 158 : 220);
            shell.listFilter = new(search);
            return Column(Row(Text(NativeLabel(table.Kind)).FontSize(20).FontWeight(600).MaxLines(1),
                    Text(() => Total == table.Rows.Length ? $"{Total}" : $"{Total} / {table.Rows.Length}")
                        .FontSize(12).Color(Muted).LiveRegion(), Spacer(),
                    Show(() => Pending, () => ProgressRing().Width(16).Height(16).AccessibleName(Words.Filtering)),
                    search)
                    .Height(52).Gap(8).Padding(16, 0).AlignItems(Align.Center),
                HRule(),
                Show(() => PageRows.Length > 0, () => TableView(() => PageRows, row => row, fields.Select(Field).ToArray())
                    .FrozenColumns(1).RowHeight(compact ? 32 : table.Kind is Sheet.Namespaces or Sheet.Metrics or Sheet.Conditions ? 40 : 50)
                    .Sort(() => Order, order => { Order = order; _ = Filter(Search, fields); })
                    .Selects(SelectionMode.Single, () => Selection == null ? new HashSet<Observation>() : new HashSet<Observation> { Selection },
                        rows => Selection = rows.FirstOrDefault())
                    .OnRowInvoked(row => Selection = row).Grow().Enabled(() => !Pending).TestId("native-list"),
                    () => Center(Text(() => Pending ? Words.Filtering :
                        Search == "" ? Words.NoResourcesInScope : Words.NoMatchingResources))),
                InventoryPager(NativeLabel(table.Kind), () => Total, () => Start, SetRows, "native-next")
                    .Enabled(() => !Pending))
                .Grow().Shortcut(new('f', KeyModifiers.Primary), () => search.Focus());
        }

        protected override Node Build()
        {
            var window = AppWindow.Current;
            shell.nativeList = this;
            if (shell.pendingNative is { } hit)
            {
                shell.pendingNative = null;
                if (snapshot.Tables.Contains(hit.Table)) ShowResult(hit.Table, hit.Position);
            }
            NavigationViewItem Link(NativeTable table) => NavigationViewItem(table.Kind.ToString(),
                NativeLabel(table.Kind), NativeIcon(table.Kind),
                table.State == ReadState.Available
                    ? InfoBadge(table.Rows.Length, InfoBadgeSeverity.Informational)
                    : InfoBadge(I.Warning20Regular, InfoBadgeSeverity.Caution));
            NavigationEntry[] links = [NavigationViewItem("overview", Words.Overview, I.Home20Regular),
                .. snapshot.Tables.Select(Link)];
            return NavigationView(() => Current?.Kind.ToString() ?? "overview",
                key => SelectSheet(snapshot.Tables.FirstOrDefault(t => t.Kind.ToString() == key)), links,
                () => Row(Show(() => Selection == null || window.Size.Width >= 1080,
                        () => Dynamic(() => PageEntrance(Current is { } table ? Table(table) : Overview()))),
                    Dynamic(() => Selection is { } selected ? Row(VRule(), PageEntrance(new NativeDetails(session, selected,
                        () => Live && Selection == selected, () => Selection = null, shell).Grow()))
                        .Width(() => window.Size.Width >= 1080 ? 360 : float.NaN)
                        .Grow(() => window.Size.Width >= 1080 ? 0 : 1) : Row()))
                    .Grow().Background(Paper), paneMode: NavigationPaneMode.Left, paneHeader: Title(DriverName(session.Binding.Mode)).MaxWidth(142))
                .OpenPaneLength(208).PaneResizable(188, 300).PaneAccessibleName(DriverName(session.Binding.Mode)).Background(Side)
                .Grow().Shortcut(new(Key.Escape), () => { if (Selection != null) Selection = null; else SelectSheet(null); });
        }
    }
}
