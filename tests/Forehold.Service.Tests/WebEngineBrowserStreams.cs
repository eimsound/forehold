using System.Net;
using System.Text.Json.Nodes;
using Forehold.Connections;
using Forehold.Diagnostics;
using Forehold.Hosting;
using Forehold.Runtime;
using Forehold.Service.Tests;
using Xunit;

namespace Forehold.Desktop
{
    public partial class WebEngineBrowserTests
    {
        static readonly string Container = new('a', 64), Code = new('D', 64);
        readonly string session = Guid.NewGuid().ToString();
        readonly List<(Guid Tab, string Route, JsonObject Body)> calls = [];
        string attempt = Container + "/2026-01-01T00:00:00.123456789Z";
        string state = "running";
        bool managed;
        string? scopes = """["follow","exec"]""";
        Action<JsonObject>? editReview;
        Func<Guid, bool, Task<JsonObject>> grant = (_, _) => throw new InvalidOperationException();
        string? reviewId;

        Task<JsonObject> Reply(Guid tab, string route, JsonObject body, CancellationToken ct)
        {
            calls.Add((tab, route, body));
            if (route == "close") return Task.FromResult(new JsonObject());
            if (route == "engine/open")
            {
                var open = new JsonObject { ["session"] = session, ["api"] = "1.47", ["actions"] = new JsonArray() };
                if (scopes != null) open["scopes"] = JsonNode.Parse(scopes);
                return Task.FromResult(open);
            }
            Assert.Equal(session, (string?)body["session"]);
            switch (route)
            {
                case "engine/containers":
                    return Task.FromResult(JsonNode.Parse($$"""
                        {"data":[{"Id":"{{Container}}","Names":[],"Ports":[],"State":"running","ManagedBy":{{(managed ? 1 : 0)}}}]}
                        """)!.AsObject());
                case "engine/overview":
                    return Task.FromResult(JsonNode.Parse($$$"""
                        {"data":{"Evidence":{"Source":{"Profile":"remote","Generation":"{{{session}}}",
                        "WorkloadId":"{{{Container}}}","ContainerInstanceId":"{{{attempt}}}" } },"State":"{{{state}}}" } }
                        """)!.AsObject());
                case "engine/exec-review":
                    Assert.Equal(3, body.Count);
                    Assert.Equal(attempt, (string?)body["attempt"]);
                    var result = new JsonObject
                    {
                        ["id"] = Container, ["attempt"] = attempt, ["shell"] = (string?)body["shell"],
                        ["identity"] = "docker/fixture", ["fingerprint"] = "unix/0/1/123",
                        ["review"] = reviewId = Guid.NewGuid().ToString(), ["confirmation"] = Code,
                        ["expires"] = DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds()
                    };
                    editReview?.Invoke(result);
                    return Task.FromResult(result);
                case "engine/discard":
                    ct.ThrowIfCancellationRequested();
                    Assert.Equal(2, body.Count);
                    Assert.Equal(reviewId, (string?)body["review"]);
                    break;
                case "engine/exec-confirm":
                    Assert.Equal(3, body.Count);
                    Assert.Equal(reviewId, (string?)body["review"]);
                    Assert.Equal(Code, (string?)body["confirmation"]);
                    return grant(tab, true);
                case "engine/follow":
                    Assert.Equal(2, body.Count);
                    Assert.Equal(attempt, (string?)body["attempt"]);
                    return grant(tab, false);
                case "engine/close": break;
                default: throw new InvalidOperationException();
            }
            return Task.FromResult(new JsonObject());
        }

        async Task<(EngineSession, Instance)> Select(DesktopSlot slot)
        {
            WebApi.Handler = Reply;
            var reader = await slot.SocketAsync(profile, EngineKind.Docker, default, null);
            var row = Assert.Single(await reader.ListAsync(default));
            return (reader, (await reader.OverviewAsync(row.Source, default)).Evidence.Source);
        }

        static async Task<string[]> Lines(EngineSession reader, Instance source) =>
            await reader.FollowLogsAsync(source).ToArrayAsync();

