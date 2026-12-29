using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Browser = Forehold.Desktop.WebStream;

namespace Forehold.Desktop
{
    // Exercise the browser protocol verbatim. Only location and the automatic cookie
    // are substituted by the fixture.
    internal sealed partial class WebStream
    {
        internal static Task<WebStream> AttachFixture(ClientWebSocket socket, JsonObject grant,
            Guid? tab = null, CancellationToken ct = default) => AttachAsync(socket, grant, tab, ct);
    }
}

namespace Forehold.Service.Tests
{
    public sealed partial class WebAuthTests
    {
        static readonly TimeSpan Bound = TimeSpan.FromSeconds(5);
        readonly ConcurrentQueue<FakeOutput> sources = new();

        class FakeOutput : IWebStreamSource
        {
            public readonly CancellationTokenSource Permission = new();
            public readonly TaskCompletionSource Disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public readonly Channel<byte[]> Chunks = Channel.CreateBounded<byte[]>(2);
            public int Reads, Disposals;
            public Task FinishDisposal = Task.CompletedTask;

            public async ValueTask<WebStreamRead> ReadAsync(Memory<byte> buffer, CancellationToken ct)
            {
                Interlocked.Increment(ref Reads);
                var chunk = await Chunks.Reader.ReadAsync(ct);
                if (chunk.Length == 0) return new(0, 17);
                chunk.CopyTo(buffer);
                return new(chunk.Length);
            }

            public ValueTask DisposeAsync()
            {
                Interlocked.Increment(ref Disposals);
                Disposed.TrySetResult();
                return new(FinishDisposal);
            }
        }

        sealed class FakeTerminal : FakeOutput, IWebDuplexStream
        {
            public readonly TaskCompletionSource<byte[]> Input = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public readonly TaskCompletionSource<(ushort, ushort)> Size = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public Task AllowWrite = Task.CompletedTask;
            public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
            {
                Input.SetResult(data.ToArray());
                return new(AllowWrite.WaitAsync(ct));
            }

            public ValueTask ResizeAsync(ushort columns, ushort rows, CancellationToken ct)
            {
                Size.SetResult((columns, rows));
                return ValueTask.CompletedTask;
            }
        }

        sealed class FakeGateway(IWebStreamIssuer issuer, ConcurrentQueue<FakeOutput> created) : IAsyncDisposable
        {
            public async Task<JsonObject> Handle(string action, JsonObject body, CancellationToken ct)
            {
                if (action == "check") return new();
                if (body.Count != 1 || body["approved"]?.GetValue<bool>() != true) throw new Failure(403);
                FakeOutput source = action switch
                {
                    "terminal" => new FakeTerminal(),
                    "log" => new FakeOutput(),
                    _ => throw new Failure(404)
                };
                created.Enqueue(source);
                return await issuer.IssueAsync(source, source.Permission.Token, ct);
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }

        async Task<string> StartStreams(ServiceConfig? config = null, bool tls = true)
        {
            await Start(tls: tls, config: config ?? Fixture());
            foreach (var route in new[] { "engine", "kube" })
                app.Services.GetRequiredService<WebGateways>().SetStreaming(route, s => new FakeGateway(s, sources),
                    (g, a, r, ct) => g.Handle(a, r, ct));
            return await SignIn();
        }

        const string Approved = """{"approved":true}""";
        const string Terminal = "/workspace/engine/terminal", Log = "/workspace/kube/log";

        async Task<JsonObject> Grant(string cookie, string route = Terminal, Guid? page = null)
        {
            using var res = await Post(route, 200, cookie, Approved, page);
            return JsonNode.Parse(await res.Content.ReadAsStringAsync())!.AsObject();
        }

        async Task<ClientWebSocket> Connect(string? cookie, string path = "/workspace/stream", string? origin = null,
            Action<ClientWebSocketOptions>? edit = null)
        {
            var socket = new ClientWebSocket();
            var site = http.BaseAddress!;
            if (cookie != null) socket.Options.SetRequestHeader("Cookie", cookie);
            if (origin != "") socket.Options.SetRequestHeader("Origin", origin ?? site.GetLeftPart(UriPartial.Authority));
            if (cert != null) socket.Options.RemoteCertificateValidationCallback = (_, presented, _, _) => cert.Equals(presented);
            edit?.Invoke(socket.Options);
            using var deadline = new CancellationTokenSource(Bound);
            try
            {
                var address = new UriBuilder(site) { Scheme = site.Scheme == "https" ? "wss" : "ws" };
                await socket.ConnectAsync(new Uri(address.Uri, path), deadline.Token);
                return socket;
            }
            catch { socket.Dispose(); throw; }
        }

