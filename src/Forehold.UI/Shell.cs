using Forehold.Application;
using Forehold.Connections;
using Forehold.Hosting;
using Forehold.Runtime;

namespace Forehold.Desktop;

internal enum Surface { Workspace, Settings, Commands }

internal sealed partial class Shell(DesktopFiles files, Func<HttpMessageHandler>? fixture, Appearance? startup, string? systemLanguage = null) : Component
{
    readonly TaskRegistry tasks = new(historyLimit: 0);
    int activityPosted;
    DesktopSlot? slot;
    readonly List<Task> retiring = [];
    CancellationTokenSource? opening, reading, filtering, inspecting;
    Inventory? containers;
    internal Profile[] Profiles => Environments.Where(IsEngineSocket).ToArray();
    [State] internal partial Profile[] Environments { get; set; } = [];
    [State] internal partial Profile? Target { get; set; }
    [State] internal partial EngineSession? Engine { get; set; }
    [State] internal partial bool Connecting { get; set; }
    [State] internal partial bool Loading { get; set; }
    [State] internal partial bool Ready { get; set; }
    [State] internal partial bool Saving { get; set; }
    [State] internal partial string Error { get; set; } = "";
    [State] internal partial string Notice { get; set; } = "";
    [State] internal partial Surface Screen { get; set; }
    [State] internal partial Appearance Options { get; set; } = new();
    [State] internal partial Section Area { get; set; }
    [State] internal partial Inventory? Data { get; set; }
    [State] internal partial ResourceRow[] Page { get; set; } = [];
    [State] internal partial int Count { get; set; }
    [State] internal partial int Offset { get; set; }
    [State] internal partial string Query { get; set; } = "";
    [State] internal partial bool Running { get; set; }
    [State] internal partial TableViewSort Sort { get; set; } = TableViewSort.None;
    [State] internal partial bool Filtering { get; set; }
    [State] internal partial bool Dock { get; set; }
    [State] internal partial TaskSnapshot[] Activities { get; set; } = [];
    ResourceRow[] filtered = [];
    readonly List<Section> history = [Section.Containers];
    [State] internal partial int Position { get; set; }
    [State] internal partial int Last { get; set; }

    static bool IsEngineSocket(Profile p) => p.Target is SocketTarget { Kind: SocketKind.Docker or SocketKind.Podman };
    static bool Supported(Profile p) => p.Target is KubeconfigTarget || IsEngineSocket(p) || IsNative(p) || ReviewedEngine(p);
    SessionLease? ActivityLease => Engine?.Lease ?? Browser?.Lease ?? NativeLease;

    string Describe(Exception e) => e switch
    {
        UnauthorizedAccessException or HttpRequestException { StatusCode: System.Net.HttpStatusCode.Forbidden
            or System.Net.HttpStatusCode.Unauthorized } => Words.AccessDenied,
        NotSupportedException => Words.EngineIncompatible,
        InventoryTooLargeException => Words.InventoryTooLarge,
        OperationCanceledException or TimeoutException => Words.CanceledOrTimedOut,
        HttpRequestException { StatusCode: { } status } => Words.HttpError((int)status),
#if !FOREHOLD_WEB
        HttpRequestException or IOException when Target is { } profile && ReviewedEngine(profile) =>
            EngineText("Cannot read engine. Check endpoint, permissions and service status.",
                "无法读取引擎，请核对端点、权限和服务状态。"),
#endif
        HttpRequestException or IOException => Words.EngineUnavailable,
        InvalidOperationException => Words.InstanceChanged,
        _ => Words.ResponseUnverified
    };

    async Task Initialize()
    {
        var token = Unmounted;
        try
        {
            var (all, preferences) = await Task.Run(() => (files.Load().Where(Supported).ToArray(), startup ?? files.Preferences()));
            if (token.IsCancellationRequested) return;
            Environments = all;
            Target = all.FirstOrDefault();
            SetAppearance(preferences);
            Notice = "";
            Ready = true;
        }
        catch { if (!token.IsCancellationRequested) Notice = Words.SettingsReadFailed; }
    }

    static void Cancel(ref CancellationTokenSource? source)
    {
        var old = source;
        source = null;
        if (old != null) _ = old.CancelAsync();
    }

    static async Task Retire(DesktopSlot old)
    {
        try
        {
            if (old.Current is { } lease) await old.DisconnectAsync(lease).ConfigureAwait(false);
        }
        finally { await old.DisposeAsync().ConfigureAwait(false); }
    }