        [Theory]
        [InlineData(null, false, false)]
        [InlineData("{}", false, false)]
        [InlineData("""["exec",null]""", false, false)]
        [InlineData("""["EXEC","logs","start"]""", false, false)]
        [InlineData("""["follow","future"]""", true, false)]
        [InlineData("""["exec"]""", false, true)]
        public async Task OptionalScopesAreIndependent(string? value, bool follow, bool exec)
        {
            scopes = value;
            await using var slot = new DesktopSlot(tasks);
            var (reader, source) = await Select(slot);
            Assert.Equal(follow, reader.CanFollow);
            Assert.Equal(exec, reader.CanExec);
            Assert.False(reader.CanWrite);
            if (!follow) await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Lines(reader, source));
            if (!exec) await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                reader.ReviewExecAsync(source, ContainerShell.Sh, default));
            Assert.Equal(3, calls.Count);
        }

        [Fact]
        public async Task OnlyCurrentRunningAttemptCanStream()
        {
            await using var slot = new DesktopSlot(tasks);
            var (reader, source) = await Select(slot);
            var row = new Instance(source.Profile, source.Generation, Container, Container);
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => reader.ReviewExecAsync(source, (ContainerShell)10, default));
            foreach (var bad in new Instance[] { row, new("other", source.Generation, Container, attempt),
                new(source.Profile, Guid.NewGuid(), Container, attempt), new(source.Profile, source.Generation, Container, attempt + "x") })
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => Lines(reader, bad));
                await Assert.ThrowsAsync<InvalidOperationException>(() => reader.ReviewExecAsync(bad, ContainerShell.Sh, default));
            }
            var review = await reader.ReviewExecAsync(source, ContainerShell.Sh, default);
            attempt = Container + "/2026-01-02T00:00:00Z";
            var newer = (await reader.OverviewAsync(row, default)).Evidence.Source;
            await Assert.ThrowsAsync<InvalidOperationException>(() => reader.ConfirmExecAsync(review, true, default));
            Assert.Equal("engine/discard", calls.Last().Route);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Lines(reader, source));
            await reader.ListAsync(default);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Lines(reader, newer));
            state = "exited";
            await reader.OverviewAsync(row, default);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Lines(reader, newer));
            state = "running";
            managed = true;
            await reader.ListAsync(default);
            await reader.OverviewAsync(row, default);
            await reader.DiscardExecAsync(await reader.ReviewExecAsync(newer, ContainerShell.Sh, default));
            Assert.DoesNotContain(calls, c => c.Route is "engine/follow" or "engine/exec-confirm");
            Assert.Equal(2, calls.Count(c => c.Route == "engine/exec-review"));
        }

        [Theory]
        [InlineData("identity", "docker/hidden\u202e")]
        [InlineData("identity", "podman/private")]
        [InlineData("fingerprint", "unix/1/2/3\n")]
        [InlineData("id", "other")]
        [InlineData("attempt", "other")]
        [InlineData("shell", "/bin/bash")]
        [InlineData("confirmation", "hidden")]
        [InlineData("expires", null)]
        public async Task ReviewMustMatchAndBeSafe(string key, string? value)
        {
            await using var slot = new DesktopSlot(tasks);
            var (reader, source) = await Select(slot);
            editReview = data => data[key] = value == null ? JsonValue.Create(0L) : value;
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => reader.ReviewExecAsync(source, ContainerShell.Sh, default));
            Assert.DoesNotContain("hidden", error.ToString());
            Assert.Equal("engine/discard", calls.Last().Route);
        }

        [Fact]
        public async Task PodmanReviewPreservesEngineIdentity()
        {
            WebApi.Handler = Reply;
            await using var slot = new DesktopSlot(tasks);
            var target = Profile.ForTarget(new SocketTarget(SocketKind.Podman), "/fixture.sock");
            var reader = await slot.SocketAsync(target, EngineKind.Podman, default, null);
            var row = Assert.Single(await reader.ListAsync(default));
            var source = (await reader.OverviewAsync(row.Source, default)).Evidence.Source;
            var identity = "podman/host//var/lib/storage";
            editReview = data => data["identity"] = identity;
            var review = await reader.ReviewExecAsync(source, ContainerShell.Sh, default);
            Assert.Equal(identity, review.Identity);
            Assert.Equal("/bin/sh", review.Shell);
            await reader.DiscardExecAsync(review);
        }

        [Fact]
        public async Task CancelReturnedReviewDiscardsUsingFreshToken()
        {
            await using var slot = new DesktopSlot(tasks);
            var (reader, source) = await Select(slot);
            using var stop = new CancellationTokenSource();
            editReview = _ => stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.ReviewExecAsync(source, ContainerShell.Sh, stop.Token));
            Assert.Equal("engine/discard", calls.Last().Route);
            Assert.Equal(Outcome.Canceled, tasks.Snapshot().Last().State);
        }

        [Fact]
        public async Task SeparateApprovalIsBoundToReaderAndConsumedEvenOnRefusal()
        {
            await using var left = new DesktopSlot(tasks);
            await using var right = new DesktopSlot(new());
            var (a, source) = await Select(left);
            var (b, _) = await Select(right);
            var old = await a.ReviewExecAsync(source, ContainerShell.Sh, default);
            var review = await a.ReviewExecAsync(source, ContainerShell.Bash, default);
            Assert.Equal("/bin/bash", review.Shell);
            Assert.Same(source, review.Attempt);
            Assert.Equal("docker/fixture", review.Identity);
            Assert.Equal("unix/0/1/123", review.Fingerprint);
            Assert.DoesNotContain(Code, review.ToString());
            Assert.DoesNotContain(Code, string.Join(",", tasks.Snapshot().Select(t => t.Target)));
            Assert.Equal("engine/exec-review", calls.Last().Route);
            await Assert.ThrowsAsync<InvalidOperationException>(() => a.ConfirmExecAsync(old, true, default));
            await Assert.ThrowsAsync<InvalidOperationException>(() => b.ConfirmExecAsync(review, true, default));
            await Assert.ThrowsAsync<InvalidOperationException>(() => b.DiscardExecAsync(review));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => a.ConfirmExecAsync(review, false, default));
            await Assert.ThrowsAsync<InvalidOperationException>(() => a.ConfirmExecAsync(review, true, default));
            var discarded = await a.ReviewExecAsync(source, ContainerShell.Sh, default);
            await a.DiscardExecAsync(discarded);
            await Assert.ThrowsAsync<InvalidOperationException>(() => a.ConfirmExecAsync(discarded, true, default));
            Assert.DoesNotContain(calls, c => c.Route == "engine/exec-confirm");
            Assert.Equal([a.Channel.Tab, a.Channel.Tab], calls.Where(c => c.Route == "engine/discard").Select(c => c.Tab));
        }

        [Theory]
        [InlineData(401, typeof(UnauthorizedAccessException), Outcome.Rejected)]
        [InlineData(403, typeof(UnauthorizedAccessException), Outcome.Rejected)]
        [InlineData(409, typeof(InvalidOperationException), Outcome.Rejected)]
        [InlineData(502, typeof(InvalidDataException), Outcome.Unknown)]
        [InlineData(408, typeof(TimeoutException), Outcome.Unknown)]
        public async Task ExecRefusalAndUncertaintyCannotReplay(int status, Type type, Outcome state)
        {
            using var page = new CancellationTokenSource();
            WebApi.PageLifetime = page.Token;
            await using var slot = new DesktopSlot(tasks);
            var (reader, source) = await Select(slot);
            var review = await reader.ReviewExecAsync(source, ContainerShell.Sh, default);
            grant = (_, _) =>
            {
                if (status == 401) page.Cancel(); // Browser WebApi resets the whole page.
                throw new HttpRequestException("private", null, (HttpStatusCode)status);
            };
            var error = await Assert.ThrowsAsync(type, () => reader.ConfirmExecAsync(review, true, default));
            Assert.DoesNotContain("private", error.ToString());
            await Assert.ThrowsAsync<InvalidOperationException>(() => reader.ConfirmExecAsync(review, true, default));
            Assert.Equal(state, tasks.Snapshot().Last().State);
            Assert.Single(calls, c => c.Route == "engine/exec-confirm");
            if (status == 401)
            {
                Assert.False(reader.CanExec);
                Assert.Equal("engine/exec-confirm", calls.Last().Route);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task UnauthorizedBeforeGrantRejectsWithoutAttach(bool terminal)
        {
            await using var slot = new DesktopSlot(tasks);
            var (reader, source) = await Select(slot);
            WebApi.Handler = (tab, route, body, ct) => route is "engine/follow" or "engine/exec-review"
                ? throw new HttpRequestException("private", null, HttpStatusCode.Unauthorized)
                : Reply(tab, route, body, ct);
            var error = await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            {
                if (terminal) await reader.ReviewExecAsync(source, ContainerShell.Sh, default);
                else await Lines(reader, source);
            });
            Assert.DoesNotContain("private", error.ToString());
            Assert.Equal(Outcome.Rejected, tasks.Snapshot().Last().State);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task CanceledConfirmationDiscardsWithoutReplay(bool before)
        {
            using var stop = new CancellationTokenSource();
            await using var slot = new DesktopSlot(tasks);
            var (reader, source) = await Select(slot);
            var review = await reader.ReviewExecAsync(source, ContainerShell.Sh, default);
            if (before) stop.Cancel();
            grant = (_, _) =>
            {
                stop.Cancel();
                return Task.FromResult(new JsonObject());
            };
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.ConfirmExecAsync(review, true, stop.Token));
            Assert.Equal("engine/discard", calls.Last().Route);
            Assert.Equal(before ? Outcome.Canceled : Outcome.Unknown, tasks.Snapshot().Last().State);
            await Assert.ThrowsAsync<InvalidOperationException>(() => reader.ConfirmExecAsync(review, true, default));
            Assert.Equal(before ? 0 : 1, calls.Count(c => c.Route == "engine/exec-confirm"));
        }

        static JsonObject ValidGrant(Guid tab, bool duplex) => new()
        {
            ["gateway"] = "engine", ["tab"] = tab.ToString(), ["duplex"] = duplex,
            ["ticket"] = Code, ["stream"] = Guid.NewGuid().ToString()
        };

        [Fact]
        public async Task LateGrantAfterReselectionCannotAttach()
        {
            await using var slot = new DesktopSlot(tasks);
            var (reader, source) = await Select(slot);
            var reply = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
            grant = (_, _) => reply.Task;
            var review = await reader.ReviewExecAsync(source, ContainerShell.Sh, default);
            var opening = reader.ConfirmExecAsync(review, true, default);
            Assert.Equal("engine/exec-confirm", calls.Last().Route);
            await reader.ListAsync(default);
            reply.SetResult(ValidGrant(reader.Channel.Tab, true));
            await Assert.ThrowsAsync<InvalidOperationException>(() => opening);
            Assert.Equal(Outcome.Unknown, tasks.Snapshot().Last().State);
            Assert.Equal("engine/discard", calls.Last().Route);
        }

        [Fact]
        public async Task LostAttachIsUncertainAndCannotReconnect()
        {
            await using var slot = new DesktopSlot(tasks);
            var (reader, source) = await Select(slot);
            var review = await reader.ReviewExecAsync(source, ContainerShell.Sh, default);
            grant = (tab, duplex) => Task.FromResult(ValidGrant(tab, duplex));
            int opens = 0;
            WebStream.OpenAsync = (_, _, _) => { opens++; throw new IOException("private"); };
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => reader.ConfirmExecAsync(review, true, default));
            Assert.DoesNotContain("private", error.ToString());
            await Assert.ThrowsAsync<InvalidOperationException>(() => reader.ConfirmExecAsync(review, true, default));
            Assert.Equal(1, opens);
            Assert.Equal(Outcome.Unknown, tasks.Snapshot().Last().State);
        }

        [Theory]
        [InlineData("gateway")]
        [InlineData("tab")]
        [InlineData("ticket")]
        [InlineData("duplex")]
        [InlineData("stream")]
        public async Task WrongGrantNeverOpensSocket(string key)
        {
            await using var slot = new DesktopSlot(tasks);
            var (reader, source) = await Select(slot);
            int opened = 0;
            WebStream.OpenAsync = (_, _, _) => { opened++; throw new IOException(); };
            grant = (tab, duplex) =>
            {
                var data = ValidGrant(tab, duplex);
                data[key] = key switch
                {
                    "duplex" => !duplex, "tab" => Guid.NewGuid().ToString(), "gateway" => "kube", _ => "hidden"
                };
                return Task.FromResult(data);
            };
            await Assert.ThrowsAsync<InvalidDataException>(() => Lines(reader, source));
            var review = await reader.ReviewExecAsync(source, ContainerShell.Sh, default);
            await Assert.ThrowsAsync<InvalidDataException>(() => reader.ConfirmExecAsync(review, true, default));
            Assert.Equal(0, opened);
        }
    }
}