        [Fact]
        public async Task StreamDuplexAndExitWithoutBlockingTab()
        {
            var cookie = await StartStreams();
            var grant = await Grant(cookie);
            var terminal = Assert.IsType<FakeTerminal>(Assert.Single(sources));
            using var socket = await Connect(cookie);
            await using var stream = await Browser.AttachFixture(socket, grant, tab);
            Assert.True(stream.Duplex);
            await Post("/workspace/engine/check", 200, cookie);
            await stream.ResizeAsync(100, 25);
            Assert.Equal(((ushort)100, (ushort)25), await terminal.Size.Task.WaitAsync(Bound));
            await stream.WriteAsync(new byte[] { 0, 1, 255 });
            Assert.Equal(new byte[] { 0, 1, 255 }, await terminal.Input.Task.WaitAsync(Bound));
            var chunk = new byte[Browser.MaxChunk];
            Random.Shared.NextBytes(chunk);
            await terminal.Chunks.Writer.WriteAsync(chunk);
            await terminal.Chunks.Writer.WriteAsync([]);
            var result = new byte[chunk.Length];
            Assert.Equal(3, (await stream.ReadAsync(result.AsMemory(0, 3)).AsTask().WaitAsync(Bound)).Count);
            Assert.Equal(chunk.Length - 3, (await stream.ReadAsync(result.AsMemory(3))).Count);
            Assert.Equal(chunk, result);
            var end = await stream.ReadAsync(result).AsTask().WaitAsync(Bound);
            Assert.Equal(0, end.Count);
            Assert.Equal(17, end.ExitCode);
            await terminal.Disposed.Task.WaitAsync(Bound);
            await Post(Logout, 200, cookie);
            Assert.Equal(1, terminal.Disposals);
        }

        [Fact]
        public async Task StreamRequiresTlsCookieCsrfOriginAndApprovedAction()
        {
            var insecure = await StartStreams(tls: false);
            await Grant(insecure);
            await Assert.ThrowsAsync<WebSocketException>(() => Connect(insecure, origin: "https://" + http.BaseAddress!.Authority));
            await Stop();
            sources.Clear();
            var cookie = await StartStreams();
            await Post(Terminal, 403, cookie);
            await Post(Terminal, 403, cookie, Approved, edit: r => r.Headers.Remove("X-Forehold-Web"));
            await Post("/workspace/engine/command", 404, cookie, Approved);
            await Post("/workspace/engine/terminal", 403, cookie, """{"approved":true,"endpoint":"x"}""");
            Assert.Empty(sources);
            await Assert.ThrowsAsync<WebSocketException>(() => Connect(cookie));
            await Grant(cookie);
            await Assert.ThrowsAsync<WebSocketException>(() => Connect(null));
            await Assert.ThrowsAsync<WebSocketException>(() => Connect(cookie, origin: ""));
            await Assert.ThrowsAsync<WebSocketException>(() => Connect(cookie, origin: "https://elsewhere.invalid"));
            await Assert.ThrowsAsync<WebSocketException>(() => Connect(cookie, edit: o => o.SetRequestHeader("Sec-Fetch-Site", "cross-site")));
            await Assert.ThrowsAsync<WebSocketException>(() => Connect(cookie, edit: o => o.SetRequestHeader("Authorization", "Bearer fixture")));
            await Assert.ThrowsAsync<WebSocketException>(() => Connect(cookie, edit: o => o.AddSubProtocol("test")));
            await Assert.ThrowsAsync<WebSocketException>(() => Connect(cookie, "/workspace/stream?x=1"));
            await Assert.ThrowsAsync<WebSocketException>(() => Connect(cookie, "/workspace/engine/stream"));
            Assert.Equal(0, Assert.Single(sources).Reads);
        }

        [Fact]
        public async Task StreamTicketBoundToFamilyTabOwnerModeAndStreamAndConsumedOnce()
        {
            var first = await StartStreams();
            var second = await SignIn();
            var grant = await Grant(first);
            var page = Guid.NewGuid();
            await Grant(first, page: page);
            await Grant(second);
            async Task Reject(string cookie, Action<JsonObject>? change = null)
            {
                using var socket = await Connect(cookie);
                var wrong = grant.DeepClone().AsObject();
                change?.Invoke(wrong);
                await Assert.ThrowsAsync<WebSocketException>(() => Browser.AttachFixture(socket, wrong).WaitAsync(Bound));
            }
            await Reject(second);
            await Reject(first, g => g["tab"] = page.ToString());
            await Reject(first, g => g["gateway"] = "kube");
            await Reject(first, g => g["duplex"] = false);
            await Reject(first, g => g["stream"] = Guid.NewGuid().ToString());
            await Reject(first, g => g["ticket"] = new string('A', 64));
            Assert.All(sources, s => Assert.Equal(0, s.Reads));
            using var socket = await Connect(first);
            await using var stream = await Browser.AttachFixture(socket, grant);
            await Reject(first);
            await stream.CloseAsync();
            await sources.First().Disposed.Task.WaitAsync(Bound);
            Assert.Equal(0, sources.Last().Disposals);
        }

