using System.Collections.Concurrent;
using System.Text;
using System.Threading.Channels;
using Fuju;
using Fuju.Input;
using Fuju.Terminal;
using Fuju.Testing;
using Xunit;

namespace Forehold.Desktop.Tests;

[Collection(nameof(DesktopScreenshotCollection))]
public sealed class TerminalTests
{
    sealed class Duplex : Stream
    {
        internal readonly Channel<byte[]> Output = Channel.CreateBounded<byte[]>(4);
        internal readonly ConcurrentQueue<byte[]> Input = new();
        internal readonly ConcurrentQueue<(int, int)> Sizes = new();
        internal int Reads, Closes;
        internal int? Code;
        internal Task? Gate, Closing;
        internal string? Fail;
        internal string Sent => Encoding.UTF8.GetString(Input.SelectMany(b => b).ToArray());

        internal Task<ConsoleSession> Open(CancellationToken token) =>
            ConsoleSession.OpenAsync(token, ReadAsync, WriteAsync, Resize, () => Code, DisposeAsync);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            Interlocked.Increment(ref Reads);
            if (Fail == "read") throw new IOException("secret");
            var data = await Output.Reader.ReadAsync(token);
            data.CopyTo(buffer);
            return data.Length;
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken token = default)
        {
            if (Fail == "write") throw new IOException("secret");
            Input.Enqueue(data.ToArray());
            if (Gate != null) await Gate.WaitAsync(token);
        }

        ValueTask Resize(int columns, int rows, CancellationToken token)
        {
            if (Fail == "resize") throw new IOException("secret");
            Sizes.Enqueue((columns, rows));
            return ValueTask.CompletedTask;
        }

