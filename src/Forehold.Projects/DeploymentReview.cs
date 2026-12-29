using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Forehold.Projects;

public sealed partial class Projects
{
    static void UniqueKeys(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                Require(keys.Add(property.Name), State.Unsupported);
                UniqueKeys(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var child in element.EnumerateArray()) UniqueKeys(child);
    }

    static JsonDocument Config(string json, string project)
    {
        var doc = JsonDocument.Parse(json);
        try
        {
            var root = doc.RootElement;
            UniqueKeys(root);
            Require(Field(root, "name") is not string name || name == project, State.Stale);
            Require(root.GetProperty("services").ValueKind == JsonValueKind.Object, State.Unsupported);
            return doc;
        }
        catch
        {
            doc.Dispose();
            throw;
        }
    }

    async Task<ImmutableArray<Instance>> Members(DeploymentCli runner, Binding b, CancellationToken ct)
    {
        async Task<(int, string)> Read(string exe, string directory, IReadOnlyList<string> args, CancellationToken token)
            => (0, await runner.Read(args, token));
        var reader = new Projects(generation, lifetime, cli: Read);
        return await reader.Inventory(b.Docker, b.Directory, b.Host, b, ct);
    }

    // The host resolves local, inline and remote builds. Pin local Dockerfiles
    // when available without walking ignored files or fetching remote contexts.
    static string ConfigDigest(string json, JsonElement services)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes(json));
        foreach (var service in services.EnumerateObject())
        {
            if (!service.Value.TryGetProperty("build", out var build) || build.ValueKind != JsonValueKind.Object ||
                Field(build, "context") is not string context || !Path.IsPathFullyQualified(context) ||
                build.TryGetProperty("dockerfile_inline", out _)) continue;
            var dockerfile = Path.GetFullPath(Field(build, "dockerfile") ?? "Dockerfile", context);
            if (!File.Exists(dockerfile)) continue;
            var target = File.ResolveLinkTarget(dockerfile, returnFinalTarget: true);
            using var file = RegularFile.Read(target?.FullName ?? dockerfile);
            hash.AppendData(SHA256.HashData(file));
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    async Task<Review> Preflight(DeploymentApproval approval, DeploymentRequest request,
        string[] args, IProgress<DeploymentStage>? progress, CancellationToken ct, string? expectedPin = null)
    {
        progress?.Report(DeploymentStage.Checking);
        var b = approval.Binding;
        var runner = new DeploymentCli(approval, socketCurrent!, ct);
        Require(expectedPin == null || expectedPin == runner.Pin, State.Stale);
        await runner.VerifyEngine(ct);
        var config = await runner.Config(ct);
        using var doc = Config(config, b.Project);
        var definitions = doc.RootElement.GetProperty("services");
        var services = definitions.EnumerateObject().Select(s => s.Name).Order(StringComparer.Ordinal).ToImmutableArray();
        Require(request.Service == null || services.Contains(request.Service));
        ImmutableArray<string> selected = request.Service == null ? services : [request.Service];
        var targets = selected.Where(s => request.Operation switch
        {
            DeploymentOperation.Build => definitions.GetProperty(s).TryGetProperty("build", out _),
            DeploymentOperation.Pull => definitions.GetProperty(s).TryGetProperty("image", out _),
            _ => true
        }).ToImmutableArray();
        Require(targets.Length > 0, State.Unsupported);
        var members = await Members(runner, b, ct);
        Require(approval.Origin == DeploymentOrigin.Import ? members.IsEmpty : !members.IsEmpty, State.Stale);
        if (request.Operation == DeploymentOperation.Down) Require(!members.IsEmpty, State.Unsupported);

        progress?.Report(DeploymentStage.DryRun);
        if (request is { Operation: DeploymentOperation.Pull, Scope: DeploymentScope.Project } &&
            targets.Length != services.Length)
        {
            Require(targets.All(Name));
            args = ["pull", .. targets];
        }
        // Docker provides a native dry run. Other providers may forward unknown
        // flags to a plugin, so preview their resolved plan without invoking a write.
        ImmutableArray<string> changes = [];
        if (b.Provider == "docker")
        {
            var dry = await runner.Compose(args, true, ct);
            Require(dry.ExitCode == 0, State.Unsupported);
            changes = [.. (dry.Output + "\n" + dry.Error).Split('\n', StringSplitOptions.RemoveEmptyEntries)];
        }
        if (changes.IsEmpty) changes = [string.Join(" ", args)];
        await runner.VerifyEngine(ct);
        runner.Check(ct);
        string[] warnings = request.Operation switch
        {
            DeploymentOperation.Pull => ["Downloads images and can replace local tags. Running containers keep their images."],
            DeploymentOperation.Build => ["Sends local contexts and executes Dockerfiles. May access networks, replace tags and update caches."],
            DeploymentOperation.Down => ["Stops and removes project containers and project networks. Volumes are retained."],
            _ => ["May pull or build images, create networks and volumes, publish ports and start containers.",
                request.Operation == DeploymentOperation.ForceRecreate
                    ? "Replaces existing target containers even if unchanged. Writable container data can be lost."
                    : "Changed containers may be replaced. Writable container data can be lost."]
        };
        string[] dependencyWarning = request.Service != null &&
            request.Operation is DeploymentOperation.Up or DeploymentOperation.ForceRecreate
            ? ["Dependencies will not be started. Project networks and volumes may still be affected."] : [];
        return new(args, services, targets, members, runner.Pin, ConfigDigest(config, definitions), changes,
            [.. warnings, .. dependencyWarning, b.Provider == "docker"
                ? "Dry run is an estimate. Tags and engine state can change."
                : "Preview uses resolved configuration only. The provider has not simulated this command.",
                "Failure or cancellation may leave partial changes."]);
    }
}
