using Forehold.Application;
using Forehold.Clusters;
using Forehold.Connections;
using Forehold.Desktop.Cluster;
using Forehold.Diagnostics;
using Fuju.Terminal;
using Xunit;

namespace Forehold.Desktop.Tests.ClusterUI;

public sealed partial class Interactions
{
    sealed partial class Fixture(SessionLease lease) : IClusterIO
    {
        public SessionLease Lease => lease;
        public int Reads, Tails, Resolves, Starts, Stops, Confirms;
        public Func<Reference, uint, Reply>? Resolve;
        public (Choice Target, uint Local)? Started;
        public Task<Reply>? StartReply;
        public Func<Request, Task<Reply>>? Respond;
        public State State = State.Ok;

        public Task<Reply> ReadAsync(Request request)
        {
            Reads++;
            if (Respond != null) return Respond(request);
            var result = new Reply { State = State };
            if (State == State.Ok)
            {
                for (int i = 0; i < (request.Resource == "pods" ? 32768 : 1); ++i)
                    result.Rows.Add(new Row
                    {
                        Name = $"test-{i:D5}", Uid = $"uid-{i}", Revision = "12", Namespace = "demo",
                        Phase = i % 2 == 0 ? "Running" : "Pending", Node = $"node-{i % 10}",
                        Containers = { new Container { Name = "main", Restarts = 1, Ready = true, Image = "app:v1" } }
                    });
            }
            return Task.FromResult(result);
        }

        public Task<(State, LogEntry?)> LogsAsync(PodSnapshot snapshot, bool previous)
        {
            Tails++;
            if (State != State.Ok) return Task.FromResult<(State, LogEntry?)>((State, null));
            var text = previous ? "expired\nsecret: hidden\n" + string.Concat(Enumerable.Repeat("earlier output\n", 1998)) + "尾部 🌏"
                : "current output\n尾部 current";
            return Task.FromResult<(State, LogEntry?)>((State.Ok, new(snapshot.Overview.Evidence.Source,
                DateTimeOffset.UtcNow, null, Channel.Combined, text, null)));
        }

        public Task<Reply> PreviewAsync(Reference source, int replicas) => Task.FromResult(new Reply
        {
            State = State.Ok, Plan = new ScalePlan
            {
                Target = source, Revision = "12", Before = 1, Requested = replicas, Server = replicas,
                ExpiresUnixMs = DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds(), Token = "single"
            }
        });

        public Task<Reply> ConfirmAsync(string ticket, bool zero)
        {
            Assert.True(zero);
            Assert.Equal("single", ticket);
            Confirms++;
            return Task.FromResult(new Reply { State = State.Uncertain });
        }

        public Task<Reply> ResolveAsync(Reference source, uint port)
        {
            Resolves++;
            return Task.FromResult(Resolve?.Invoke(source, port) ?? new Reply
            {
                State = State.Ok, Choices = { new Choice { Source = source, Port = port, Pod = source, Remote = port } }
            });
        }

        public Task<Reply> StartAsync(Choice choice, uint local)
        {
            Starts++;
            Started = (choice, local);
            return StartReply ?? Task.FromResult(new Reply
            {
                State = State.Ok, Token = "stop", Address = "127.0.0.1", LocalPort = local == 0 ? 21456 : local
            });
        }

        public Task<Reply> StopAsync(string ticket)
        {
            Assert.Equal("stop", ticket);
            Stops++;
            return Task.FromResult(new Reply { State = State.Stopped });
        }
    }

    [Theory]
    [InlineData("Secret")]
    [InlineData("ConfigMap")]
    public void OnlySecretsRequireReveal(string kind)
    {
        using var session = new Session();
        var io = Transport(session);
        io.Respond = _ => Task.FromResult(new Reply { State = State.Ok, Rows = { new Row {
            Name = "credentials", Namespace = "demo", Uid = "uid", Revision = "1",
            RawJson = """{"data":{"token":"MTIz"},"stringData":{"password":"session-key"}}"""
        } } });
        using var ui = Mount(out var shell);
        shell.ActivateBrowser(ClusterBrowser.CreateDirect(io), "demo");
        ui.RunUntilIdle();
        ChooseKind(ui, kind);
        Wait(ui, () => !shell.Loading && !shell.Filtering);
        ui.Click(ui.FindByText("credentials"));
        if (kind == "Secret")
        {
            Assert.Empty(ui.FindAllContainingText("session-key"));
            Assert.Empty(ui.FindAllContainingText("MTIz"));
            ui.Click("secret-toggle");
        }
        else ui.Expect("secret-toggle").IsAbsent();
        ui.FindByText("MTIz");
        ui.FindByText("session-key");
        if (kind == "Secret")
        {
            ui.Click("secret-toggle");
            Assert.Empty(ui.FindAllContainingText("session-key"));
        }
    }