    async Task Observe(Task cleanup)
    {
        try { await cleanup; }
        catch { if (IsMounted) Notice = Words.PreviousSessionCleanupFailed; }
        finally { retiring.Remove(cleanup); }
    }

    void DisconnectActive()
    {
        if (IsActiveWorkspace) Disconnect();
    }

    void Disconnect()
    {
        ReleaseNative();
        CloseLogs();
        ReleaseCluster();
        Cancel(ref opening);
        Connecting = false;
        Engine = null;
        if (slot is { } old)
        {
            slot = null;
            var cleanup = Retire(old);
            retiring.Add(cleanup);
            _ = Observe(cleanup);
        }
        containers = null;
        Clear();
        Activities = [];
        Dock = false;
        ResetHistory();
    }

    protected override void OnUnmount()
    {
        StopCollection();
        tasks.ActiveChanged -= ActivitiesChanged;
        if (!retired) _ = RetireWorkspaceAsync();
        base.OnUnmount();
    }

    internal Task<bool> CloseAsync() => family?.CloseAsync() ?? CloseOnUI(uiContext, async () =>
    {
        if (!IsMounted || BlocksTabChange || !await ApproveStop([this])) return false;
        return await RetireWorkspaceAsync();
    });

    void Choose(Profile profile)
    {
        if (!IsActiveWorkspace || Saving || Dispatching || !Environments.Contains(profile)) return;
        if (profile != Target && profile.Target is KubeconfigTarget && Target?.Target is KubeconfigTarget &&
            family != null)
        {
            // A rail switch leaves the old cluster mounted. Keep each cluster's
            // approvals, selection and watch checkpoint in its own workspace.
            var existing = LiveWorkspaces.FirstOrDefault(s => s.Target == profile && s.Browser != null)
                ?? LiveWorkspaces.FirstOrDefault(s => s.Target == profile);
            if (existing != null)
            {
                if (ActivateWorkspace(existing)) existing.Screen = Surface.Workspace;
                return;
            }
            if (Browser != null)
            {
                if (family.CanOpen) family.Open(this, profile);
                else if (family.CanChange) Notice = LocalText("Close a workspace to open another cluster.",
                    "请先关闭一个工作区，再打开其他集群。");
                return;
            }
        }
        if (profile != Target && Forwards.Length > 0)
        {
            _ = ConfirmSwitch(profile);
            return;
        }
        if (profile != Target) Disconnect();
        Target = profile;
        Screen = Surface.Workspace;
    }

    async Task ConfirmSwitch(Profile? profile = null)
    {
        if (!IsActiveWorkspace || Saving || Dispatching) return;
        var current = Target;
        Saving = true;
        try
        {
            if (!await ApproveStop([this]) || !IsActiveWorkspace || Target != current ||
                profile != null && !Environments.Contains(profile)) return;
            Disconnect();
            if (profile != null) Target = profile;
            Screen = Surface.Workspace;
        }
        finally { Saving = false; }
    }

    async Task Connect()
    {
#if FOREHOLD_WEB
        if (Target is { } remote && ReviewedEngine(remote))
        {
            var review = new Application.EngineReview(remote);
            await OpenSession(remote, (owner, token) => owner.SocketAsync(remote, review.Kind, token, fixture));
            return;
        }
#endif
        if (Target is not { Target: SocketTarget socket } profile || !IsEngineSocket(profile)) return;
        var kind = socket.Kind switch
        {
            SocketKind.Docker => EngineKind.Docker,
            SocketKind.Podman => EngineKind.Podman,
            _ => throw new InvalidOperationException()
        };
        await OpenSession(profile, (owner, token) => owner.SocketAsync(profile, kind, token, fixture));
    }

    async Task OpenSession(Profile profile, Func<DesktopSlot, CancellationToken, Task<EngineSession>> open)
    {
        if (!IsActiveWorkspace || Saving || Connecting || Engine != null || Screen != Surface.Workspace ||
            Target != profile || !Environments.Contains(profile)) return;
        Disconnect();
        var owner = slot = new(tasks);
        using var request = opening = new();
        Connecting = true;
        try
        {
            var session = await Task.Run(() => open(owner, request.Token), request.Token);
            if (slot != owner || request != opening) return;
            session.Lease.ThrowIfExpired();
            Engine = session;
        }
        catch (Exception e)
        {
            if (owner == slot) { Disconnect(); Error = Describe(e); }
            return;
        }
        finally
        {
            if (opening == request) { opening = null; Connecting = false; }
        }
        await LoadInventory(reuse: false);
    }