        [Fact]
        public async Task StreamLogRejectsInputAtBothEnds()
        {
            var cookie = await StartStreams();
            var grant = await Grant(cookie, Log);
            var log = Assert.Single(sources);
            using var socket = await Connect(cookie);
            await using var stream = await Browser.AttachFixture(socket, grant);
            Assert.False(stream.Duplex);
            await Assert.ThrowsAsync<InvalidOperationException>(() => stream.WriteAsync(new byte[] { 1 }).AsTask());
            await Assert.ThrowsAsync<InvalidOperationException>(() => stream.ResizeAsync(30, 20).AsTask());
            await log.Chunks.Writer.WriteAsync([4, 2]);
            var bytes = new byte[2];
            Assert.Equal(2, (await stream.ReadAsync(bytes).AsTask().WaitAsync(Bound)).Count);
            Assert.Equal(new byte[] { 4, 2 }, bytes);
            await socket.SendAsync(new byte[] { 1, 2 }, WebSocketMessageType.Binary, true, default);
            await log.Disposed.Task.WaitAsync(Bound);
            Assert.Equal(1, log.Disposals);
        }

        [Theory]
        [InlineData("logout")]
        [InlineData("close")]
        [InlineData("idle")]
        [InlineData("lease")]
        [InlineData("client")]
        [InlineData("session")]
        public async Task StreamCancellationDisposesPendingAndActive(string reason)
        {
            var cookie = await StartStreams();
            var grant = await Grant(cookie);
            await Grant(cookie, Log);
            using var socket = await Connect(cookie);
            using var stop = new CancellationTokenSource();
            await using var stream = await Browser.AttachFixture(socket, grant, ct: stop.Token);
            var reading = stream.ReadAsync(new byte[1]).AsTask();
            switch (reason)
            {
                case "logout": await Post(Logout, 200, cookie); break;
                case "close": await Post("/workspace/close", 200, cookie); break;
                case "idle": clock.Advance(TimeSpan.FromSeconds(30)); await Host.Sweep(); break;
                case "lease": foreach (var source in sources) source.Permission.Cancel(); break;
                case "client": stop.Cancel(); sources.Last().Permission.Cancel(); break;
                case "session": await Post(Login, 200, cookie, Credentials); break;
            }
            await Task.WhenAll(sources.Select(s => s.Disposed.Task)).WaitAsync(Bound);
            var error = await Record.ExceptionAsync(() => reading.WaitAsync(Bound));
            Assert.True(error is WebSocketException or OperationCanceledException or InvalidDataException);
            Assert.All(sources, s => Assert.Equal(1, s.Disposals));
            Assert.Equal(0, sources.Last().Reads);
        }

        [Fact]
        public async Task StreamPendingExpiresWithoutTrafficAndWorkspaceLimitIncludesPending()
        {
            var cookie = await StartStreams(Fixture() with { IdleSeconds = 1 });
            await Grant(cookie);
            clock.Advance(TimeSpan.FromSeconds(1));
            await Assert.Single(sources).Disposed.Task.WaitAsync(Bound);
            await Stop();
            sources.Clear();
            cookie = await StartStreams();
            var grant = await Grant(cookie);
            for (int i = 0; i < 3; i++) await Grant(cookie);
            await Post(Log, 429, cookie, Approved);
            Assert.Equal(1, sources.Last().Disposals);
            using var socket = await Connect(cookie);
            clock.Advance(TimeSpan.FromSeconds(15));
            await Assert.ThrowsAsync<WebSocketException>(() => Browser.AttachFixture(socket, grant).WaitAsync(Bound));
            await Host.Sweep();
            Assert.All(sources, s => Assert.Equal(1, s.Disposals));
            await Grant(cookie);
        }