    [Fact]
    public void SecretMetadataRequiresExplicitUidBoundReveal()
    {
        using var session = new Session();
        var io = Transport(session);
        var requests = new List<Request>();
        io.Respond = call =>
        {
            requests.Add(call);
            var row = Item("credentials");
            row.Uid = "credentials-uid";
            if (call.Operation == Operation.Detail)
                row.RawJson = """{"data":{"token":"MTIz"}}""";
            return Task.FromResult(Rows(row));
        };
        using var ui = Mount(out var s);
        s.ActivateBrowser(ClusterBrowser.CreateDirect(io), "demo");
        ui.RunUntilIdle();
        ChooseKind(ui, "Secret");
        Idle(ui, s);
        ui.Click(ui.FindByText("credentials"));
        Assert.Single(requests);
        ui.Click("secret-toggle");
        Wait(ui, () => !s.Inspecting);
        Assert.Equal(2, requests.Count);
        Assert.Equal((Operation.Detail, "credentials-uid"), (requests[^1].Operation, requests[^1].Uid));
        ui.FindByText("MTIz");
        ui.Click("related-Owners");
        ui.Click("related-Facts");
        Assert.Empty(ui.FindAllContainingText("MTIz"));
        Assert.Equal(2, requests.Count);
    }

    [Fact]
    public void LargeListLocalFilterLogForwardAndScale()
    {
        var profile = Profile.ForTarget(new KubeconfigTarget(), Path.Combine(dir.FullName, "fixture"), "dev-east");
        Files.Change(null, profile);
        var socket = Profile.ForTarget(new SocketTarget(SocketKind.Docker), Path.Combine(dir.FullName, "never.sock"));
        Files.Change(null, socket);
        using var session = new Session();
        var io = new Fixture(session.Activate(profile, "fixture", "dev-east", "pin", false));
        using var ui = Mount(out var s);
        s.ActivateBrowser(ClusterBrowser.CreateDirect(io, TimeProvider.System), "");
        ui.RunUntilIdle();
        ui.PressShortcut('k');
        ui.Type("command-query", "Deployment");
        ui.ExpectText("Deployment").IsVisible();
        Assert.Equal(0, io.Reads);
        ui.Press(Fuju.Key.Escape);
        ui.Click("nav-Pod");
        Wait(ui, () => !s.NamespaceBusy);
        Assert.Equal(1, io.Reads);
        ui.Type("namespace-input", "demo");
        ui.Click("use-ns");
        Wait(ui, () => !s.Loading && !s.Filtering);
        Assert.Equal(32768, s.Count);
        Assert.InRange(ui.FindAll(n => n.TestIdentifier == "k-name").Count, 2, 60);
        Assert.NotEmpty(ui.FindAllContainingText(Expected("Pending", "等待中")));
        Shot(ui, "pods");
        ui.Click(ui.FindByText(Expected("Restarts", "重启")));
        Wait(ui, () => !s.Filtering);
        ui.Type("k-filter", "29000");
        Wait(ui, () => !s.Filtering);
        Assert.Single(s.KPage);
        ui.Click(ui.FindByText("test-29000"));
        ui.Click("back");
        Assert.Null(s.CurrentItem);
        ui.Click("forward");
        Assert.NotNull(s.CurrentItem);
        Assert.Equal(2, io.Reads);
        ui.Click("k-Logs");
        ui.Click("previous-log");
        Wait(ui, () => !s.Inspecting);
        Assert.Contains("secret: hidden", s.LogResult!.Value!.Entry.Text);
        Assert.Equal(1, io.Tails);
        Assert.InRange(ui.FindAll<TerminalRowsNode>().Count(line => TerminalRow.Join(line.Rows).Contains("earlier output")), 1, 100);
        Shot(ui, "logs");
        ui.Window.Resize(new Fuju.Size(800, 560), 1);
        ui.RunUntilIdle();
        ui.Expect("k-table").IsAbsent();
        var log = ui.Find<LogView>();
        var detail = ui.FindByTestId("k-detail").BoundsInWindow;
        ui.Type("log-filter", "x");
        ui.RunAnimations();
        Assert.Equal(0, log.MatchCount);
        ui.ExpectText(Fuju.Editor.EditorStrings.Current.NoResults).IsVisible();
        Assert.True(log.BoundsInWindow.Intersect(detail).Height >= 80);
        ui.Press(Fuju.Key.Backspace);
        ui.Type("log-filter", "尾部");
        ui.RunAnimations();
        Assert.Equal(1, log.MatchCount);
        ui.ExpectText(UiText.Words.LogsTruncated).IsVisible();
        ui.Click("log-select");
        ui.Click("log-copy");
        Assert.Equal("尾部 🌏", ui.Platform.TestClipboard.Text);
        Assert.Equal(2, io.Reads);
        Assert.Equal(1, io.Tails);
        Assert.True(log.Bounds.Height >= 80);
        Shot(ui, "narrow");
        ui.Click("log-back");
        Assert.False(log.Selection.HasSelection);
        Assert.Equal(1, io.Tails);
        ui.Click("current-log");
        Wait(ui, () => !s.Inspecting);
        var current = ui.Find<LogView>();
        Assert.False(current.Selection.HasSelection);
        Assert.Equal("尾部", current.Filter);
        ui.Click("log-select");
        ui.Click("log-copy");
        Assert.Equal("尾部 current", ui.Platform.TestClipboard.Text);
        Assert.Equal(2, io.Tails);
        var prior = s.LogResult!;
        io.State = State.Throttled;
        ui.Click("log-refresh");
        Wait(ui, () => !s.Inspecting);
        Assert.True(ui.Find<LogView>().BoundsInWindow.Intersect(detail).Height >= 80);
        Assert.True(s.LogResult!.IsStale);
        Assert.Same(prior.Value, s.LogResult.Value);
        Assert.NotEmpty(s.DetailError);
        Assert.False(ui.Find<LogView>().Selection.HasSelection);
        Assert.NotEmpty(ui.FindAllContainingText(UiText.Words.Stale));
        Assert.Equal(3, io.Tails);
        Assert.Equal(2, io.Reads);
        io.State = State.Ok;
        ui.Window.Resize(new Fuju.Size(1320, 820), 1);
        ui.RunUntilIdle();
        ui.Click("k-Forward");
        ui.ExpectText(UiText.Words.LoopbackWarning).IsVisible();
        ui.Type("parameter", "8080");
        ui.Click("preview-action");
        Wait(ui, () => !s.Inspecting);
        Shot(ui, "forward");
        ui.Click("start-forward");
        Wait(ui, () => !s.Dispatching);
        Assert.Equal(21456u, Assert.Single(s.Forwards).LocalPort);
        Assert.Equal(("uid-29000", 0u), (io.Started!.Value.Target.Pod.Uid, io.Started.Value.Local));
        Assert.Equal((2, 1, 1), (io.Reads, io.Resolves, io.Starts));
        ui.Click("nav-Deployment");
        Wait(ui, () => !s.Loading && !s.Filtering);
        ui.Click("stop-forward");
        Wait(ui, () => s.Forwards.Length == 0);
        Assert.Equal(1, io.Stops);
        ui.Click(ui.FindByText("test-00000"));
        ui.Click("k-Scale");
        ui.Type("parameter", "0");
        ui.Click("preview-action");
        Wait(ui, () => !s.Inspecting);
        Assert.Equal(0, io.Confirms);
        ui.ExpectText(Expected("Dry Run", "预演扩缩容")).IsVisible();
        Shot(ui, "scale");
        ui.Click("zero");
        ui.Click("submit");
        Wait(ui, () => !s.Dispatching);
        Assert.Equal(1, io.Confirms);
        Assert.Contains(Expected("Unknown", "未知"), s.Notice);
        Assert.False(s.Snapshot!.IsCurrent);
        ui.Click("k-refresh");
        Wait(ui, () => !s.Loading && !s.Filtering);
        io.State = State.Throttled;
        ui.Click("k-refresh");
        Wait(ui, () => !s.Loading && !s.Filtering);
        Assert.True(s.Snapshot!.IsStale);
        Assert.Single(s.KPage);
        Shot(ui, "stale");
        io.State = State.Unauthorized;
        ui.Click("namespace");
        ui.Click("all-ns");
        Wait(ui, () => !s.Loading && !s.Filtering);
        Assert.Null(s.Browser);
        Assert.Empty(s.KPage);
    }
}
