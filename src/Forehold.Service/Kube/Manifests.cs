using System.Text;
using System.Text.Json.Nodes;
using Forehold.Application;
using Forehold.Clusters;

namespace Forehold.Service;

internal sealed partial class KubeGateway
{
    static readonly UTF8Encoding ManifestUtf8 = new(false, true);

    // Only projected identities from the latest list or explicit single-object read.
    // Workspace requests are serialized per tab. A replacement retires its predecessor.
    sealed record Observed(long Time, string Group, string Version, string Resource,
        HashSet<(string Namespace, string Name, string Uid, string Revision)> Rows);
    Observed? observed, detailObservation, namespaceObservation;
    ClusterManifest? baseline;
    string? handle;

    void ForgetYaml(ManifestTarget? target = null)
    {
        ForgetWorkload();
        if (target is { Group: "", Version: "v1", Resource: "namespaces" }) namespaceObservation = null;
        observed = detailObservation = null;
        baseline = null;
        handle = null;
    }

    void RememberYaml(Request query, Reply reply)
    {
        if (query.Operation == Operation.Metrics) return;
        var page = new Observed(TimeProvider.System.GetTimestamp(), query.Group, query.Version, query.Resource,
            reply.Rows.Select(r => (r.Namespace, r.Name, r.Uid, r.Revision)).ToHashSet());
        if (query.Operation == Operation.Detail) detailObservation = page;
        else if (query.Operation == Operation.List && (query.Group, query.Version, query.Resource) == ("", "v1", "namespaces"))
            namespaceObservation = page;
        else observed = page;
    }

    ManifestTarget YamlTarget(JsonObject request)
    {
        if (!Required<bool>(request, "approved")) throw new Failure(403);
        return new()
        {
            Namespace = String(request, "namespace", 63, true), Name = Segment(request, "name"),
            Group = Segment(request, "group"), Version = Segment(request, "version"),
            Resource = Segment(request, "resource"), Kind = String(request, "kind"),
            Uid = String(request, "uid", 256), Revision = String(request, "revision", 256)
        };
    }

    JsonObject Publish(State state, ClusterManifest? document)
    {
        var result = Result(state);
        if (document != null)
        {
            result["revision"] = document.Target.Revision;
            result["yaml"] = document.Yaml;
            result["editable"] = document.CanUpdate;
            if (document.CanUpdate || session!.CanApplyWorkload)
            {
                baseline = document;
                result["document"] = handle = Id();
            }
        }
        return result;
    }

    async Task ManifestPin(CancellationToken ct)
    {
        try { await CheckPin(ct); }
        catch
        {
            await Close();
            throw new Failure(403);
        }
    }

    bool FreshYaml(ManifestTarget t)
    {
        bool FreshTarget(Observed? page) => page != null &&
            (page.Group, page.Version, page.Resource) == (t.Group, t.Version, t.Resource) &&
            page.Rows.Contains((t.Namespace, t.Name, t.Uid, t.Revision)) &&
            TimeProvider.System.GetElapsedTime(page.Time) < TimeSpan.FromSeconds(30);
        return FreshTarget(observed) || FreshTarget(detailObservation) || FreshTarget(namespaceObservation);
    }

    async Task<JsonObject> ReadYaml(ClusterSession owner, JsonObject request, CancellationToken ct)
    {
        var t = YamlTarget(request);
        if (!FreshYaml(t))
            return Result(State.Expired);
        baseline = null;
        handle = null;
        pending = null;
        await ManifestPin(ct);
        var (state, document) = await owner.ReadManifestAsync(t, ct);
        if (state is State.Changed or State.Missing or State.Conflict) { ForgetYaml(t); selection = null; }
        return Publish(state, document);
    }

    static State Draft(JsonObject request, out string yaml)
    {
        yaml = "";
        if (request["yaml"] is not JsonValue value) return State.Invalid;
        try
        {
            if (!value.TryGetValue(out string? draft) || string.IsNullOrWhiteSpace(draft)) return State.Invalid;
            yaml = draft;
            if (yaml.Length > ClusterClient.ManifestLimit || ManifestUtf8.GetByteCount(yaml) > ClusterClient.ManifestLimit)
                return State.Limit;
        }
        // Lone surrogates fail during JSON string decoding or strict UTF-8 sizing.
        catch (Exception e) when (e is InvalidOperationException or EncoderFallbackException)
        {
            return State.Invalid;
        }
        return State.Ok;
    }

    async Task<JsonObject> EditYaml(ClusterSession owner, JsonObject request, bool save, CancellationToken ct)
    {
        var target = YamlTarget(request);
        if (baseline is not { CanUpdate: true } doc || handle != String(request, "document", 32)
            || !target.Equals(doc.Target)) return Result(State.Expired);
        var check = Draft(request, out var yaml);
        if (check != State.Ok) return Result(check);

        await ManifestPin(ct);
        if (save)
        {
            // Consume before dispatch, even for a disconnect or ambiguous result.
            var page = observed;
            var detail = detailObservation;
            ForgetYaml(target);
            selection = null;
            pending = null;
            var (state, next) = await owner.SaveManifestAsync(doc, yaml, ct);
            var result = Publish(state, next);
            // A definitive rejection may be corrected. Rotate the handle for a new decision.
            if (next == null && doc.CanUpdate)
            {
                observed = page;
                detailObservation = detail;
                baseline = doc;
                result["document"] = handle = Id();
            }
            return result;
        }

        var (status, preview) = await owner.DryRunManifestAsync(doc, yaml, ct);
        var response = Result(status);
        if (status == State.Ok) response["yaml"] = preview;
        if (!doc.CanUpdate) { ForgetYaml(target); selection = null; pending = null; }
        return response;
    }
}