namespace Forehold.Service.Tests
{
    public sealed partial class WebAuthTests
    {
        // Reuse the isolated TLS host and real browser framing with fixture
        // origin, cookie and engine gateway.
        Task<JsonObject>? latestGrant;

        internal async Task<Func<Guid, bool, Task<JsonObject>>> BrowserGrants()
        {
            var cookie = await StartStreams();
            Desktop.WebStream.OpenAsync = async (data, tabId, token) =>
            {
                Assert.NotNull(tabId);
                var socket = await Connect(cookie);
                try { return await Desktop.WebStream.AttachFixture(socket, data, tabId, token); }
                catch { socket.Dispose(); throw; }
            };
            return (id, duplex) => latestGrant = Grant(cookie, duplex ? Terminal : "/workspace/engine/log", id);
        }

        internal async Task Output(params byte[][] chunks)
        {
            await latestGrant!.WaitAsync(Bound);
            var source = sources.Last();
            foreach (var chunk in chunks) await source.Chunks.Writer.WriteAsync(chunk).AsTask().WaitAsync(Bound);
        }

        internal async Task CheckInput()
        {
            var terminal = Assert.IsType<FakeTerminal>(sources.Last());
            Assert.Equal(new byte[] { 1, 0, 255 }, await terminal.Input.Task.WaitAsync(Bound));
            Assert.Equal(((ushort)100, (ushort)25), await terminal.Size.Task.WaitAsync(Bound));
        }

