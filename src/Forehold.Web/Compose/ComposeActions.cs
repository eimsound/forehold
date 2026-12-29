using System.Collections.Immutable;
using System.Text.Json.Nodes;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    sealed partial class ServiceComposeHost
    {
        bool previewRequested;

        public void ReleaseWriter()
        {
            if (!previewRequested) return;
            previewRequested = false;
            _ = DiscardAction(revision);
        }

        async Task DiscardAction(string revision)
        {
            try { await channel.Post("compose/discard-action", new() { ["revision"] = revision }); }
            catch { /* Tickets also expire on the service. */ }
        }

        static ImmutableArray<ReplicaInfo> Rows(JsonNode? rows) => rows == null ? [] :
            [.. rows.AsArray().Select(t => new ReplicaInfo(t!["id"]!.GetValue<string>(),
                t["service"]?.GetValue<string>(), t["name"]?.GetValue<string>(),
                t["status"]!.GetValue<string>(), t["health"]?.GetValue<string>()))];

        public async Task<ActionPreview?> PreviewAction(Choice choice, CancellationToken token)
        {
            var input = new JsonObject
            {
                ["revision"] = revision, ["approved"] = true, ["operation"] = choice.Operation.ToString(),
                ["scope"] = choice.Service == null ? "project" : "service"
            };
            if (choice.Service != null) input["service"] = choice.Service;
            previewRequested = true;
            var result = await channel.Post("compose/preview-action", input, token);
            if (result["state"]!.GetValue<string>() != "Ready") return null;
            return new(choice, result["ticket"]!.GetValue<string>(), result["generation"]!.GetValue<string>(),
                DateTimeOffset.FromUnixTimeMilliseconds(result["expires"]!.GetValue<long>()), Rows(result["targets"]));
        }

        public async Task<ActionOutcome> ConfirmAction(ActionPreview plan, CancellationToken token)
        {
            var result = await channel.Post("compose/confirm-action", new()
            {
                ["revision"] = revision, ["approved"] = true, ["ticket"] = plan.Ticket
            }, token);
            previewRequested = false;
            var state = result["state"]!.GetValue<string>();
            return new(Enum.TryParse<Projects.State>(state, out var parsed) && Enum.IsDefined(parsed) && parsed.ToString() == state
                ? parsed : Projects.State.Unknown, result["exit"]?.GetValue<int>(), Rows(result["observed"]));
        }
    }
}
