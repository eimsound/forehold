using System.Text;
using System.Text.Json.Nodes;
using Forehold.Clusters;

namespace Forehold.Desktop.Cluster;

internal sealed partial class SessionIO : IWorkloadIO
{
    static readonly UTF8Encoding StrictUtf8 = new(false, true);
    string? applyDocument;

    static ManifestTarget WorkloadTarget(JsonNode? value)
    {
        if (value is not JsonObject t || t.Count != 8) throw new InvalidDataException();
        return new()
        {
            Group = (string)t["group"]!, Version = (string)t["version"]!, Resource = (string)t["resource"]!,
            Kind = (string)t["kind"]!, Namespace = (string)t["namespace"]!, Name = (string)t["name"]!,
            Uid = (string)t["uid"]!, Revision = (string)t["revision"]!
        };
    }

    public Task<(State State, WorkloadDiff? Diff)> PreviewWorkloadAsync(WorkloadAction action,
        ManifestTarget? target, string yaml) => ReviewWorkloadAsync(action, target, yaml, prepare: false);

    public Task<(State State, WorkloadDiff? Diff)> PrepareWorkloadAsync(WorkloadAction action,
        ManifestTarget? target, string yaml) => ReviewWorkloadAsync(action, target, yaml, prepare: true);

    async Task<(State State, WorkloadDiff? Diff)> ReviewWorkloadAsync(WorkloadAction action,
        ManifestTarget? target, string yaml, bool prepare)
    {
        if (action is not (WorkloadAction.Create or WorkloadAction.Apply or WorkloadAction.Delete) ||
            prepare && action == WorkloadAction.Apply ||
            (action == WorkloadAction.Create) != (target == null) ||
            (action == WorkloadAction.Delete) != (yaml.Length == 0)) return (State.Invalid, null);
        // Reject invalid UTF-16 before JSON encoding can replace it in an approved draft.
        try
        {
            if (yaml.Length > ClusterClient.ManifestLimit || StrictUtf8.GetByteCount(yaml) > ClusterClient.ManifestLimit)
                return (State.Limit, null);
        }
        catch (EncoderFallbackException) { return (State.Invalid, null); }
        var body = target == null ? new JsonObject { ["approved"] = true } : ManifestRequest(target);
        body["action"] = action.ToString();
        if (action == WorkloadAction.Apply)
        {
            if (applyDocument == null) return (State.Expired, null);
            body["document"] = applyDocument;
        }
        if (action != WorkloadAction.Delete) body["yaml"] = yaml;
        JsonObject reply;
        try { reply = await ManifestPost(prepare ? "workload-prepare" : "workload-preview", body); }
        catch (HttpRequestException e) when (prepare && e.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return (State.Unsupported, null);
        }
        var state = Status(reply);
        if (state != State.Ok) return (state, null);
        var id = (string?)reply["review"];
        if (!Guid.TryParseExact(id, "N", out var key) || key == Guid.Empty) throw new InvalidDataException();
        int consumed = 0;
        ManifestTarget selected;
        try
        {
            selected = WorkloadTarget(reply["target"]);
            var before = (string?)reply["before"];
            var after = (string?)reply["after"];
            var expires = DateTimeOffset.FromUnixTimeMilliseconds((long)reply["expires"]!);
            if (reply.Count != 7 || (string?)reply["action"] != action.ToString() ||
                before == null || after == null ||
                (prepare || action == WorkloadAction.Create) != (before.Length == 0) ||
                (prepare || action == WorkloadAction.Delete) != (after.Length == 0) ||
                (target == null ? selected.Uid != "" || selected.Revision != "" : !target.Equals(selected)))
                throw new InvalidDataException();
            return (state, new(selected, before, after, expires, Confirm, Discard));
        }
        catch { Discard(); return (State.Invalid, null); }

        async Task<(State, ManifestTarget?)> Confirm()
        {
            if (Interlocked.Exchange(ref consumed, 1) != 0) return (State.Expired, null);
            try
            {
                var response = await ManifestPost("workload-confirm", new()
                {
                    ["action"] = action.ToString(), ["review"] = id, ["confirmed"] = true
                });
                var status = Status(response);
                if (status != State.Submitted)
                    return (status is State.Invalid or State.Denied or State.Unauthorized or State.Missing or State.Changed
                        or State.Unsupported or State.Limit or State.Unavailable or State.Throttled or State.Expired
                        or State.PreviewFailed or State.Conflict ? status : State.Uncertain, null);
                if (response.Count != 2) return (State.Uncertain, null);
                var actual = WorkloadTarget(response["target"]);
                var expected = selected.Clone();
                if (action == WorkloadAction.Create) expected.Uid = actual.Uid;
                if (action != WorkloadAction.Delete) expected.Revision = actual.Revision;
                if (!expected.Equals(actual) || string.IsNullOrWhiteSpace(actual.Uid) ||
                    string.IsNullOrWhiteSpace(actual.Revision)) return (State.Uncertain, null);
                return (status, actual);
            }
            catch
            {
                _ = ReleaseWorkload(id);
                return (State.Uncertain, null);
            }
        }

        void Discard()
        {
            if (Interlocked.Exchange(ref consumed, 1) == 0) _ = ReleaseWorkload(id);
        }
    }

    async Task ReleaseWorkload(string id)
    {
        try { await Channel.Post("kube/workload-close", new() { ["lease"] = remote, ["review"] = id }); }
        catch { /* Expiry, replacement and disconnect also retire this review. */ }
    }
}