        internal Task Closed(int index) => sources.ElementAt(index).Disposed.Task.WaitAsync(Bound);
    }
}

namespace Forehold.Desktop
{
    public partial class WebEngineBrowserTests
    {
        [Fact]
        public async Task FollowPreservesRawFramesAndFinalTail()
        {
            await using var fixture = new WebAuthTests();
            grant = await fixture.BrowserGrants();
            await using var slot = new DesktopSlot(tasks);
            var (reader, source) = await Select(slot);
            var read = Lines(reader, source);
            await fixture.Output([0xe4], [0xbd, 0xa0, 10], "pass"u8.ToArray(), "word=hidden\n\ntoken=raw\n"u8.ToArray(), []);
            Assert.Equal(["你", "password=hidden", "", "token=raw"], await read.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(Outcome.Confirmed, tasks.Snapshot().Last().State);
            var partial = Lines(reader, source);
            await fixture.Output("hidden"u8.ToArray(), []);
            Assert.Equal(["hidden"], await partial.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(Outcome.Confirmed, tasks.Snapshot().Last().State);
            Assert.Equal(2, calls.Count(c => c.Route == "engine/follow"));
        }

        [Fact]
        public async Task TerminalUsesAuthenticatedTabOnceAndKeepsTaskThroughExit()
        {
            await using var fixture = new WebAuthTests();
            grant = await fixture.BrowserGrants();
            await using var slot = new DesktopSlot(tasks);
            var (reader, source) = await Select(slot);
            var review = await reader.ReviewExecAsync(source, ContainerShell.Bash, default);
            var opening = reader.ConfirmExecAsync(review, true, default);
            await Assert.ThrowsAsync<InvalidOperationException>(() => reader.ConfirmExecAsync(review, true, default));
            await using var peer = await opening;
            Assert.True(peer.Lifetime.CanBeCanceled);
            Assert.Single(tasks.Snapshot(), t => t.State == Outcome.Running);
            await peer.ResizeAsync(100, 25, default);
            await peer.WriteAsync(new byte[] { 1, 0, 255 }, default);
            await fixture.CheckInput();
            await fixture.Output([3, 4], []);
            var buffer = new byte[4];
            Assert.Equal(2, await peer.ReadAsync(buffer, default));
            Assert.Equal(new byte[] { 3, 4 }, buffer[..2]);
            Assert.Equal(0, await peer.ReadAsync(buffer, default));
            Assert.Equal(17, peer.ExitCode);
            Assert.False(peer.Lifetime.IsCancellationRequested);
            Assert.Equal(Outcome.Confirmed, tasks.Snapshot().Last().State);
            Assert.Single(calls, c => c.Route == "engine/exec-confirm" && c.Tab == reader.Channel.Tab);
            await fixture.Closed(0);
        }

        [Theory]
        [InlineData("task")]
        [InlineData("lease")]
        [InlineData("channel")]
        [InlineData("page")]
        public async Task RevocationClosesIdleTerminal(string reason)
        {
            using var page = new CancellationTokenSource();
            WebApi.PageLifetime = page.Token;
            await using var fixture = new WebAuthTests();
            grant = await fixture.BrowserGrants();
            await using var slot = new DesktopSlot(tasks);
            await using var other = new DesktopSlot(new());
            var (reader, source) = await Select(slot);
            var (second, target) = await Select(other);
            var review = await reader.ReviewExecAsync(source, ContainerShell.Sh, default);
            await using var peer = await reader.ConfirmExecAsync(review, true, default);
            await using var unaffected = await second.ConfirmExecAsync(
                await second.ReviewExecAsync(target, ContainerShell.Sh, default), true, default);
            switch (reason)
            {
                case "task": Assert.True(tasks.Cancel(Assert.Single(tasks.Snapshot(), t => t.State == Outcome.Running).Id)); break;
                case "lease": await slot.DisconnectAsync(reader.Lease); break;
                case "channel": await WebApi.CloseWorkspaceAsync(tasks); break;
                case "page": page.Cancel(); break;
            }
            await fixture.Closed(0);
            Assert.True(peer.Lifetime.IsCancellationRequested);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => peer.WriteAsync(new byte[] { 1 }, default).AsTask());
            Assert.Equal(Outcome.Canceled, tasks.Snapshot().Last().State);
            Assert.Equal(reason == "page", unaffected.Lifetime.IsCancellationRequested);
        }
    }
}