        public override ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref Closes);
            return new(Closing ?? Task.CompletedTask);
        }

        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    sealed class TestApp(ConsoleSession session, CancellationTokenSource lifetime) : App
    {
        protected override Window MainWindow() => new("Test", new Size(600, 320), () => session.View(new()));
        protected override void OnStarted() => Ending += lifetime.Cancel;
    }

    [Fact]
    public async Task AppEndingCancelsPendingReadWithoutUiPump()
    {
        using var lifetime = new CancellationTokenSource();
        var peer = new Duplex();
        await using var session = await peer.Open(lifetime.Token);
        UITest.Run(new TestApp(session, lifetime), ui =>
        {
            ui.RunUntil(() => peer.Reads > 0);
            ui.Find<TerminalNode>();
        });
        Assert.True(lifetime.IsCancellationRequested);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.Completion.WaitAsync(TimeSpan.FromSeconds(5)));
        await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, peer.Closes);
    }

    [Fact]
    public async Task OrderedInputDoesNotBlockOutputOrResize()
    {
        using var lifetime = new CancellationTokenSource();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var peer = new Duplex { Gate = release.Task };
        await using var session = await peer.Open(lifetime.Token);
        using var ui = UITest.Mount(() => session.View(new()));
        var terminal = ui.Find<TerminalNode>().Session;
        var text = new string('汉', 20000);
        var first = terminal.SendTextAsync(text);
        ui.RunUntil(() => !peer.Input.IsEmpty);
        var second = terminal.SendTextAsync("second");
        peer.Output.Writer.TryWrite("concurrent"u8.ToArray());
        ui.RunUntil(() => peer.Reads >= 2);
        ui.Await(terminal.ResizeAsync(95, 28));
        Assert.Contains((95, 28), peer.Sizes);
        Assert.Single(peer.Input);
        release.SetResult();
        ui.Await(Task.WhenAll(first, second));
        Assert.Equal(text + "second", peer.Sent);
        Assert.All(peer.Input, b => Assert.InRange(b.Length, 1, 16384));
    }

    [Theory]
    [InlineData(7)]
    [InlineData(null)]
    public async Task NativeViewReattachesAndDrainsUntrustedOutput(int? code)
    {
        using var lease = new CancellationTokenSource();
        var peer = new Duplex { Code = code };
        await using var session = await peer.Open(lease.Token);
        var look = new Appearance { ConsoleSize = 16, TerminalScheme = Scheme.Nord, MonoFont = "Test Mono" };
        TerminalNode first;
        using (var ui = UITest.Mount(() => session.View(look)))
        {
            first = ui.Find<TerminalNode>();
            Assert.False(first.IsFocused);
            ui.RunUntil(() => !peer.Sizes.IsEmpty);
            Assert.Equal((first.Session.Columns, first.Session.Rows), peer.Sizes.Last());
            ui.Click(first);
            ui.Type("abc");
            ui.Press(Key.Enter);
            ui.RunUntil(() => peer.Sent == "abc\r");
            ui.Platform.TestClipboard.Text = "do not send";
            ui.Press('v', KeyModifiers.Control | KeyModifiers.Shift);
            ui.FindByText(Expected("Paste disabled", "粘贴已禁用"));
            peer.Output.Writer.TryWrite("\e]52;c;eA==\a\e]52;c;?\a\e[6n\e[c"u8.ToArray());
            ui.RunUntil(() => peer.Reads >= 2);
            Assert.Equal("do not send", ui.Platform.TestClipboard.Text);
        }
        Assert.Equal(0, peer.Closes);
        await peer.Output.Writer.WriteAsync("\e]133;A\a\e]133;B\aid\e]133;C\a\e]133;D;0\a"u8.ToArray());
        await peer.Output.Writer.WriteAsync("\r\nfinal 中文"u8.ToArray());
        await peer.Output.Writer.WriteAsync([]);
        await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ConsoleStatus.Exited, session.Status);
        Assert.Equal(code, session.ExitCode);
        Assert.Equal(1, peer.Closes);
        using var next = UITest.Mount(() => session.View(look));
        var second = next.Find<TerminalNode>();
        Assert.NotSame(first, second);
        Assert.Same(first.Session, second.Session);
        Assert.Contains("final 中文", next.Await(second.Session.ReadAsync()));
        Assert.Empty(second.Session.Commands);
        next.FindByText(code == null ? Expected("Disconnected, exit code unknown", "已断开，退出码未知") :
            Expected("Exited with code 7", "已退出，退出码 7"));
        Assert.Equal("abc\r", peer.Sent);
    }

    [Fact]
    public async Task ProtectedPasteAndKeyboardFocus()
    {
        using var lease = new CancellationTokenSource();
        var peer = new Duplex();
        await using var session = await peer.Open(lease.Token);
        bool escaped = false;
        using var ui = UITest.Mount(() => UI.Column(session.View(new(), allowPaste: true).Grow(),
            UI.Text("other").Focusable())
            .Shortcut(new KeyChord(Key.Escape), () => escaped = true)
            .Shortcut(new KeyChord('k', KeyModifiers.Primary), () => escaped = true));
        var view = ui.Find<TerminalNode>();
        ui.Click(view);
        foreach (var text in new[] { "a\nb", "\e[201~", "a\rb", new string('a', 65537) })
        {
            ui.Platform.TestClipboard.Text = text;
            ui.Press('v', KeyModifiers.Shift | KeyModifiers.Control);
        }
        ui.Platform.TestClipboard.Text = "valid";
        ui.Press('v', KeyModifiers.Shift | KeyModifiers.Control);
        ui.RunUntil(() => peer.Sent == "valid");
        ui.Press(Key.Escape);
        ui.Press('k', KeyModifiers.Control);
        Assert.False(escaped);
        ui.RunUntil(() => peer.Sent == "valid\e\v");
        ui.Press(NamedKey.F6);
        Assert.False(view.IsFocused);
        Assert.True(ui.FindByText("other").IsFocused);
    }

    [Fact]
    public async Task FindRemainsLocalAndEscapeReturnsFocusWithoutSendingInput()
    {
        using var lease = new CancellationTokenSource();
        var peer = new Duplex();
        await using var session = await peer.Open(lease.Token);
        using var ui = UITest.Mount(() => session.View(new()));
        var terminal = ui.Find<TerminalNode>();
        ui.Click(terminal);
        ui.Press('f', OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control | KeyModifiers.Shift);
        Assert.True(ui.FindByTestId("terminal-find").IsFocused);
        ui.Type("local-only");
        ui.RunUntil(() => ui.FindAll(n => n.TestIdentifier == "terminal-no-match").Count == 1);
        ui.Press(Key.Escape);
        Assert.True(terminal.IsFocused);
        ui.Expect("terminal-no-match").IsAbsent();
        ui.Press('f', KeyModifiers.Control);
        ui.RunUntil(() => peer.Sent.Length > 0);
        Assert.Equal("\x06", peer.Sent);
    }

    [Fact]
    public async Task RevocationUnblocksBackpressureAndClosesMountedView()
    {
        using var lease = new CancellationTokenSource();
        var peer = new Duplex { Gate = new TaskCompletionSource().Task };
        await using var session = await peer.Open(lease.Token);
        using (var ui = UITest.Mount(() => session.View(new())))
        {
            var send = ui.Find<TerminalNode>().Session.SendTextAsync(new string('a', 50000));
            ui.RunUntil(() => !peer.Input.IsEmpty && peer.Reads > 0);
            Assert.InRange(Assert.Single(peer.Input).Length, 1, 16384);
            lease.Cancel();
            ui.RunUntil(() => send.IsCompleted && session.Completion.IsCompleted && peer.Closes == 1);
            _ = send.Exception;
            ui.RunUntil(() => ui.FindAll<TerminalNode>().Count == 0);
        }
        await session.DisposeAsync();
        Assert.Equal(1, peer.Closes);
        Assert.Single(peer.Input);
        Assert.True(session.Completion.IsCanceled);
        Assert.Equal(ConsoleStatus.Closed, session.Status);
    }

    [Theory]
    [InlineData("read")]
    [InlineData("write")]
    [InlineData("resize")]
    public async Task FailuresReachCompletionWithoutLeakingDetails(string fail)
    {
        using var lease = new CancellationTokenSource();
        var peer = new Duplex { Fail = fail };
        await using var session = await peer.Open(lease.Token);
        using (var ui = UITest.Mount(() => session.View(new())))
        {
            if (fail == "write") ui.Type(ui.Find<TerminalNode>(), "input");
            ui.RunUntil(() => session.Completion.IsCompleted);
            ui.RunUntil(() => ui.FindAllContainingText(Expected("Terminal connection failed", "终端连接失败")).Count == 1);
            Assert.Empty(ui.FindAllContainingText("secret"));
        }
        await Assert.ThrowsAsync<IOException>(() => session.Completion);
        Assert.Equal(ConsoleStatus.Failed, session.Status);
        Assert.Equal(1, peer.Closes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExplicitDisposalCancelsBlockedIOWithoutTransportFailure(bool write)
    {
        using var lease = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async ValueTask<int> Read(Memory<byte> buffer, CancellationToken token)
        {
            var pending = new TaskCompletionSource<int>();
            using var registration = token.Register(() => pending.SetException(new IOException("aborted read")));
            started.SetResult();
            return await pending.Task.ConfigureAwait(false);
        }
        var peer = new Duplex();
        async ValueTask Write(ReadOnlyMemory<byte> data, CancellationToken token) => await Read(default, token);
        var session = await ConsoleSession.OpenAsync(lease.Token, write ? peer.ReadAsync : Read, Write,
            (_, _, _) => ValueTask.CompletedTask, () => null, peer.DisposeAsync);
        using var ui = UITest.Mount(() => session.View(new()));
        var send = write ? ui.Find<TerminalNode>().Session.SendTextAsync("write") : Task.CompletedTask;
        ui.RunUntil(() => started.Task.IsCompleted);
        ui.Await(Task.Run(async () => await session.DisposeAsync()).WaitAsync(TimeSpan.FromSeconds(5)));
        ui.RunUntil(() => send.IsCompleted);
        _ = send.Exception;
        Assert.True(session.Completion.IsCanceled, session.Completion.Exception?.ToString());
        Assert.Equal(1, peer.Closes);
    }

    [Fact]
    public async Task ConcurrentDisposalAwaitsOnePeerClose()
    {
        using var lease = new CancellationTokenSource();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var peer = new Duplex { Closing = release.Task };
        var session = await peer.Open(lease.Token);
        var first = session.DisposeAsync().AsTask();
        var second = session.DisposeAsync().AsTask();
        Assert.False(first.IsCompleted);
        Assert.False(second.IsCompleted);
        release.SetResult();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(session.Completion.IsCanceled);
        Assert.Equal(ConsoleStatus.Closed, session.Status);
        Assert.Equal(1, peer.Closes);
    }

    [Fact]
    public async Task CleanupFailureReachesOwner()
    {
        using var lease = new CancellationTokenSource();
        var peer = new Duplex { Closing = Task.FromException(new IOException("close")) };
        var session = await peer.Open(lease.Token);
        await peer.Output.Writer.WriteAsync([]);
        await Assert.ThrowsAsync<IOException>(() => session.Completion.WaitAsync(TimeSpan.FromSeconds(5)));
        await Assert.ThrowsAsync<IOException>(() => session.DisposeAsync().AsTask());
        Assert.Equal(1, peer.Closes);
    }

    [Fact]
    public async Task RejectsInvalidAuthorizationWithoutStartingIO()
    {
        var peer = new Duplex();
        await Assert.ThrowsAsync<ArgumentException>(() => peer.Open(default));
        await Assert.ThrowsAsync<OperationCanceledException>(() => peer.Open(new(true)));
        Assert.Equal(2, peer.Closes);
        Assert.Equal(0, peer.Reads);
    }
}
