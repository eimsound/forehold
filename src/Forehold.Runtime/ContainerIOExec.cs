using Forehold.Connections;
using System.Collections.Immutable;
using System.Net;
using System.Text;
using System.Text.Json;

namespace Forehold.Runtime;

public enum ContainerShell { Sh, Bash, Custom }
public enum ExecPermission { None, InteractiveShell }

// Issued by the trusted host after an independent policy decision. The lifetime
// must also be canceled on permission loss while a session is still connected.
public sealed class ExecAuthorization(SessionLease lease, ExecPermission permission, CancellationToken revoked)
{
    internal CancellationToken Revoked => revoked;
    internal void Check(SessionLease current)
    {
        if (lease != current || permission != ExecPermission.InteractiveShell ||
            !revoked.CanBeCanceled || revoked.IsCancellationRequested)
            throw new ContainerIOException(ContainerIOFailure.Denied);
        current.ThrowIfExpired();
    }
}

public sealed class TerminalReview
{
    internal RuntimeClient.Writer Owner { get; }
    internal ExecAuthorization Authorization { get; }
    internal RuntimeTicket Ticket { get; }
    internal ExecConfig Config { get; }
    public ImmutableArray<string> Argv => [.. Config.Cmd!];
    public string? User => Config.User;
    public string? WorkingDir => Config.WorkingDir;
    public bool Tty => Config.Tty == true;
    int claimed;
    internal bool Claim() => Interlocked.Exchange(ref claimed, 1) == 0;

    public ContainerAttempt Attempt { get; }
    public ContainerShell Shell { get; }
    public Guid Generation => Ticket.Generation;
    public DateTimeOffset ExpiresAt => Ticket.ExpiresAt;

    internal TerminalReview(RuntimeClient.Writer owner, ExecAuthorization authorization, ContainerAttempt attempt,
        ContainerShell shell, RuntimeTicket ticket, ExecConfig config) =>
        (Owner, Authorization, Attempt, Shell, Ticket, Config) = (owner, authorization, attempt, shell, ticket, config);
}

public sealed partial class RuntimeClient
{
    static async Task<JsonElement> ExecJsonAsync(HttpResponseMessage response, HttpStatusCode expected, CancellationToken ct)
    {
        response.EnsureSuccessStatusCode();
        if (response.StatusCode != expected) throw new InvalidDataException();
        await response.Content.LoadIntoBufferAsync(64 * 1024, ct);
        return JsonSerializer.Deserialize(await response.Content.ReadAsByteArrayAsync(ct), Wire.Default.JsonElement);
    }

    // Some engine responses use Id and others ID. Reject ambiguous identifiers.
    static string ResponseId(JsonElement data, string key)
    {
        string? id = null;
        foreach (var property in data.EnumerateObject())
        {
            if (!property.Name.Equals(key, StringComparison.OrdinalIgnoreCase)) continue;
            if (id != null) throw new InvalidDataException();
            id = ExactId(property.Value.GetString()!);
        }
        return id ?? throw new InvalidDataException();
    }

    static async Task<JsonElement> InspectExecAsync(HttpClient transport, string path, string exec, string container, CancellationToken ct)
    {
        using var response = await transport.GetAsync(path + "/json", HttpCompletionOption.ResponseHeadersRead, ct);
        var data = await ExecJsonAsync(response, HttpStatusCode.OK, ct);
        if (ResponseId(data, "ID") != exec || ResponseId(data, "ContainerID") != container)
            throw new InvalidDataException();
        return data;
    }

    public sealed partial class Writer
    {
        async Task VerifyTargetAsync(ContainerAttempt attempt, ExecAuthorization authorization, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            authorization.Check(lease);
            client.RequirePin(lease, Pin);
            await Verify(ct);
            await client.RunningAsync(attempt, ct);
            ct.ThrowIfCancellationRequested();
        }

        public async Task<TerminalReview> PreviewTerminalAsync(ContainerAttempt attempt, ContainerShell shell,
            ExecAuthorization authorization, CancellationToken token = default)
        {
            string command = shell switch
            {
                ContainerShell.Sh => "/bin/sh",
                ContainerShell.Bash => "/bin/bash",
                _ => throw new ArgumentOutOfRangeException(nameof(shell))
            };
            return await PreviewAsync(attempt, shell, [command], true, authorization, null, null, token);
        }

        public Task<TerminalReview> PreviewTerminalAsync(ContainerAttempt attempt, string[] argv,
            ExecAuthorization authorization, string? user = null, string? workingDir = null, CancellationToken token = default) =>
            PreviewAsync(attempt, ContainerShell.Custom, argv, true, authorization, user, workingDir, token);

        public Task<TerminalReview> PreviewExecAsync(ContainerAttempt attempt, string[] argv,
            ExecAuthorization authorization, string? user = null, string? workingDir = null, CancellationToken token = default) =>
            PreviewAsync(attempt, ContainerShell.Custom, argv, false, authorization, user, workingDir, token);

