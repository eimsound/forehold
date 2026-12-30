using System.Text.Json.Nodes;
using Forehold.Application;
using Forehold.Clusters;
using Forehold.Connections;
using Forehold.Hosting;

namespace Forehold.Service;

internal sealed partial class KubeGateway(ServerProfiles profiles,
    IWebStreamIssuer? streams = null) : IAsyncDisposable
{
    readonly TaskRegistry tasks = new();
    DesktopSlot? slot;
    ClusterSession? session;
    string fingerprint = "";
    long? retry;
    bool disposed;

    static string String(JsonObject request, string key, int max = 253, bool empty = false) =>
        request[key] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length <= max &&
        (empty || !string.IsNullOrWhiteSpace(s)) && !s.Any(char.IsControl) ? s : throw new Failure(400);

    static T Required<T>(JsonObject request, string key) where T : struct =>
        request[key] is JsonValue v && v.TryGetValue<T>(out var value) ? value : throw new Failure(400);

    static JsonObject Result(State state) => new() { ["state"] = state.ToString() };
    async Task CheckPin(CancellationToken ct)
    {
        var profile = session!.Lease.Profile;
        profiles.Check(profile);
        await using var preview = new DesktopSlot(new());
        var choices = (await preview.CandidatesAsync(profile, ct)).Candidates;
        if (Convert.ToHexString(choices.Fingerprint.Span) != fingerprint) throw new Failure(403);
    }

    static JsonObject Identity(Candidate c) => new()
    {
        ["context"] = c.Context, ["cluster"] = c.Cluster, ["user"] = c.User, ["namespace"] = c.Namespace,
        ["server"] = c.Server, ["embeddedCa"] = c.EmbeddedCa, ["supported"] = c.Supported
    };

    async Task<JsonObject> Preview(JsonObject request, bool import, CancellationToken ct)
    {
        var path = Path.GetFullPath(String(request, "path", 4096));
        await using var preview = new DesktopSlot(new());
        var choices = (await preview.CandidatesAsync(Profile.Create(path), ct)).Candidates;
        var pin = Convert.ToHexString(choices.Fingerprint.Span);
        if (import)
        {
            if (String(request, "fingerprint", 64) != pin) throw new Failure(409);
            var names = request.Strings("contexts") ?? throw new Failure(400);
            if (names.Except(choices.Candidates.Where(c => c.Supported).Select(c => c.Context)).Any()) throw new Failure(400);
            return profiles.Import(path, names);
        }
        return new() { ["path"] = path, ["fingerprint"] = pin, ["contexts"] = new JsonArray(choices.Candidates.Select(Identity).ToArray()) };
    }

    async Task<JsonObject> Review(JsonObject request, CancellationToken ct)
    {
        var profile = profiles.Resolve(request, "cluster");
        await Close();
        slot = new(tasks);
        try
        {
            session = await slot.OpenClusterAsync(profile, (string?)request["fingerprint"], ct);
            var choices = session.Candidates;
            fingerprint = Convert.ToHexString(choices.Fingerprint.Span);
            var candidate = choices.Candidates.SingleOrDefault(c => c.Context == profile.Context && c.Supported)
                ?? throw new Failure(403);
            return new()
            {
                ["lease"] = session.Lease.Generation.ToString("N"), ["identity"] = Identity(candidate),
                ["fingerprint"] = fingerprint, ["canScale"] = true, ["canCreateWorkload"] = true,
                ["canApplyWorkload"] = true, ["canDeleteWorkload"] = true, ["canReadYaml"] = true,
                ["canUpdateYaml"] = true, ["canFollow"] = true, ["canExec"] = true,
                ["canForward"] = true, ["logs"] = true
            };
        }
        catch { await Close(); throw; }
    }

    public async Task<JsonObject> Handle(string action, JsonObject request, CancellationToken ct)
    {
        try
        {
            if (disposed) throw new Failure(409);
            ct.ThrowIfCancellationRequested();
            switch (action)
            {
                case "catalog":
                    return new() { ["paths"] = new JsonArray(profiles.All.Where(p => p.Target is KubeconfigTarget).Select(p => p.LocalPath).Distinct()
                        .Order(StringComparer.Ordinal).Select(s => (JsonNode)s).ToArray()) };
                case "preview" or "import": return await Preview(request, action == "import", ct);
                case "review": return await Review(request, ct);
                // Revocation or a failed replacement can retire the lease before browser cleanup.
                case "disconnect" when session == null:
                    if (!Guid.TryParseExact(String(request, "lease", 32), "N", out _)) throw new Failure(400);
                    return new();
            }

            var owner = session;
            if (owner == null || String(request, "lease", 32) != owner.Lease.Generation.ToString("N"))
                throw new Failure(409);
            if (action == "disconnect") { await Close(); return new(); }
            if (owner.Lease.Lifetime.IsCancellationRequested) { await Close(); return Result(State.Unauthorized); }
            profiles.Check(owner.Lease.Profile);
            if (action == "approve" && !owner.Active) return Result(await owner.ApproveAsync(ct));
            if (!owner.Active) throw new Failure(409);
            ApplyChanges();

            if (action == "workload-close") return CloseWorkload(request);
            if (action == "close-yaml")
            {
                if (handle == String(request, "document", 32))
                {
                    if (workload?.Review?.Action == WorkloadAction.Apply) ForgetWorkload();
                    baseline = null;
                    handle = null;
                }
                return new();
            }
            if (action is "stream-preview" or "read-yaml" or "scale" or "resolve") streamPreview = null;
            if (action is "workload-prepare" or "workload-preview" or "stream-preview" or "read-yaml" or "dry-run-yaml" or "save-yaml" or "scale" or "resolve")
                ForgetWorkload();
            if (action == "save-yaml") ForgetStreams();
            if (action is not ("stop" or "status") && retry is long since &&
                TimeProvider.System.GetElapsedTime(since) < TimeSpan.FromSeconds(2))
            {
                if (action == "workload-confirm") ForgetWorkload();
                if (action == "stream-confirm") streamPreview = null;
                return Result(State.Throttled);
            }
            var result = action switch
            {
                "groups" or "discover" or "list" or "related" or "metrics" or "detail" or "lookup" or "check-changes" or "subscribe" =>
                    await Read(owner, action, request, ct),
                "read-yaml" => await ReadYaml(owner, request, ct),
                "dry-run-yaml" or "save-yaml" => await EditYaml(owner, request, action == "save-yaml", ct),
                "workload-prepare" or "workload-preview" =>
                    await ReviewWorkload(owner, request, action == "workload-prepare", ct),
                "workload-confirm" => await ConfirmWorkload(owner, request, ct),
                "stream-preview" => PreviewStream(owner, request),
                "stream-confirm" => await ConfirmStream(owner, request, ct),
                "logs" => await Logs(owner, request, ct),
                "evict" or "rollout" or "aggregate-logs" => await Execute(owner, action, request, ct),
                "scale" => await Scale(owner, request, ct),
                "confirm" => await Confirm(owner, request, ct),
                "resolve" => await Resolve(owner, request, ct),
                "start" => await Start(owner, request, ct),
                "stop" => await Stop(owner, request, ct),
                "status" => Status(owner),
                _ => throw new Failure(404)
            };
            if ((string?)result["state"] is "Throttled" or "Unavailable") retry = TimeProvider.System.GetTimestamp();
            if ((string?)result["state"] == "Unauthorized") await Close();
            return result;
        }
        catch (Exception e) when (e is ArgumentException or FormatException or InvalidDataException) { throw new Failure(400); }
        catch (Failure) { throw; }
        catch (OperationCanceledException) { throw new Failure(408); }
        catch (UnauthorizedAccessException) { throw new Failure(403); }
        catch (System.Security.Cryptography.CryptographicException) { throw new Failure(403); }
        catch { throw new Failure(502); }
    }

    async Task Close()
    {
        ForgetYaml();
        ForgetStreams();
        StopWatch();
        watch = namespaceWatch = null;
        namespaceObservation = null;
        session = null;
        retry = null;
        selection = null;
        pending = null;
        foreach (var key in listeners.Keys.ToArray()) RemoveListener(key);
        var old = slot;
        slot = null;
        if (old != null) await old.DisposeAsync();
    }

    public async ValueTask DisposeAsync()
    {
        disposed = true;
        await Close();
    }
}
