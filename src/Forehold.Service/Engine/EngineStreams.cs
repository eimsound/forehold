using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Forehold.Application;
using Forehold.Diagnostics;
using Forehold.Hosting;
using Forehold.Runtime;

namespace Forehold.Service;

internal sealed partial class EngineGateway
{
    sealed record ExecReview(string Id, string Code, TerminalSource Source, SelectionRow Row);
    ExecReview? terminalReview;

    static void RequireAttempt(Selection s, Instance attempt)
    {
        if (attempt != s.Attempt || !s.Rows.TryGetValue(attempt.WorkloadId, out var row) ||
            row.State != "running") throw new Failure(409);
    }

    async Task<StreamPermit> Authorize(Selection s, JsonObject request, bool exec, CancellationToken ct)
    {
        if (s.Attempt is not { } attempt || attempt.ContainerInstanceId != Field(request, "attempt", 1024))
            throw new Failure(409);
        RequireAttempt(s, attempt);
        var row = s.Rows[attempt.WorkloadId];
        var identity = await Identity(s, ct);
        var details = await s.Reader.OverviewAsync(row.Source, ct);
        if (details.Evidence.Source != attempt || details.State != "running") throw new Failure(409);
        CheckSocket(s);
        return new(this, s, attempt, new(identity, s.Socket!), exec);
    }

    async Task<JsonObject> Follow(Selection s, JsonObject request, CancellationToken ct)
    {
        if (issuer == null) throw new Failure(409);
        var permit = await Authorize(s, request, false, ct);
        return await issuer!.IssueAsync(new LogSource(permit, s.Reader), permit.Token, ct);
    }

    async Task<JsonObject> ReviewExec(Selection s, JsonObject request, CancellationToken ct)
    {
        await Discard();
        var args = request.Strings("argv") ?? [Field(request, "shell", 4096)];
        var tty = (bool?)request["tty"] ?? true;
        if (tty && issuer == null) throw new Failure(409);
        var permit = await Authorize(s, request, true, ct);
        try
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, permit.Token);
            var token = stop.Token;
            var writer = s.Reader;
            var row = s.Rows[permit.Attempt.WorkloadId];
            var current = await Revalidate(writer, row, token);
            var details = await writer.OverviewAsync(current.Source, token);
            var execution = details.Evidence.Source;
            if (execution.ContainerInstanceId != permit.Attempt.ContainerInstanceId || details.State != "running") throw new Failure(409);
            permit.Check();
            var approval = new ExecAuthorization(writer.Lease, ExecPermission.InteractiveShell, permit.Token);
            var user = (string?)request["user"];
            var dir = (string?)request["workingDir"];
            var plan = tty ? await writer.PreviewTerminalAsync(execution, args, approval, user, dir, token)
                : await writer.PreviewExecAsync(execution, args, approval, user, dir, token);
            CheckSocket(s);
            permit.Check();
            var source = new TerminalSource(permit, writer, plan);
            var pending = new ExecReview(Guid.NewGuid().ToString(), Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), source, row);
            terminalReview = pending;
            _ = Expire(pending);
            return new()
            {
                ["review"] = pending.Id, ["confirmation"] = pending.Code, ["expires"] = plan.ExpiresAt.ToUnixTimeMilliseconds(),
                ["identity"] = permit.Pin.Identity, ["fingerprint"] = s.Socket,
                ["id"] = plan.Attempt.Id, ["attempt"] = execution.ContainerInstanceId, ["shell"] = args[0], ["argv"] = request["argv"]?.DeepClone(), ["tty"] = tty
            };
        }
        catch
        {
            permit.Dispose();
            throw;
        }
    }

    async Task Expire(ExecReview pending)
    {
        try
        {
            var delay = pending.Source.Plan.ExpiresAt - (clock ?? TimeProvider.System).GetUtcNow();
            if (delay > TimeSpan.Zero) await Task.Delay(delay, clock ?? TimeProvider.System, pending.Source.ReviewEnd);
        }
        catch (OperationCanceledException) { }
        if (Interlocked.CompareExchange(ref terminalReview, null, pending) == pending)
            await pending.Source.DisposeAsync().AsTask().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    async Task<JsonObject> ConfirmExec(Selection s, JsonObject request, CancellationToken ct)
    {
        if (request.Count != 3) throw new Failure(400);
        if (terminalReview is not { } pending || pending.Id != Field(request, "review") ||
            !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(pending.Code),
                Encoding.UTF8.GetBytes(Field(request, "confirmation", 64))) ||
            Interlocked.CompareExchange(ref terminalReview, null, pending) != pending) throw new Failure(409);
        var source = pending.Source;
        var permit = source.Permit;
        try
        {
            source.EndReview();
            permit.Check();
            RequireAttempt(s, permit.Attempt);
            if (source.Plan.ExpiresAt <= (clock ?? TimeProvider.System).GetUtcNow() ||
                source.Plan.Generation != source.Writer.Lease.Generation) throw new Failure(409);
            if (await Identity(s, ct) != permit.Pin.Identity) throw new Failure(403);
            var row = await Revalidate(source.Writer, pending.Row, ct);
            var details = await source.Writer.OverviewAsync(row.Source, ct);
            if (details.Evidence.Source.ContainerInstanceId != permit.Attempt.ContainerInstanceId ||
                details.State != "running") throw new Failure(409);
            CheckSocket(s);
            permit.Check();
        }
        catch
        {
            await source.DisposeAsync();
            throw;
        }
        if (!source.Plan.Tty)
        {
            await using var cleanup = source;
            using var stdout = new Workspaces.LimitedStream();
            using var stderr = new Workspaces.LimitedStream();
            var exit = await s.Reader.ConfirmExecAsync(source.Plan, stdout, stderr, ct);
            return new() { ["exitCode"] = exit, ["stdout"] = Convert.ToBase64String(stdout.ToArray()),
                ["stderr"] = Convert.ToBase64String(stderr.ToArray()) };
        }
        // The workspace owns the source even if it refuses the ticket. Only an
        // authenticated attachment may dispatch the reviewed runtime operation.
        return await issuer!.IssueAsync(source, permit.Token, ct);
    }
}