        [Fact]
        public async Task StreamHandshakeDeadlineAndMalformedFirstFrameLeaveTicketUnused()
        {
            var cookie = await StartStreams();
            var grant = await Grant(cookie);
            using var slow = await Connect(cookie);
            using var malformed = await Connect(cookie);
            await malformed.SendAsync(new byte[68], WebSocketMessageType.Binary, true, default);
            async Task Rejected(ClientWebSocket socket) => await Assert.ThrowsAsync<WebSocketException>(() =>
                socket.ReceiveAsync(new ArraySegment<byte>(new byte[1]), default).WaitAsync(TimeSpan.FromSeconds(8)));
            await Rejected(malformed);
            await Rejected(slow);
            Assert.Equal(0, Assert.Single(sources).Reads);
            using var valid = await Connect(cookie);
            await using var stream = await Browser.AttachFixture(valid, grant);
        }

        [Fact]
        public async Task StreamTabCloseLeavesSiblingAndRejectsOldGrantAfterReopen()
        {
            var cookie = await StartStreams();
            var page = Guid.NewGuid();
            var old = await Grant(cookie);
            var sibling = await Grant(cookie, Log, page);
            using var socket = await Connect(cookie);
            await using var reader = await Browser.AttachFixture(socket, sibling, page);
            await Post("/workspace/close", 200, cookie);
            Assert.Equal(1, sources.First().Disposals);
            var next = await Grant(cookie);
            using var stale = await Connect(cookie);
            await Assert.ThrowsAsync<WebSocketException>(() => Browser.AttachFixture(stale, old).WaitAsync(Bound));
            using var current = await Connect(cookie);
            await using var stream = await Browser.AttachFixture(current, next, tab);
            var log = sources.ElementAt(1);
            await log.Chunks.Writer.WriteAsync([42]);
            Assert.Equal(1, (await reader.ReadAsync(new byte[1]).AsTask().WaitAsync(Bound)).Count);
            Assert.Equal(0, log.Disposals);
        }

        [Fact]
        public async Task StreamBlockedInputDoesNotBlockOutputOrTabAndDisposalStaysCharged()
        {
            var cookie = await StartStreams();
            var grant = await Grant(cookie);
            var source = Assert.IsType<FakeTerminal>(Assert.Single(sources));
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            source.AllowWrite = source.FinishDisposal = release.Task;
            try
            {
                using var socket = await Connect(cookie);
                await using var stream = await Browser.AttachFixture(socket, grant);
                await stream.WriteAsync(new byte[] { 1 });
                await source.Input.Task.WaitAsync(Bound);
                await stream.ResizeAsync(80, 24);
                await source.Chunks.Writer.WriteAsync([17]);
                Assert.Equal(1, (await stream.ReadAsync(new byte[1]).AsTask().WaitAsync(Bound)).Count);
                for (int i = 0; i < 3; i++) await Grant(cookie, Log);
                Assert.False(source.Size.Task.IsCompleted);
                source.Permission.Cancel();
                await source.Disposed.Task.WaitAsync(Bound);
                await Post(Log, 429, cookie, Approved);
                Assert.False(source.Size.Task.IsCompleted);
            }
            finally { release.TrySetResult(); }
            await Post("/workspace/close", 200, cookie);
            Assert.All(sources, s => Assert.Equal(1, s.Disposals));
        }

        [Fact]
        public async Task StreamGlobalLimitIncludesOtherTabs()
        {
            var cookie = await StartStreams(Fixture() with { Limit = 18 });
            for (int i = 0; i < 16; i++)
            {
                var page = Guid.NewGuid();
                for (int j = 0; j < 4; j++) await Grant(cookie, Log, page);
            }
            await Post(Terminal, 429, cookie, Approved);
            await Post(Logout, 200, cookie);
            Assert.All(sources, s => Assert.Equal(1, s.Disposals));
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(5)]
        [InlineData(16386)]
        [InlineData(-1)]
        public async Task StreamRejectsInvalidFrames(int size)
        {
            var cookie = await StartStreams();
            var grant = await Grant(cookie);
            using var socket = await Connect(cookie);
            await using var stream = await Browser.AttachFixture(socket, grant);
            var buffer = new byte[Math.Abs(size)];
            if (size > 0) buffer[0] = size == 5 ? (byte)2 : (byte)1;
            await socket.SendAsync(buffer, size < 0 ? WebSocketMessageType.Text : WebSocketMessageType.Binary, true, default);
            var source = Assert.IsType<FakeTerminal>(Assert.Single(sources));
            await source.Disposed.Task.WaitAsync(Bound);
            Assert.False(source.Input.Task.IsCompleted);
            Assert.False(source.Size.Task.IsCompleted);
        }
    }
}