    void ResetHistory()
    {
        history.Clear();
        history.Add(Area = Section.Containers);
        Position = Last = 0;
    }

    void Navigate(Section section, bool remember = true)
    {
        if (!IsActiveWorkspace || Saving || Engine == null) return;
        Screen = Surface.Workspace;
        if (Area == section) return;
        if (remember)
        {
            history.RemoveRange(Position + 1, history.Count - Position - 1);
            history.Add(section);
            if (history.Count > 64) history.RemoveAt(0);
            Position = Last = history.Count - 1;
        }
        Clear();
        Area = section;
        if (section is Section.Containers or Section.Overview && containers != null)
        {
            Data = containers;
            _ = Project();
        }
        else _ = LoadInventory(reuse: true);
    }

    void Travel(int delta)
    {
        if (!IsActiveWorkspace || Saving) return;
        if (Screen != Surface.Workspace) { Screen = Surface.Workspace; return; }
        if (cluster != null || Browser != null) { ClusterTravel(delta); return; }
        if (delta < 0 && Selected is { } selected)
        {
            CloseDetail();
            ForwardRow = selected;
            return;
        }
        if (delta > 0 && ForwardRow is { } next)
        {
            Select(next);
            return;
        }
        if (Position + delta >= 0 && Position + delta < history.Count)
            Navigate(history[Position += delta], false);
    }

    void Clear(bool reset = true)
    {
        Cancel(ref reading);
        Cancel(ref filtering);
        CloseDetail();
        Loading = Filtering = false;
        Data = null;
        filtered = Page = [];
        Count = Offset = 0;
        Error = "";
        if (!reset) return;
        Query = "";
        Running = false;
        Sort = TableViewSort.None;
    }

    void ActivitiesChanged()
    {
        if (Interlocked.Exchange(ref activityPosted, 1) != 0) return;
        window.Post(() =>
        {
            Volatile.Write(ref activityPosted, 0);
            if (IsMounted && !retired) UpdateTasks();
        });
    }

    void UpdateTasks()
    {
        TaskSnapshot[] current = ActivityLease is { Lifetime.IsCancellationRequested: false } lease
            ? [.. tasks.Snapshot().Where(t => t.Generation == lease.Generation && t.ProfileId == lease.ProfileId &&
                t.State is Outcome.Running or Outcome.CancelRequested)] : [];
        if (!current.AsSpan().SequenceEqual(Activities)) Activities = current;
    }

    Task Refresh() => IsActiveWorkspace ? LoadInventory(reuse: false) : Task.CompletedTask;

    async Task LoadInventory(bool reuse)
    {
        if (Engine is not { } engine || Loading) return;
        Clear(false);
        var section = Area;
        if (!reuse && section is Section.Containers or Section.Projects or Section.Overview) containers = null;
        var cache = containers;
        using var request = reading = new();
        Loading = true;
        try
        {
            var data = await Task.Run(() => Inventory.Read(engine, section, cache, request.Token));
            if (reading != request || Engine != engine) return;
            engine.Lease.ThrowIfExpired();
            Data = data;
            if (section is Section.Containers or Section.Overview) containers = data;
            if (section == Section.Projects) containers = data.Source;
            _ = Project();
        }
        catch (Exception e) { if (reading == request) Error = Describe(e); }
        finally
        {
            if (reading == request) { reading = null; Loading = false; UpdateTasks(); }
        }
    }

    async Task Project(bool delay = false, ResourceRow? member = null)
    {
        if (Data is not { } data || Engine is not { } engine) return;
        Cancel(ref filtering);
        if (Area == Section.Overview)
        {
            Count = data.Rows.Length;
            return;
        }
        using var request = filtering = new();
        var (query, sort, section, running) = (Query, Sort, Area, Running);
        Filtering = true;
        try
        {
            if (delay) await Task.Delay(140, request.Token);
            var result = await Task.Run(() => data.Filter(query, sort, section, running, request.Token));
            if (request != filtering || Engine != engine) return;
            engine.Lease.ThrowIfExpired();
            filtered = result;
            Count = result.Length;
            SetPage(0);
            if (member != null) Select(member);
        }
        catch (Exception e) { if (request == filtering) Error = Describe(e); }
        finally { if (request == filtering) { filtering = null; Filtering = false; } }
    }

    void SetPage(int start)
    {
        CloseDetail();
        Offset = start;
        Page = filtered.Length <= Inventory.PageSize ? filtered :
            filtered[start..Math.Min(start + Inventory.PageSize, filtered.Length)];
    }
}
