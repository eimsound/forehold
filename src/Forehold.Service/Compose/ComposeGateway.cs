using Forehold.Application;
using Forehold.Projects;
using System.Text.Json;
using System.Text.Json.Nodes;
using Forehold.Connections;
using Forehold.Desktop.Manifests;
using Binding = Forehold.Projects.Binding;
using Forehold.Runtime;

namespace Forehold.Service;

// The workspace serializes requests. At most one reviewed binding, open baseline and pending test per tab.
internal sealed partial class ComposeGateway(ServerProfiles profiles) : IAsyncDisposable
{
    readonly Session session = new();
    readonly DesktopSlot slot = new(new());
    sealed record Selection(Binding Binding, string File, SessionLease Lease, EngineSession? Engine, Projects.Projects Projects);
    Selection? selected;
    ComposeDocument? document;
    string? revision;
    (string Token, string Text, long Started)? pending;
    bool disposed;

    static string Ticket() => Guid.NewGuid().ToString("N");

    static string Field(JsonObject input, string name) =>
        input[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : throw new Failure(400);

    static void Approve(JsonObject input)
    {
        if (input["approved"] is not JsonValue value || !value.TryGetValue<bool>(out var approved) || !approved)
            throw new Failure(403);
    }

    static string Draft(JsonObject input)
    {
        // Base64 keeps even 1 MiB of JSON escape-heavy YAML below the host's 2 MiB request limit.
        var bytes = Convert.FromBase64String(Field(input, "data"));
        if (bytes.Length > ComposeDocument.MaxBytes) throw new Failure(400);
        var text = ComposeDocument.Decode(bytes);
        if (text.Contains('\r') || text.StartsWith('\uFEFF'))
            throw new Failure(400);
        return text;
    }

    async Task Verify(Selection s, CancellationToken ct)
    {
        profiles.Check(s.Lease.Profile);
        s.Lease.ThrowIfExpired();
        if (s.Engine != null && await s.Engine.EngineIdentityAsync(ct) != s.Lease.Identity ||
            (s.Engine?.OperationFingerprint() ?? RuntimeClient.SocketFingerprint(s.Lease.Endpoint)) != s.Lease.Fingerprint)
            throw new Failure(409);
    }

    async Task<JsonObject> Review(JsonObject input, CancellationToken ct)
    {
        await Close();
        try { return await OpenReview(input, ct); }
        catch { await Close(); throw; }
    }

    async Task Close()
    {
        Reset();
        if (slot.Current is { } current) await slot.DisconnectAsync(current);
    }

    async Task<JsonObject> OpenReview(JsonObject input, CancellationToken ct)
    {
        var profile = profiles.Resolve(input, Field(input, "kind"));
        var containerd = profile.Target is SocketTarget { Kind: SocketKind.Containerd };
        var review = containerd ? null : new EngineReview(profile);
        var engine = review == null ? null : await slot.OpenEngineAsync(profile, review, ct);
        var endpoint = review?.Endpoint ?? profile.LocalPath;
        string Pin() => engine?.OperationFingerprint() ?? RuntimeClient.SocketFingerprint(endpoint);
        var pin = Pin();
        var identity = engine == null ? "containerd/" + Uri.EscapeDataString(pin) : await engine.EngineIdentityAsync(ct);
        var lease = session.Activate(profile, endpoint, identity, pin, readOnly: false);
        var tls = review?.Target as TlsTarget;
        var files = input.Strings("files") ?? [Field(input, "file")];
        if (files.Length == 0) throw new Failure(400);
        var file = (string?)input["selected"] ?? files[0];
        // Podman identities contain separately escaped hostname and graph-root components.
        var engineId = identity[(identity.IndexOf('/') + 1)..];
        if (review?.Kind != EngineKind.Podman) engineId = Uri.UnescapeDataString(engineId);
        var binding = new Binding(Field(input, "docker"), endpoint, engineId,
            Field(input, "directory"), Field(input, "project"), [.. files], (string?)input["environmentFile"] ?? "",
            [.. input.Strings("profiles") ?? []])
        {
            Namespace = profile.PreferredNamespace ?? "default",
            TlsCaFile = tls?.CaFile ?? "", TlsCertFile = tls?.CertificateFile ?? "", TlsKeyFile = tls?.KeyFile ?? ""
        };
        if (input.Strings("environmentFiles") is { } env)
            binding = binding with { EnvironmentFiles = [.. env] };
        binding = binding.Resolve();
        var text = ComposeDocument.Review(lease, binding, file, ComposeWords.For((string?)input["language"] == "zh-Hans"));
        var selection = new Selection(binding, file, lease, engine,
            new(lease.Generation, lease.Lifetime, writable: true, socketCurrent: () => Pin() == pin));
        await Verify(selection, ct);
        var cliAvailable = File.Exists(binding.Docker);
        selected = selection;
        revision = Ticket();
        return new()
        {
            ["revision"] = revision, ["review"] = text, ["fingerprint"] = pin, ["identity"] = identity,
            ["name"] = Path.GetFileName(file), ["binding"] = JsonSerializer.SerializeToNode(binding, ComposeJson.Default.Binding),
            ["actions"] = cliAvailable ? new JsonArray(Enum.GetNames<Operation>().Select(op => (JsonNode)op).ToArray()) : new JsonArray(),
            ["save"] = true, ["test"] = cliAvailable
        };
    }

    public async Task<JsonObject> Handle(string action, JsonObject request, CancellationToken ct)
    {
        // Any subsequent request consumes the pending action, even if authorization fails.
        var prior = actionPlan;
        actionPlan = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            if (disposed) throw new Failure(410);
            if (deployment is Guid deployTicket && action != "confirm-deployment")
            {
                selected?.Projects.DiscardDeployment(deployTicket);
                deployment = null;
            }
            if (action == "review") return await Review(request, ct);
            if (action is not ("open" or "save" or "prepare-test" or "test" or "close" or "preview-action" or "confirm-action" or "discard-action"
                or "deployment-pins" or "preview-deployment" or "confirm-deployment" or "discard-deployment")) throw new Failure(404);
            if (selected is not { } s || Field(request, "revision") != revision) throw new Failure(409);
            if (action == "close")
            {
                await Close();
                return new();
            }

            var approval = pending;
            pending = null;
            await Verify(s, ct);
            if (action == "open")
            {
                if (document != null || request.Count != 2) throw new Failure(409);
                Approve(request);
                document = await ComposeDocument.OpenAsync(s.Lease, s.Binding, s.File, true, ct);
                revision = Ticket();
                return new() { ["revision"] = revision, ["text"] = document.Text };
            }
            if (document == null) throw new Failure(409);
            if (action is "preview-action" or "confirm-action" or "discard-action")
                return await Lifecycle(action, request, s, prior, ct);
            if (action.Contains("deployment", StringComparison.Ordinal))
                return await Deployment(action, request, s, ct);
            if (action == "test")
            {
                Approve(request);
                if (request.Count != 3 || approval is not { } test || Field(request, "ticket") != test.Token)
                    throw new Failure(409);
                if (TimeProvider.System.GetElapsedTime(test.Started) > TimeSpan.FromMinutes(2)) throw new Failure(410);
                var code = await document.TestAsync(test.Text, true, ct);
                return new() { ["code"] = code };
            }
            if (request.Count != 2) throw new Failure(400);
            var text = Draft(request);
            if (action == "prepare-test")
            {
                var ticket = Ticket();
                pending = (ticket, text, TimeProvider.System.GetTimestamp());
                return new() { ["ticket"] = ticket };
            }
            document = await document.SaveAsync(text, ct);
            revision = Ticket();
            return new() { ["revision"] = revision };
        }
        catch (Failure) { throw; }
        catch (OperationCanceledException) { throw; }
        catch (ManifestCommitException) { Reset(); throw new Failure(412); }
        catch (ManifestConflictException) { Reset(); throw new Failure(409); }
        catch (UnauthorizedAccessException) { throw new Failure(403); }
        catch (TimeoutException) { throw new Failure(504); }
        catch (Exception e) when (e is ArgumentException or FormatException or InvalidDataException or JsonException)
        { throw new Failure(400); }
        catch { throw new Failure(502); }
    }

    void Reset()
    {
        if (session.Current is { } lease) session.Invalidate(lease);
        deployment = null;
        selected = null;
        pending = null;
        document = null;
        revision = null;
    }

    public async ValueTask DisposeAsync()
    {
        disposed = true;
        Reset();
        session.Dispose();
        await slot.DisposeAsync();
        actionPlan = null;
    }
}
