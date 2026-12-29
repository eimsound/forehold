using System.Net;
using System.Text.Json.Nodes;
using Forehold.Diagnostics;
using Forehold.Hosting;
using Forehold.Runtime;

namespace Forehold.Desktop;

// Display data only. Confirmation material stays with the issuing reader.
internal sealed class WebExecReview(Instance attempt, string identity, string fingerprint, string shell, DateTimeOffset expires)
{
    public Instance Attempt { get; } = attempt;
    public string Identity { get; } = identity;
    public string Fingerprint { get; } = fingerprint;
    public string Shell { get; } = shell;
    public IReadOnlyList<string> Arguments { get; init; } = [shell];
    public bool Tty { get; init; } = true;
    public DateTimeOffset ExpiresAt { get; } = expires;
}

internal sealed partial class EngineSession
{
    sealed record StreamSelection(Instance Source);
    sealed class PendingExec(WebExecReview display, StreamSelection pin, string id, string code)
    {
        public readonly WebExecReview Display = display;
        public readonly StreamSelection Pin = pin;
        public readonly string Id = id, Code = code;
    }

    readonly Lock streamGate = new();
    HashSet<string>? streamRows;
    StreamSelection? pinned;
    PendingExec? pendingExec;
    long selectionRevision, reviewRevision;
    bool follow, exec;

    bool ActiveReader => review == null && !Lease.Lifetime.IsCancellationRequested &&
        !Channel.Lifetime.IsCancellationRequested && !WebApi.PageLifetime.IsCancellationRequested;
    public bool CanFollow => follow && ActiveReader;
    public bool CanExec => exec && ActiveReader;

    void ReadScopes(JsonNode? node)
    {
        follow = exec = false;
        if (!Guid.TryParseExact(session, "D", out var generation) || generation == Guid.Empty ||
            node is not JsonArray scopes || scopes.Count > 64 ||
            scopes.Any(s => s is not JsonValue v || !v.TryGetValue<string>(out _))) return;
        foreach (var scope in scopes)
            switch (scope!.GetValue<string>())
            {
                case "follow": follow = true; break;
                case "exec": exec = true; break;
            }
    }

    long ResetAttempt(bool keepRows = false)
    {
        lock (streamGate)
        {
            pinned = null;
            if (!keepRows) streamRows = null;
            return ++selectionRevision;
        }
    }

    // The gateway has a single review slot shared with lifecycle writes.
    long ReplaceReview()
    {
        lock (streamGate)
        {
            pendingExec = null;
            return ++reviewRevision;
        }
    }

    StreamSelection RequirePin(Instance source, bool terminal, StreamSelection? expected = null)
    {
        CheckLifetime();
        if (!(terminal ? CanExec : CanFollow)) throw new UnauthorizedAccessException();
        lock (streamGate)
        {
            if (pinned == null || pinned.Source != source || expected != null && !ReferenceEquals(expected, pinned) ||
                !Hex(source.WorkloadId) ||
                !source.ContainerInstanceId.StartsWith(source.WorkloadId + "/", StringComparison.Ordinal) ||
                source.ContainerInstanceId.Length is <= 65 or > 1024 ||
                source.ContainerInstanceId.AsSpan(65).IndexOfAnyExcept("0123456789T:.Z+-") >= 0)
                throw new InvalidOperationException();
            return pinned;
        }
    }

    void CheckLifetime()
    {
        Lease.ThrowIfExpired();
        Channel.Lifetime.ThrowIfCancellationRequested();
        WebApi.PageLifetime.ThrowIfCancellationRequested();
    }

