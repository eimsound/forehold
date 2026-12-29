using System.Net;
using System.Text.Json.Nodes;
using Forehold.Clusters;

namespace Forehold.Desktop.Cluster;

internal sealed partial class SessionIO : IManifestIO
{
    static JsonObject ManifestRequest(ManifestTarget t) => new()
    {
        ["group"] = t.Group, ["version"] = t.Version, ["resource"] = t.Resource,
        ["kind"] = t.Kind, ["namespace"] = t.Namespace, ["name"] = t.Name,
        ["uid"] = t.Uid, ["revision"] = t.Revision, ["approved"] = true
    };

    public async Task<Reply> EvictPodAsync(Reference pod)
    {
        var request = Target(pod);
        request["approved"] = true;
        return new() { State = Status(await Post("evict", request)) };
    }

    public async Task<Reply> RolloutAsync(ManifestTarget target, Rollout action, string? template)
    {
        var request = ManifestRequest(target);
        request["action"] = action.ToString();
        request["template"] = template;
        return new() { State = Status(await Post("rollout", request)) };
    }

    public async Task<IReadOnlyList<Clusters.PodLog>> AggregateLogsAsync(string ns, string container, LogOptions options,
        string labelSelector, string ownerUid)
    {
        var response = await Post("aggregate-logs", new()
        {
            ["namespace"] = ns, ["container"] = container, ["selector"] = labelSelector, ["ownerUid"] = ownerUid,
            ["previous"] = options.Previous, ["timestamps"] = options.Timestamps,
            ["tailLines"] = options.TailLines, ["sinceSeconds"] = options.SinceSeconds
        });
        if (Status(response) != State.Ok) throw new InvalidOperationException();
        return response["logs"]!.AsArray().Select(item =>
        {
            var entry = item!.AsObject();
            var result = new Reply
            {
                State = Status(entry), Log = System.Text.Encoding.UTF8.GetBytes((string)entry["text"]!),
                Diagnostic = (string?)entry["diagnostic"] ?? ""
            };
            return new Clusters.PodLog(Parse(entry["pod"]), result);
        }).ToArray();
    }

    async Task<JsonObject> ManifestPost(string action, JsonObject body)
    {
        try { return await Post(action, body); }
        catch (HttpRequestException e) when (e.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.Forbidden)
        {
            // Changed pin, or an expired server workspace.
            selection.Invalidate(Lease);
            return new() { ["state"] = State.Unauthorized.ToString() };
        }
    }

    public async Task<ManifestResult> ReadManifestAsync(ManifestTarget target)
    {
        var reply = await ManifestPost("read-yaml", ManifestRequest(target));
        return Status(reply) == State.Ok ? new(State.Ok, Wrap(target, reply)) : new(Status(reply));
    }

    ManifestDocument Wrap(ManifestTarget target, JsonObject reply)
    {
        if ((string?)reply["revision"] != target.Revision || string.IsNullOrEmpty(target.Revision))
            throw new InvalidDataException();
        string? handle = applyDocument = (string?)reply["document"];
        bool editable = (bool)reply["editable"]! && handle != null;
        return new(target, (string)reply["yaml"]!, editable, async (draft, save) =>
        {
            var request = ManifestRequest(target);
            request["document"] = handle;
            request["yaml"] = draft;
            var result = await ManifestPost(save ? "save-yaml" : "dry-run-yaml", request);
            var state = Status(result);
            if (!save) return new(state, preview: state == State.Ok ? (string)result["yaml"]! : null);
            if (state != State.Submitted)
            {
                handle = (string?)result["document"] ?? handle;
                return new(state);
            }
            // Lease expiry can withhold the replacement document after an accepted save.
            handle = null;
            if (Lease.Lifetime.IsCancellationRequested || (string?)result["revision"] is not { Length: > 0 } revision)
                return new(state);
            var next = target.Clone();
            next.Revision = revision;
            return new(state, Wrap(next, result));
        }, () =>
        {
            if (applyDocument == handle) applyDocument = null;
            if (handle != null && !Lease.Lifetime.IsCancellationRequested) _ = ReleaseManifest(handle);
        });
    }

    async Task ReleaseManifest(string handle)
    {
        try
        {
            await Channel.Post("kube/close-yaml", new() { ["lease"] = remote, ["document"] = handle });
        }
        catch { /* Tab expiry, replacement and disconnect also retire this baseline. */ }
    }
}
