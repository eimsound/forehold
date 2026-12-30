using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text;
using Forehold.Connections;
using Forehold.Runtime;
using Fuju;
using Fuju.Testing;
using Xunit;

namespace Forehold.Desktop.Tests.LiveLogs;

[Collection(nameof(DesktopScreenshotCollection))]
public sealed class StreamingTests : IDisposable
{
    readonly DirectoryInfo dir = Directory.CreateTempSubdirectory("live-");
    readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
    readonly ConcurrentQueue<string> requests = new();
    readonly TaskCompletionSource burst = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TaskCompletionSource eof = new(TaskCreationOptions.RunContinuationsAsynchronously);
    volatile string identity = "fixture", state = "running", start = "2026-01-01T00:00:00Z";
    bool multiplex, flood, replaceOnOpen;
    int closed;
    Socket listener = null!;
    Task? server;
    string PathName => Path.Combine(dir.FullName, "fixture.sock");
    string[] Follows => requests.Where(x => x.Contains("follow=true")).ToArray();

    public void Dispose()
    {
        timeout.Cancel();
        try { server?.GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { }
        listener?.Dispose();
        timeout.Dispose();
        dir.Delete(true);
    }

    async Task Serve(CancellationToken ct)
    {
        var pending = new List<Task>();
        try
        {
            while (true) pending.Add(Respond(await listener.AcceptAsync(ct), ct));
        }
        finally { await Task.WhenAll(pending); }
    }

    async Task Respond(Socket socket, CancellationToken ct)
    {
        using var stream = new NetworkStream(socket, true);
        using var reader = new StreamReader(stream);
        try
        {
            if (await reader.ReadLineAsync(ct) is not { } line) return;
            while (await reader.ReadLineAsync(ct) is { Length: > 0 }) { }
            requests.Enqueue(line);
            var path = line.Split(' ')[1];
            var id = path.Split('/').ElementAtOrDefault(3);
            const string header = "HTTP/1.1 200 OK\r\nConnection: close\r\n";
            if (path.EndsWith("/logs?stdout=true&stderr=true&follow=true&tail=0"))
            {
                try
                {
                    if (replaceOnOpen) start = "2026-01-03T00:00:00Z";
                    if (multiplex)
                    {
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(header + "\r\n"), ct);
                        async Task Frame(byte channel, byte[] payload)
                        {
                            var data = new byte[8 + payload.Length];
                            data[0] = channel;
                            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(4), payload.Length);
                            payload.CopyTo(data, 8);
                            await stream.WriteAsync(data, ct);
                        }
                        await Frame(1, "-----BE"u8.ToArray());
                        await Frame(2, "to"u8.ToArray());
                        await Frame(1, "GIN KEY-----\nhidden\n"u8.ToArray());
                        await Frame(2, "ken=hidden\nother\n"u8.ToArray());
                        await Frame(1, "-----END KEY-----\n"u8.ToArray());
                        await Frame(1, [0xfe, .. "hidden\n"u8]);
                        await Frame(1, [0xf0, 0x9f]);
                        await Frame(1, [0x8c, 0x8d, 10]);
                        return;
                    }
                    await stream.WriteAsync(Encoding.UTF8.GetBytes(header + "\r\nready 🌍\npassw"), ct);
                    var disconnect = stream.ReadAsync(new byte[1], ct).AsTask();
                    if (await Task.WhenAny(disconnect, burst.Task) == disconnect) return;
                    await stream.WriteAsync(Encoding.UTF8.GetBytes("ord: hidden\nnext\n"), ct);
                    if (flood)
                        await stream.WriteAsync(Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, 5000).Select(i => $"row {i}\n"))), ct);
                    if (await Task.WhenAny(disconnect, eof.Task) == disconnect) return;
                    await stream.WriteAsync("last"u8.ToArray(), ct);
                }
                finally { Interlocked.Increment(ref closed); }
                return;
            }
            string body = path switch
            {
                "/_ping" => "",
                "/version" => """{"ApiVersion":"1.45"}""",
                "/v1.45/info" => $$"""{"ID":"{{(requests.Count(r => r.Contains("/info")) == 1 ? "fixture" : identity)}}"}""",
                "/v1.45/containers/json?all=true" => "[" + string.Join(",", Enumerable.Range(1, 6).Select(i => $$$"""
                    {"Id":"{{{i.ToString("x64")}}}","Names":["/api-{{{i}}}"],"State":"running",
                    "Labels":{"com.docker.compose.project":"store","com.docker.compose.service":"api"}}
                    """)) + "]",
                _ when path.EndsWith("/json") => $$$"""
                    {"Id":"{{{id}}}","Config":{"Tty":{{{(multiplex ? "false" : "true")}}}},"State":{"Status":"{{{state}}}","Running":true,"StartedAt":"{{{start}}}"}}
                    """,
                _ when path.Contains("/logs?") => multiplex ? "" : "snapshot\n",
                _ => throw new InvalidDataException(path)
            };
            await stream.WriteAsync(Encoding.ASCII.GetBytes(header + $"Content-Length: {body.Length}\r\n\r\n{body}"), ct);
        }
        catch (IOException) { }
    }

    UITest Mount(out Shell shell, bool project = false)
    {
        listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(PathName));
        listener.Listen();
        server = Task.Run(() => Serve(timeout.Token));
        var files = new DesktopFiles(dir.FullName);
        files.Change(null, Profile.ForTarget(new SocketTarget(SocketKind.Docker), PathName));
        var ui = UITest.Mount(TestWindow(files));
        var s = shell = ui.Find<Shell>();
        ui.RunUntil(() => s.Ready);
        ViewContainers(ui, s);
        ui.RunUntil(() => !s.Connecting && !s.Loading && !s.Filtering);
        Assert.Empty(s.Error);
        if (project)
        {
            ChooseSection(ui, Section.Projects);
            ui.RunUntil(() => !s.Loading && !s.Filtering);
            ui.Click(ui.FindByText("store"));
            ui.Click("open-log");
            foreach (var box in ui.FindAll(n => n.TestIdentifier == "pick-member").Take(4)) ui.Click(box);
            ui.Click("open-members");
        }
        else
        {
            ui.Click(ui.FindByText(s.Page.First(r => r.Container != null).Cells[0]));
            ui.Click("open-log");
        }
        ui.RunUntil(() => s.ActiveLog is { } t && !t.Busy.Value);
        Assert.Empty(s.ActiveLog!.Error.Value);
        ui.RunUntilIdle();
        Assert.Empty(Follows);
        Assert.DoesNotContain(requests, r => r.Contains("/info"));
        return ui;
    }

    static LiveLogFeed Follow(UITest ui, Shell.LogTab tab)
    {
        ui.Click("log-live");
        ui.RunUntil(() => tab.Live.Value != null);
        ui.RunAnimations();
        return tab.Live.Value!;
    }

    [Fact]
    public void OnlySnapshotTabsCanOfferLiveReview()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var ui = Mount(out var shell);
        var tab = shell.ActiveLog!;
        Assert.True(shell.CanReviewLive(tab));
        // A terminal can have the same lease and pinned member, but no snapshot.
        var terminal = new Shell.LogTab(tab.Lease, tab.Title, tab.Members);
        Assert.False(shell.CanReviewLive(terminal));
        var empty = new Shell.LogTab(tab.Lease, tab.Title, []);
        empty.Snapshot.Value = tab.Snapshot.Value;
        Assert.False(shell.CanReviewLive(empty));
        var oversized = new Shell.LogTab(tab.Lease, tab.Title, Enumerable.Repeat(tab.Members[0], 5).ToArray());
        oversized.Snapshot.Value = tab.Snapshot.Value;
        Assert.False(shell.CanReviewLive(oversized));
        var reads = requests.Count;
        ui.Click("workspace-open");
        ui.RunUntilIdle();
        var other = shell.LiveWorkspaces.Single(s => s.IsActiveWorkspace);
        ui.RunUntil(() => !other.Connecting && !other.Loading);
        Assert.False(shell.CanReviewLive(tab));
        ui.Press('l');
        ui.RunUntilIdle();
        Assert.Equal(reads + 3, requests.Count);
        Assert.Empty(Follows);
    }

    [Fact]
    public void HiddenWorkspaceCoalescesLiveLogUpdatesUntilReactivated()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var ui = Mount(out var shell);
        var tab = shell.ActiveLog!;
        var feed = Follow(ui, tab);
        ui.RunUntil(() => feed.View.Count == 1);
        var viewer = ui.Find<LogView>();
        var revision = feed.Revision.Value;
        var count = requests.Count;
        ui.Click("workspace-open");
        ui.RunUntilIdle();
        Assert.False(viewer.IsEffectivelyVisible);
        Assert.False(ui.Within(shell).FindByTestId("live-status").IsEffectivelyVisible);
        var other = shell.LiveWorkspaces.Single(s => s.IsActiveWorkspace);
        ui.RunUntil(() => !other.Connecting && !other.Loading);
        burst.SetResult();
        eof.SetResult();
        ui.RunUntil(() => tab.Ended.Value);
        ui.RunUntilIdle();
        Assert.Equal(revision, feed.Revision.Value);
        Assert.Equal(1, feed.View.Count);
        Assert.Null(other.ActiveLog);
        Assert.True(other.ActivateWorkspace(shell));
        ui.RunUntil(() => feed.View.Count == 5);
        Assert.Equal(revision + 1, feed.Revision.Value);
        Assert.Same(viewer, ui.Find<LogView>());
        Assert.True(viewer.IsEffectivelyVisible);
        Assert.Equal(count + 3, requests.Count);
    }

    [Fact]
    public void EvictionWhileFilteredKeepsOneMountedViewerAndShowsLoss()
    {
        if (!OperatingSystem.IsLinux()) return;
        flood = true;
        using var ui = Mount(out var shell);
        ui.Window.Resize(new Size(800, 560), 1);
        ui.RunUntilIdle();
        var tab = shell.ActiveLog!;
        var feed = Follow(ui, tab);
        ui.RunUntil(() => feed.View.Count == 1);
        var log = ui.Find<LogView>();
        ui.Type("dock-filter", "ready");
        ui.RunAnimations();
        ui.Click("dock-select");
        var calls = requests.Count;
        burst.SetResult();
        ui.RunUntil(() => feed.View.Evicted == 3003);
        ui.RunAnimations();
        Assert.False(log.IsSearching);
        Assert.Equal(0, log.MatchCount);
        Assert.False(log.Selection.HasSelection);
        Assert.True(log.IsMounted);
        Assert.NotEmpty(ui.FindAllContainingText("3003"));
        Assert.Contains("row 4999", feed.View.GetText(feed.View.KeyAt(1999)));
        Assert.Equal(calls, requests.Count);
        CloseTab(ui, ui.FindByTestId("log-tab"));
        ui.RunUntil(() => Volatile.Read(ref closed) == 1);
    }

    [Fact]
    public void DockWarnsWhenOnlyPartOfTheSelectionSurvives()
    {
        if (!OperatingSystem.IsLinux()) return;
        flood = true;
        using var ui = Mount(out var shell);
        var feed = Follow(ui, shell.ActiveLog!);
        burst.SetResult();
        ui.RunUntil(() => feed.View.Evicted == 3003);
        ui.Click("dock-select");
        eof.SetResult();
        ui.RunUntil(() => feed.Ended == 1);
        string warning = Expected("Selection trimmed", "选区已裁剪");
        ui.ExpectText(warning).IsVisible();
        ui.Click("dock-select");
        Assert.Empty(ui.FindAllContainingText(warning));
    }

    [Fact]
    public void ReplacementDuringOpenNeverPublishesBufferedBytes()
    {
        if (!OperatingSystem.IsLinux()) return;
        replaceOnOpen = true;
        using var ui = Mount(out var shell);
        var tab = shell.ActiveLog!;
        var feed = Follow(ui, tab);
        ui.RunUntil(() => tab.Ended.Value && feed.Failed == 1);
        Assert.Single(Follows);
        Assert.Equal(1, feed.View.Count);
        Assert.DoesNotContain("ready", feed.View.GetText(feed.View.KeyAt(0)));
    }

    [Fact]
    public void MultiplexedUtf8AndSplitSecretsUseIndependentChannels()
    {
        if (!OperatingSystem.IsLinux()) return;
        multiplex = true;
        using var ui = Mount(out var shell);
        var tab = shell.ActiveLog!;
        var feed = Follow(ui, tab);
        ui.RunUntil(() => feed.Ended == 1);
        Assert.Equal(0, feed.Failed);
        var rows = Enumerable.Range(0, feed.View.Count).Select(i => feed.View.GetText(feed.View.KeyAt(i))).ToArray();
        Assert.Contains(rows, r => r.Contains("[Stderr]  other"));
        Assert.Contains(rows, r => r.Contains("[Stdout]  🌍"));
        Assert.Contains(rows, r => r.Contains("hidden"));
        Assert.Contains(rows, r => r.Contains("-----BEGIN KEY-----"));
    }

    [Fact]
    public void RealFollowRetainsViewerAcrossBatchesTabsAndEof()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var ui = Mount(out var shell);
        var tab = shell.ActiveLog!;
        ui.Click("dock-follow");
        ui.Type("dock-filter", "next");
        var feed = Follow(ui, tab);
        ui.RunUntil(() => feed.View.Count == 1);
        var log = ui.Find<LogView>();
        Assert.False(log.IsFollowing);
        Assert.Equal("next", log.Query);
        Assert.Equal(0, log.MatchCount);
        ui.Click(ui.FindByText(shell.Page.Where(r => r.Container != null).ElementAt(1).Cells[0]));
        ui.Click("open-log");
        ui.RunUntil(() => shell.ActiveLog != tab && !shell.ActiveLog!.Busy.Value);
        burst.SetResult();
        eof.SetResult();
        ui.RunUntil(() => tab.Ended.Value);
        Assert.Equal(1, feed.View.Count);
        CloseTab(ui, ui.FindAll(n => n.TestIdentifier == "log-tab").Last());
        ui.RunUntil(() => feed.View.Count == 5 && log.MatchCount == 1);
        Assert.Same(tab, shell.ActiveLog);
        Assert.True(log.IsMounted);
        ui.Click("dock-only");
        ui.RunAnimations();
        ui.Click("dock-select");
        ui.Click("dock-copy");
        var text = ui.Platform.TestClipboard.Text;
        Assert.Contains("ready 🌍", text);
        Assert.Contains("hidden", text);
        Assert.Contains("last", text);
        Assert.DoesNotContain("snapshot", text);
        Assert.Single(Follows);
        CloseTab(ui, ui.FindByTestId("log-tab"));
        Assert.Equal(0, feed.View.Count);
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("close")]
    [InlineData("revoke")]
    public void FourExplicitMembersPauseAndCancelTogether(string how)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var ui = Mount(out var shell, true);
        var tab = shell.ActiveLog!;
        var feed = Follow(ui, tab);
        ui.RunUntil(() => feed.View.Count == 4);
        ui.Click("live-pause");
        Assert.True(feed.Paused);
        ui.Click("dock-follow");
        Assert.True(feed.Paused);
        ui.Click("live-pause");
        Assert.False(feed.Paused);
        burst.SetResult();
        ui.RunUntil(() => feed.View.Count >= 10);
        Assert.True(feed.HadPause);
        Assert.Equal(4, Follows.Length);
        foreach (var member in tab.Members)
        {
            Assert.Single(Follows, r => r.Contains(member.Source.WorkloadId));
            Assert.Contains(Enumerable.Range(0, 4), i => feed.View.GetText(feed.View.KeyAt(i)).Contains(member.Label));
        }
        if (how == "revoke") RetireOnlyWorkspace(ui);
        else ui.Click(how == "stop" ? "live-stop" : "logs-close");
        ui.RunUntil(() => Volatile.Read(ref closed) == 4 && feed.Completion.IsCompleted);
        if (how == "stop")
        {
            ui.RunUntil(() => tab.Ended.Value);
            Assert.True(feed.View.Count >= 10);
        }
        else ui.RunUntil(() => shell.LogTabs.Length == 0 && feed.View.Count == 0);
        Assert.Equal(4, Follows.Length);
        Assert.All(requests, r => Assert.True(r.StartsWith("GET ") || r.StartsWith("HEAD /_ping ")));
    }

    [Theory]
    [InlineData("exited")]
    [InlineData("identity")]
    [InlineData("fingerprint")]
    [InlineData("restart")]
    public void ReviewOrAttemptMismatchCannotOpenOrRetry(string change)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var ui = Mount(out var shell);
        var tab = shell.ActiveLog!;
        if (change == "exited") state = "exited";
        if (change == "identity") identity = "other";
        if (change == "restart") start = "2026-01-02T00:00:00Z";
        if (change == "fingerprint") File.Move(PathName, PathName + ".removed");
        ui.Click("log-live");
        ui.RunUntil(() => tab.Ended.Value || tab.Error.Value.Length > 0);
        Assert.Empty(Follows);
    }
}