    static bool Hex(string value) => value.Length == 64 && value.All(char.IsAsciiHexDigit);
    static string Field(JsonObject data, string key) =>
        data[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : throw new InvalidDataException();

    static string Id(JsonObject data, string key)
    {
        var value = Field(data, key);
        return value.Length == 36 && Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty
            ? value : throw new InvalidDataException();
    }

    bool ValidIdentity(string identity) => Kind == EngineKind.Docker
        ? identity.Length is > 7 and <= 2048 && identity.StartsWith("docker/", StringComparison.Ordinal) &&
          identity.AsSpan(7).IndexOfAnyExcept("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-._~%") < 0
        : identity.Length is > 7 and <= 2048 && identity.StartsWith("podman/", StringComparison.Ordinal);

    static bool ValidFingerprint(string value) => value.Length is > 0 and <= 2048 && !value.Any(char.IsControl);

    public async Task<WebExecReview> ReviewExecAsync(Instance source, ContainerShell shell, CancellationToken token)
    {
        var path = shell switch
        {
            ContainerShell.Sh => "/bin/sh",
            ContainerShell.Bash => "/bin/bash",
            _ => throw new ArgumentOutOfRangeException(nameof(shell))
        };
        return await PreviewCommand(source, path, null, true, null, null, token);
    }

    public Task<WebExecReview> PreviewTerminalAsync(Instance source, string[] argv, string? user = null,
        string? workingDir = null, CancellationToken token = default) =>
        PreviewCommand(source, argv.FirstOrDefault() ?? throw new ArgumentException(nameof(argv)), argv, true, user, workingDir, token);

    public Task<WebExecReview> PreviewExecAsync(Instance source, string[] argv, string? user = null,
        string? workingDir = null, CancellationToken token = default) =>
        PreviewCommand(source, argv.FirstOrDefault() ?? throw new ArgumentException(nameof(argv)), argv, false, user, workingDir, token);

    async Task<WebExecReview> PreviewCommand(Instance source, string path, string[]? argv, bool tty,
        string? user, string? workingDir, CancellationToken token)
    {
        var pin = RequirePin(source, true);
        string? id = null;
        try
        {
            return await Run("preview terminal", async ct =>
            {
                var revision = ReplaceReview();
                var body = Attempt(source);
                if (argv == null) body["shell"] = path;
                else
                {
                    body["argv"] = new JsonArray(argv.Select(a => (JsonNode)a).ToArray());
                    body["tty"] = tty;
                    body["user"] = user;
                    body["workingDir"] = workingDir;
                }
                var response = await Post("exec-review", body, ct);
                id = Id(response, "review");
                var code = Field(response, "confirmation");
                var identity = Field(response, "identity");
                var fingerprint = Field(response, "fingerprint");
                if (!Hex(code) || !ValidIdentity(identity) || !ValidFingerprint(fingerprint) ||
                    Field(response, "id") != source.WorkloadId || Field(response, "attempt") != source.ContainerInstanceId ||
                    Field(response, "shell") != path || response["expires"] is not JsonValue v ||
                    !v.TryGetValue<long>(out var ms) || ms <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() ||
                    ms > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()) throw new InvalidDataException();
                if (argv != null && (!JsonNode.DeepEquals(body["argv"], response["argv"]) || (bool?)response["tty"] != tty))
                    throw new InvalidDataException();
                var display = new WebExecReview(source, identity, fingerprint, path, DateTimeOffset.FromUnixTimeMilliseconds(ms))
                {
                    Arguments = argv?.ToArray() ?? [path], Tty = tty
                };
                ct.ThrowIfCancellationRequested();
                lock (streamGate)
                {
                    RequirePin(source, true, pin);
                    if (revision != reviewRevision) throw new InvalidOperationException();
                    pendingExec = new(display, pin, id, code);
                }
                return display;
            }, token);
        }
        catch (Exception error)
        {
            if (id != null)
            {
                lock (streamGate)
                    if (pendingExec?.Id == id) pendingExec = null;
                await Discard(id);
            }
            // Parsing malformed JSON and transport failures can include response data.
            throw error switch
            {
                UnauthorizedAccessException => new UnauthorizedAccessException(),
                OperationCanceledException => new OperationCanceledException(token),
                InvalidOperationException => new InvalidOperationException(),
                NotSupportedException => new NotSupportedException(),
                TimeoutException => new TimeoutException(),
                _ => new InvalidDataException()
            };
        }
    }

    PendingExec Claim(WebExecReview display)
    {
        lock (streamGate)
        {
            if (pendingExec is not { } pending || pending.Display != display) throw new InvalidOperationException();
            pendingExec = null;
            return pending;
        }
    }

    async Task Discard(string id)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        try { await Post("discard", new() { ["review"] = id }, timeout.Token); }
        catch { /* The gateway also expires this review. Preserve the original outcome. */ }
    }

