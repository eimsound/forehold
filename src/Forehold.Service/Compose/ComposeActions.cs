using System.Text.Json;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Forehold.Application;
using Forehold.Desktop.Manifests;
using Forehold.Projects;
using Forehold.Runtime;
using Instance = Forehold.Projects.Instance;

namespace Forehold.Service;

internal sealed partial class ComposeGateway
{
    Preview? actionPlan;
    Guid? deployment;

    async Task<JsonObject> Deployment(string action, JsonObject input, Selection s, CancellationToken ct)
    {
        var prior = deployment;
        deployment = null;
        if (action == "discard-deployment") return new();
        await document!.SaveAsync(document.Text, ct);
        if (action == "confirm-deployment")
        {
            Approve(input);
            if (prior == null || Field(input, "ticket") != prior.Value.ToString("N")) throw new Failure(409);
            var outcome = await s.Projects.ConfirmDeploymentAsync(prior.Value, token: ct);
            return new() { ["state"] = outcome.State.ToString(),
                ["value"] = outcome.Value == null ? null : JsonSerializer.SerializeToNode(outcome.Value, ComposeJson.Default.DeploymentOutcome) };
        }

        ManifestFile.Load(s.Binding.Files[0], out var bytes);
        var yaml = Convert.ToHexString(SHA256.HashData(bytes));
        using var cli = new FileStream(ManifestFile.Regular(s.Binding.Docker), FileAccess.Read);
        var docker = Convert.ToHexString(await SHA256.HashDataAsync(cli, ct));
        if (action == "deployment-pins") return new() { ["yaml"] = yaml, ["docker"] = docker };
        Approve(input);
        if (Field(input, "yaml") != yaml || Field(input, "docker") != docker) throw new Failure(409);
        if (!Enum.TryParse<DeploymentOperation>(Field(input, "operation"), true, out var operation) ||
            !Enum.IsDefined(operation)) throw new Failure(400);
        var service = (string?)input["service"];
        var approval = DeploymentApproval.ApproveLocal(s.Binding with { ConfigSha256 = yaml },
            (string?)input["origin"] == "Import" ? DeploymentOrigin.Import : DeploymentOrigin.Bound,
            docker, s.Lease.Fingerprint);
        var result = await s.Projects.PreviewDeploymentAsync(approval,
            new(operation, service == null ? DeploymentScope.Project : DeploymentScope.Service, service), token: ct);
        deployment = result.Value?.Ticket;
        return new() { ["state"] = result.State.ToString(),
            ["value"] = result.Value == null ? null : JsonSerializer.SerializeToNode(result.Value, ComposeJson.Default.DeploymentPreview) };
    }

    static JsonArray Rows(IEnumerable<Instance> instances, bool preview) =>
        new(instances.Select(i => (JsonNode)new JsonObject
        {
            ["id"] = i.Id, ["name"] = i.Name, ["service"] = preview ? i.Service : null,
            ["status"] = i.Status, ["health"] = i.Health
        }).ToArray());

    async Task<JsonObject> Lifecycle(string action, JsonObject input, Selection s, Preview? prior, CancellationToken ct)
    {
        if (action == "discard-action") return new();
        Approve(input);
        var previewing = action == "preview-action";
        Operation operation;
        string? service = null;
        if (previewing)
        {
            operation = Field(input, "operation") switch
            {
                "Start" => Operation.Start,
                "Stop" => Operation.Stop,
                "Restart" => Operation.Restart,
                _ => throw new Failure(400)
            };
            switch (Field(input, "scope"))
            {
                case "project" when input.Count == 4: break;
                case "service" when input.Count == 5:
                    service = Field(input, "service");
                    if (ComposeLabels.Name(service) == null) throw new Failure(400);
                    break;
                default: throw new Failure(400);
            }
        }
        else
        {
            if (input.Count != 3 || prior == null || Field(input, "ticket") != prior.Ticket.ToString("N"))
                throw new Failure(409);
            operation = prior.Operation;
        }

        await document!.SaveAsync(document.Text, ct);
        if (!previewing)
        {
            var result = await s.Projects.ConfirmAsync(prior!.Ticket, ct);
            if (result.Generation != s.Lease.Generation) throw new Failure(409);
            var after = result.Value?.Reconciliation;
            return new()
            {
                ["state"] = result.State.ToString(), ["exit"] = result.Value?.ExitCode,
                ["observed"] = after?.Generation == result.Generation && after.Value != null
                    ? Rows(after.Value.Instances, false) : null
            };
        }

        {
            var result = await s.Projects.PreviewAsync(s.Binding, operation, service == null ? [] : [service],
                trusted: true, token: ct, wholeProject: service == null);
            ct.ThrowIfCancellationRequested();
            if (result.Generation != s.Lease.Generation) throw new Failure(409);
            if (result.State != State.Ready || result.Value is not { } preview)
                return new() { ["state"] = result.State.ToString() };
            var response = new JsonObject
            {
                ["generation"] = result.Generation.ToString(), ["state"] = "Ready", ["ticket"] = preview.Ticket.ToString("N"),
                ["expires"] = preview.Expires.ToUnixTimeMilliseconds(), ["targets"] = Rows(preview.Targets, true)
            };
            actionPlan = preview;
            return response;
        }
    }
}