        async Task<TerminalReview> PreviewAsync(ContainerAttempt attempt, ContainerShell shell, string[] argv, bool tty,
            ExecAuthorization authorization, string? user, string? workingDir, CancellationToken token)
        {
            authorization.Check(lease);
            var args = argv.ToArray();
            if (args.Length == 0 || string.IsNullOrEmpty(args[0]) || args.Any(a => a == null || a.Contains('\0')) ||
                user?.Contains('\0') == true || workingDir?.Contains('\0') == true) throw new ArgumentException();
            var config = new ExecConfig(tty, true, true, tty, args, user, workingDir);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, client.session, authorization.Revoked);
            try
            {
                await VerifyTargetAsync(attempt, authorization, stop.Token);
                return new(this, authorization, attempt, shell, Ticket($"exec {attempt.Id} {shell}"), config);
            }
            catch (Exception e) { throw Failure(e, stop.Token); }
        }

        /// <summary>Consumes the review once. Canceling <paramref name="token"/> also closes the
        /// returned terminal. Keep the token valid for the entire session.</summary>
        public Task<ContainerTerminal> ConfirmTerminalAsync(TerminalReview review, SessionLease current,
            CancellationToken token = default) => StartAsync(review, current, true, token);

        /// <summary>Stream a non-TTY command to completion without buffering or filtering output.
        /// A null exit code means the engine did not confirm termination.</summary>
        public async Task<int?> ConfirmExecAsync(TerminalReview review, SessionLease current,
            Stream stdout, Stream stderr, CancellationToken token = default)
        {
            if (!stdout.CanWrite || !stderr.CanWrite) throw new ArgumentException("Writable output streams required.");
            using var terminal = await StartAsync(review, current, false, token);
            await terminal.CopyOutputAsync(stdout, stderr, token);
            return terminal.ExitCode;
        }

        async Task<ContainerTerminal> StartAsync(TerminalReview review, SessionLease current, bool tty, CancellationToken token)
        {
            if (review.Tty != tty || review.Owner != this || current != lease || !review.Claim())
                throw new ContainerIOException(ContainerIOFailure.Denied);
            review.Authorization.Check(current);
            var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, client.session, review.Authorization.Revoked);
            var active = lifetime.Token;
            using var deadline = client.Deadline(lifetime.Token);
            var ct = deadline.Token;
            HttpClient? transport = null;
            HttpResponseMessage? upgraded = null;
            try
            {
                await VerifyTargetAsync(review.Attempt, review.Authorization, ct);
                transport = client.StreamTransport(lease, Pin);
                using var create = new HttpRequestMessage(HttpMethod.Post, client.prefix + $"containers/{review.Attempt.Id}/exec")
                {
                    Content = new StringContent(JsonSerializer.Serialize(review.Config, Wire.Default.ExecConfig),
                        Encoding.UTF8, "application/json")
                };
                review.Ticket.Confirm(current);
                using var created = await transport.SendAsync(create, HttpCompletionOption.ResponseHeadersRead, ct);
                var result = await ExecJsonAsync(created, HttpStatusCode.Created, ct);
                var id = ResponseId(result, "ID");
                var path = client.prefix + $"exec/{id}";
                var config = await InspectExecAsync(transport, path, id, review.Attempt.Id, ct);
                if (config.GetProperty("Running").GetBoolean()) throw new InvalidDataException();

                using var start = new HttpRequestMessage(HttpMethod.Post, path + "/start")
                {
                    Content = new StringContent(tty ? """{"Detach":false,"Tty":true}""" : """{"Detach":false,"Tty":false}""", Encoding.UTF8, "application/json")
                };
                start.Headers.Connection.Add("Upgrade");
                start.Headers.Upgrade.ParseAdd("tcp");
                await VerifyTargetAsync(review.Attempt, review.Authorization, ct);
                review.Ticket.Confirm(current);
                upgraded = await transport.SendAsync(start, HttpCompletionOption.ResponseHeadersRead, ct);
                if (upgraded.StatusCode != HttpStatusCode.SwitchingProtocols)
                {
                    upgraded.EnsureSuccessStatusCode();
                    throw new InvalidDataException();
                }
                if (!upgraded.Headers.Connection.Contains("Upgrade", StringComparer.OrdinalIgnoreCase) ||
                    !upgraded.Headers.Upgrade.Any(p => p.Name.Equals("tcp", StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException();
                var stream = await upgraded.Content.ReadAsStreamAsync(ct);
                if (!stream.CanWrite || !stream.CanRead) throw new InvalidDataException();
                await client.RunningAsync(review.Attempt, ct);
                review.Authorization.Check(current);
                ct.ThrowIfCancellationRequested();
                return new(transport, upgraded, stream, path, id, client.Native, review.Attempt, lifetime,
                    current.Lifetime, review.Authorization.Revoked);
            }
            catch (Exception e)
            {
                upgraded?.Dispose();
                transport?.Dispose();
                lifetime.Dispose();
                throw Failure(e, active);
            }
        }
    }
}