    public async Task DiscardExecAsync(WebExecReview display) => await Discard(Claim(display).Id);

    public async Task<int?> ConfirmExecAsync(WebExecReview display, Stream stdout, Stream stderr, CancellationToken token)
    {
        if (display.Tty) throw new InvalidOperationException();
        var pending = Claim(display);
        RequirePin(pending.Pin.Source, true, pending.Pin);
        var reply = await Post("exec-confirm", new() { ["review"] = pending.Id, ["confirmation"] = pending.Code }, token);
        await stdout.WriteAsync(Convert.FromBase64String(Field(reply, "stdout")), token);
        await stderr.WriteAsync(Convert.FromBase64String(Field(reply, "stderr")), token);
        return (int?)reply["exitCode"];
    }

    // The token covers the entire terminal. Never return a grant for a caller to replay.
    public async Task<WebEngineStream> ConfirmExecAsync(WebExecReview display, bool approved, CancellationToken token)
    {
        if (!display.Tty) throw new InvalidOperationException();
        var pending = Claim(display);
        try
        {
            if (!approved) throw new UnauthorizedAccessException();
            return await AttachAsync(pending.Pin, pending, token);
        }
        catch
        {
            await Discard(pending.Id);
            throw;
        }
    }

    async Task<WebEngineStream> AttachAsync(StreamSelection pin, PendingExec? pending, CancellationToken token)
    {
        bool terminal = pending != null;
        var operation = tasks.Start(Lease, terminal ? "container terminal" : "follow logs");
        var stop = CancellationTokenSource.CreateLinkedTokenSource(operation.Token, token, Lease.Lifetime,
            Channel.Lifetime, WebApi.PageLifetime);
        WebStream? socket = null;
        var outcome = Outcome.Rejected;

        void CheckSelection()
        {
            stop.Token.ThrowIfCancellationRequested();
            RequirePin(pin.Source, terminal, pin);
            if (pending != null && pending.Display.ExpiresAt <= DateTimeOffset.UtcNow) throw new InvalidOperationException();
        }

        try
        {
            var ct = stop.Token;
            CheckSelection();
            outcome = Outcome.Unknown;
            var grant = pending == null ? await Post("follow", Attempt(pin.Source), ct) :
                await Post("exec-confirm", new() { ["review"] = pending.Id, ["confirmation"] = pending.Code }, ct);
            CheckSelection();
            if (Field(grant, "gateway") != "engine" || Id(grant, "tab") != Channel.Tab.ToString("D") ||
                grant["duplex"] is not JsonValue v || !v.TryGetValue<bool>(out var duplex) || duplex != terminal ||
                !Hex(Field(grant, "ticket"))) throw new InvalidDataException();
            Id(grant, "stream");
            socket = await WebStream.OpenAsync(grant, Channel.Tab, ct);
            CheckSelection();
            if (socket.Duplex != terminal) throw new InvalidDataException();
            return new WebEngineStream(socket, operation, stop, CheckLifetime);
        }
        catch (Exception e)
        {
            if (socket != null) await socket.DisposeAsync().AsTask().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            var status = (e as HttpRequestException)?.StatusCode;
            var canceled = stop.IsCancellationRequested || e is OperationCanceledException;
            if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.BadRequest
                or HttpStatusCode.Conflict or HttpStatusCode.NotImplemented or HttpStatusCode.TooManyRequests)
                outcome = Outcome.Rejected;
            else if ((canceled || status == HttpStatusCode.RequestTimeout) && (!terminal || outcome != Outcome.Unknown))
                outcome = Outcome.Canceled;
            operation.Complete(outcome);
            stop.Dispose();
            if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden || e is UnauthorizedAccessException)
                throw new UnauthorizedAccessException();
            if (canceled) throw new OperationCanceledException();
            if (status == HttpStatusCode.NotImplemented) throw new NotSupportedException();
            if (status == HttpStatusCode.Conflict || e is InvalidOperationException) throw new InvalidOperationException();
            if (status == HttpStatusCode.RequestTimeout) throw new TimeoutException();
            throw new InvalidDataException();
        }
    }
}
