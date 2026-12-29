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
        Sheet.Projects => Words.Projects,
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

    sealed partial class NativeBrowser(Shell shell, NativeSession session, NativeSnapshot snapshot) : Component
    {
        [State] private partial NativeTable? Current { get; set; }
        [State] private partial string Search { get; set; } = "";
        [State] private partial Observation[] PageRows { get; set; } = [];
        [State] private partial int Start { get; set; }
        [State] private partial int Total { get; set; }
        [State] private partial bool Pending { get; set; }
        [State] private partial Observation? Selection { get; set; }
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

        async Task Filter(string query)
        {
            if (Current is not { } table) return;
            Cancel(ref filter);
            Selection = null;
            Search = query;
            using var source = filter = new();
            Pending = true;
            try
            {
                if (query.Length > 0) await Task.Delay(140, source.Token);
                var rows = query.Length == 0 ? table.Rows :
                    await Task.Run(() => table.Filter(query, source.Token), source.Token);
                if (source != filter || !Live) return;
                filtered = rows;
                SetRows(0);
            }
            catch (OperationCanceledException) { }
            finally { if (source == filter) { Pending = false; filter = null; } }
        }

        Node Link(NativeTable? table)
        {
            string title = table == null ? Words.Overview : NativeLabel(table.Kind);
            return Hit(Row(Row().Width(3).Height(20).CornerRadius(2).Background(() => Current == table ? Blue : ClearFill),
                Text(title).MaxLines(1).Grow(), Caption(table == null ? "" :
                    table.State == ReadState.Available ? table.Rows.Length.ToString() : "—"))
                .Gap(8).Padding(end: 10).Height(36).AlignItems(Align.Center).CornerRadius(5)
                .Background(() => Current == table ? Tint : ClearFill), () => SelectSheet(table))
                .TestId($"native-nav-{table?.Kind.ToString() ?? "overview"}");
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
                    _ => table.Rows.Length.ToString()
                };
                return Hit(Row(Title(NativeLabel(table.Kind)).Width(144),
                    Text(text == "" ? Words.NoResourcesInScope : text).MaxLines(2).Grow()
                        .Color(table.State == ReadState.Available ? Blue : ThemeColors.Critical),
                    Glyph(I.ChevronRight20Regular)).Padding(14, 10).Gap(8).AlignItems(Align.Center)
                    .Border(1, Line).CornerRadius(6), () => SelectSheet(table));
            }
            return ScrollView(Column(Title(Words.Overview),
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
                Column(snapshot.Tables.Select(Tile).ToArray()).Gap(6),
#if FOREHOLD_WEB
                Text($"{session.Binding.Key} · {Description(session.Binding.Profile)}").Wrap().SelectionArea(),
#else
                Text($"{session.Lease!.Endpoint}\n{session.Binding.Tool}").Wrap().SelectionArea(),
#endif
                Text(LocalText("The application confirms the selected path and scope. The underlying host identity is unverified.",
                    "应用核对所选路径和作用域，未验证背后的主机身份。")).Wrap().Color(Muted))
                .Gap(14).Padding(18)).Grow();
        }

        static string MetricTitle(Sheet sheet) => sheet switch
        {
            Sheet.Tasks => "PID",
            Sheet.Images => Words.Size,
            Sheet.Metrics => Words.Memory,
            Sheet.Projects => Words.Containers,
            _ => Words.Health
        };

        Node Table(NativeTable table)
        {
            bool metric = table.Kind is Sheet.Tasks or Sheet.Metrics or Sheet.Projects ||
                table.Kind == Sheet.Images && session.Binding.Mode == Access.Cri;
#if !FOREHOLD_WEB
            metric |= table.Kind == Sheet.Containers && session.Binding.Mode == Access.Nerdctl;
#endif
            bool state = table.Kind is Sheet.Sandboxes or Sheet.Containers or Sheet.Exited or Sheet.Conditions or Sheet.Tasks;
            var window = AppWindow.Current;
            bool identifiers = session.Binding.Mode == Access.Cri &&
                table.Kind is Sheet.Sandboxes or Sheet.Containers or Sheet.Exited or Sheet.Images;
            Node Cells(Observation? row)
            {
                var label = row == null ? NativeLabel(table.Kind) : Display(row.Name);
                var description = row == null ? null : row.Subtitle ?? (row.Name == row.Id ? null : row.Id);
                return Row(Column(Title(label), Show(() => description != null, () => Caption(Display(description))))
                        .Gap(3).Grow(),
                    Show(() => identifiers && window.Size.Width >= (Selection == null ? 920 : 1210),
                        () => Caption(row == null ? "ID" : Display(row.Id)).Width(128)),
                    Show(() => state, () => Text(row == null ? Words.Status : Display(NativeState(row.State)))
                        .MaxLines(1).Width(100)),
                    Show(() => metric, () => Text(row == null ? MetricTitle(table.Kind) :
                        Display(table.Kind == Sheet.Containers && row.Metric != null ? EngineHealth(row.Metric) : row.Metric))
                        .MaxLines(1).Width(96))).AlignItems(Align.Center).Gap(8).Padding(12, 0);
            }
            if (table.State != ReadState.Available)
                return Center(Title(NativeLabel(table.Kind)), Text(FailureText(table)).Wrap().Color(ThemeColors.Critical));
            var search = TextField(() => Search, q => _ = Filter(q)).Placeholder(Words.FilterCurrentList)
                .MaxLength(160).TestId("native-filter").Grow();
            shell.listFilter = new(search);
            return Column(Row(search,
                Caption(NativeLabel(table.Kind)), Text(() => Pending ? Words.Filtering : $"{Total}"),
                Show(() => Search != "", () => ActionIcon(I.Dismiss20Regular, Words.ClearFilters,
                    () => _ = Filter("")).TestId("native-clear"))).Gap(10).Padding(12, 8).AlignItems(Align.Center),
                HRule(), Cells(null).Height(34).Background(Side), HRule(),
                Show(() => PageRows.Length > 0, () => List(() => PageRows, r => r, r =>
                    Hit(Cells(r).Height(54).Background(() => Selection == r ? Tint : ClearFill),
                        () => Selection = r).AccessibleName(Display(r.Name)).TestId("native-row"))
                    .ItemExtent(54).Grow().Enabled(() => !Pending).TestId("native-list"),
                    () => Center(Text(() => Pending ? Words.Filtering :
                        Search == "" ? Words.NoResourcesInScope : Words.NoMatchingResources))),
                Show(() => Total > Inventory.PageSize, () => Row(
                    Button(Words.PreviousPage, () => SetRows(Start - Inventory.PageSize)).Enabled(() => Start > 0),
                    Text(() => $"{Start + 1} – {Start + PageRows.Length} / {Total}"),
                    Button(Words.NextPage, () => SetRows(Start + Inventory.PageSize)).Enabled(() => Start + PageRows.Length < Total)
                        .TestId("native-next")).Gap(10).AlignItems(Align.Center).Padding(12, 6).Enabled(() => !Pending)))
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
            return Row(ScrollView(Column(Link(null), Column(snapshot.Tables.Select(t => Link(t)).ToArray()).Gap(2))
                    .Padding(6).Gap(5)).Width(180).Background(Side), VRule(),
                Show(() => Selection == null || window.Size.Width >= 1080,
                    () => Dynamic(() => Current is { } table ? Table(table) : Overview())),
                Dynamic(() => Selection is { } selected ? Row(VRule(), new NativeDetails(session, selected,
                    () => Live && Selection == selected, () => Selection = null, shell).Grow())
                    .Width(() => window.Size.Width >= 1080 ? 360 : window.Size.Width - 237) : Row()))
                .Grow().Shortcut(new(Key.Escape), () => { if (Selection != null) Selection = null; else SelectSheet(null); });
        }
    }
}
