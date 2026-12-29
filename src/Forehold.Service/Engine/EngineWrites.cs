using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Forehold.Application;
using Forehold.Runtime;

namespace Forehold.Service;

internal sealed partial class EngineGateway
{
    static readonly Dictionary<string, RuntimeAction> Operations = new()
    {
        ["delete-force"] = RuntimeAction.DeleteForce, ["start"] = RuntimeAction.Start, ["stop"] = RuntimeAction.Stop,
        ["restart"] = RuntimeAction.Restart, ["delete-exited"] = RuntimeAction.DeleteExited,
        ["pull"] = RuntimeAction.Pull, ["create"] = RuntimeAction.Create,
        ["remove-image"] = RuntimeAction.RemoveImage
    };

    sealed record Review(RuntimeAction Action, string Identity, SelectionRow? Row, string? Image)
    {
        public readonly string Id = Guid.NewGuid().ToString();
        public Pending? Pending;
    }
    sealed record Pending(RuntimePlan Plan, string Confirmation);
    Review? review;

    async Task Discard()
    {
        if (Interlocked.Exchange(ref terminalReview, null) is { } terminal)
            await terminal.Source.DisposeAsync();
        review = null;
    }

    async Task<JsonObject> ReviewTarget(Selection s, JsonObject request, CancellationToken ct)
    {
        await Discard();
        var operation = Field(request, "operation");
        if (!Operations.TryGetValue(operation, out var action)) throw new Failure(403);
        SelectionRow? row = null;
        string? image = null;
        if (action != RuntimeAction.Pull)
        {
            var id = Field(request, "id");
            if (id.Any(char.IsAsciiLetterUpper)) throw new Failure(400);
            if (action is RuntimeAction.Create or RuntimeAction.RemoveImage)
            {
                if (!s.Images.Contains(id)) throw new Failure(409);
                image = id;
            }
            else if (!s.Rows.TryGetValue(id, out row))
                throw new Failure(409);
        }
        var identity = await Identity(s, ct);
        if (row != null)
        {
            var current = await s.Reader.OverviewAsync(row.Source, ct);
            var attempt = current.Evidence.Source;
            if (current.State != row.State || row.State == "running" && attempt == row.Source ||
                s.Attempt?.WorkloadId == row.Source.WorkloadId && s.Attempt != attempt) throw new Failure(409);
            row = row with { Execution = attempt.ContainerInstanceId };
        }
        review = new(action, identity, row, image);
        return new()
        {
            ["review"] = review.Id, ["identity"] = identity, ["fingerprint"] = s.Socket,
            ["execution"] = row?.Execution, ["state"] = row?.State, ["names"] = row == null ? null : new JsonArray(row.Names.Select(n => (JsonNode)n).ToArray())
        };
    }

    static StandaloneSelection Standalone(SelectionRow row) => new(row.Source, row.Names, row.State, row.Managed, row.Execution);

    static Task<EngineRow> Revalidate(EngineSession writer, SelectionRow original, CancellationToken ct) =>
        writer.RevalidateStandaloneAsync(Standalone(original), ct);

    static CreateOptions Create(JsonObject request, string image)
    {
        var name = Field(request, "name", 255);
        var options = request["options"] as JsonObject ?? new();
        // Older clients send a host-to-container map under ports and named volumes under volumes.
        if (options["ports"] is JsonObject ports)
        {
            options.Remove("ports");
            options["hostToContainerPorts"] = ports;
        }
        if (options.Remove("volumes", out var volumes)) options["volumeTargets"] = volumes;
        options["name"] = name;
        options["imageId"] = image;
        options["command"] ??= new JsonArray();
        foreach (var field in new[] { "environment", "hostToContainerPorts", "volumeTargets" })
            options[field] ??= new JsonObject();
        return options.Deserialize(OptionsJson.Default.CreateOptions) ?? throw new Failure(400);
    }

    static EngineOperation.Pull Pull(JsonObject request)
    {
        var name = Field(request, "name", 512);
        var tag = (string?)request["tag"];
        var split = name.LastIndexOf('@');
        if (split < 0 && string.IsNullOrEmpty(tag)) split = name.LastIndexOf(':');
        if (split > name.LastIndexOf('/'))
        {
            tag = name[(split + 1)..];
            name = name[..split];
        }
        return new(name, string.IsNullOrEmpty(tag) ? "latest" : tag, (string?)request["platform"]);
    }

    async Task<JsonObject> Preview(Selection s, JsonObject request, CancellationToken ct)
    {
        if (review is not { Pending: null } r || r.Id != Field(request, "review")) throw new Failure(409);
        review = null;
        if (request.ContainsKey("options") && (r.Action != RuntimeAction.Create || request["options"] is not JsonObject))
            throw new Failure(400);
        if (r.Image != null && !s.Images.Contains(r.Image)) throw new Failure(409);
        var create = r.Action == RuntimeAction.Create ? Create(request, r.Image!) : null;
        if (await Identity(s, ct) != r.Identity) throw new Failure(403);
        EngineOperation operation = r.Action switch
        {
            RuntimeAction.Pull => Pull(request),
            RuntimeAction.Create => new EngineOperation.Create(create!.Name, r.Image!, create),
            RuntimeAction.RemoveImage => new EngineOperation.RemoveImage(r.Image!),
            _ => new EngineOperation.Container(r.Action, Standalone(r.Row!))
        };
        var plan = await s.Reader.PreviewWriteAsync(operation, ct);
        if (plan.Preview.Length > 32768) throw new Failure(413);
        CheckSocket(s);
        var code = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        r.Pending = new(plan, code);
        review = r;
        return new()
        {
            ["confirmation"] = code, ["target"] = plan.Target, ["preview"] = plan.Preview,
            ["expires"] = plan.ExpiresAt.ToUnixTimeMilliseconds()
        };
    }

    async Task<JsonObject> Confirm(Selection s, JsonObject request, CancellationToken ct)
    {
        if (review is not { Pending: { } pending } r || r.Id != Field(request, "review") ||
            !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(pending.Confirmation),
                Encoding.UTF8.GetBytes(Field(request, "confirmation", 64)))) throw new Failure(409);
        review = null;
        if (r.Image != null && !s.Images.Contains(r.Image)) throw new Failure(409);
        if (pending.Plan.Action != r.Action || pending.Plan.ExpiresAt <= (clock ?? TimeProvider.System).GetUtcNow() ||
            pending.Plan.Generation != s.Reader.Lease.Generation)
            throw new Failure(409);
        if (await Identity(s, ct) != r.Identity) throw new Failure(403);
        if (r.Row != null) await Revalidate(s.Reader, r.Row, ct);
        CheckSocket(s);
        var result = await s.Reader.ConfirmAsync(pending.Plan, ct);
        return new()
        {
            ["state"] = result.State.ToString(), ["id"] = result.Id, ["status"] = result.HttpStatus,
            ["observed"] = result.Observed?.State, ["warning"] = result.Warning
        };
    }
}
