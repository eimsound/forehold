using System.Collections.Immutable;

namespace Forehold.Projects;

public enum DeploymentOperation { Pull = 1, Build, Up, ForceRecreate, Down }
public enum DeploymentScope { Project = 1, Service }
public enum DeploymentOrigin { Bound = 1, Import }
public enum DeploymentStage { Checking, DryRun, Dispatching, CheckingResult }
public sealed record DeploymentRequest(DeploymentOperation Operation, DeploymentScope Scope, string? Service = null);

// A host-held decision. Never construct from a web request, discovery labels or editor text.
// Approval includes exclusive control of the directory, system plugins and any build inputs.
public sealed class DeploymentApproval
{
    internal Binding Binding { get; }
    public DeploymentOrigin Origin { get; }
    public string SocketFingerprint { get; }
    internal string DockerSha256 { get; }

    private DeploymentApproval(Binding binding, DeploymentOrigin origin, string dockerSha256,
        string socketFingerprint)
    {
        Binding = binding.Resolve();
        Origin = origin;
        DockerSha256 = dockerSha256;
        SocketFingerprint = socketFingerprint;
    }

    // The legacy build-context switch remains for source compatibility. The
    // selected provider handles builds under the same approval as other commands.
    public static DeploymentApproval ApproveLocal(Binding binding, DeploymentOrigin origin, string dockerSha256,
        string socketFingerprint, bool approveLocalBuildContexts = false)
    {
        static bool Pin(string? s) => s is { Length: 64 } && s.All(char.IsAsciiHexDigit);
        if (!Enum.IsDefined(origin) || !Pin(binding.ConfigSha256) || !Pin(dockerSha256) ||
            string.IsNullOrWhiteSpace(socketFingerprint) || binding.Files.IsDefaultOrEmpty)
            throw new ArgumentException("Missing deployment approval pins.");
        return new(binding, origin, dockerSha256, socketFingerprint);
    }

    public bool Matches(string socket, string engineIdentity, string fingerprint) =>
        Binding.Socket == socket && Binding.MatchesIdentity(engineIdentity) &&
        SocketFingerprint == fingerprint;
}

public sealed record DeploymentPreview(Guid Ticket, DateTimeOffset Expires, DeploymentRequest Request,
    DeploymentOrigin Origin, string Project, ImmutableArray<string> ProjectServices,
    ImmutableArray<string> TargetServices, ImmutableArray<Instance> ProjectMembers,
    ImmutableArray<string> Changes, ImmutableArray<string> Warnings)
{
    public Binding? Binding { get; init; }
}
public sealed record DeploymentOutcome(int? ExitCode, ImmutableArray<Instance> Observed);

public sealed partial class Projects
{
    sealed record Review(string[] Arguments, ImmutableArray<string> Services, ImmutableArray<string> Targets,
        ImmutableArray<Instance> Members, string Pin, string Fingerprint, ImmutableArray<string> Changes,
        ImmutableArray<string> Warnings);
    sealed record DeploymentPlan(Guid Ticket, DateTimeOffset Expires, long Created,
        DeploymentApproval Approval, DeploymentRequest Request, Review Review);
    DeploymentPlan? deployment;
    static readonly HashSet<(string Provider, string Endpoint, string Engine, string Namespace)> Deploying = [];

    static string[] Arguments(DeploymentRequest request)
    {
        var service = request.Scope == DeploymentScope.Service;
        Require(Enum.IsDefined(request.Scope) && (service ? Name(request.Service) : request.Service == null));
        string[] names = service ? [request.Service!] : [];
        string[] isolated = service ? ["--no-deps"] : [];
        return request.Operation switch
        {
            DeploymentOperation.Pull => ["pull", .. names],
            DeploymentOperation.Build => ["build", .. names],
            DeploymentOperation.Up => ["up", "-d", .. isolated, .. names],
            DeploymentOperation.ForceRecreate => ["up", "-d", "--force-recreate", .. isolated, .. names],
            DeploymentOperation.Down when !service => ["down"],
            _ => throw new Failure(State.Invalid)
        };
    }

    public Task<Result<DeploymentPreview>> PreviewDeploymentAsync(DeploymentApproval approval,
        DeploymentRequest request, IProgress<DeploymentStage>? progress = null, CancellationToken token = default) =>
        Guard(async ct =>
        {
            Require(writable, State.ReadOnly);
            Require(socketCurrent != null && cli == Local.Run && approval is not null, State.TrustRequired);
            var args = Arguments(request);
            var review = await Preflight(approval!, request, args, progress, ct);
            var plan = new DeploymentPlan(Guid.NewGuid(), clock.GetUtcNow().AddMinutes(1), clock.GetTimestamp(),
                approval!, request, review);
            lock (gate)
            {
                ct.ThrowIfCancellationRequested();
                deployment = plan;
            }
            return new DeploymentPreview(plan.Ticket, plan.Expires, request, approval!.Origin, approval.Binding.Project,
                [.. review.Services.ToArray()], [.. review.Targets.ToArray()], [.. review.Members.ToArray()],
                [.. review.Changes.ToArray()], [.. review.Warnings.ToArray()]) { Binding = approval.Binding.Resolve() };
        }, token);

    public void DiscardDeployment(Guid ticket)
    {
        lock (gate)
            if (deployment?.Ticket == ticket) deployment = null;
    }

    public async Task<Result<DeploymentOutcome>> ConfirmDeploymentAsync(Guid ticket,
        IProgress<DeploymentStage>? progress = null, CancellationToken token = default)
    {
        DeploymentPlan plan;
        lock (gate)
        {
            if (deployment?.Ticket != ticket) return new(generation, State.Stale);
            plan = deployment;
            deployment = null;
        }
        var b = plan.Approval.Binding;
        bool Expired() => clock.GetElapsedTime(plan.Created) >= TimeSpan.FromMinutes(1) || clock.GetUtcNow() >= plan.Expires;
        var target = (b.Provider, b.Host[1], b.EngineId, b.Namespace);
        lock (Deploying)
            if (!Deploying.Add(target)) return new(generation, State.Stale);
        bool dispatched = false;
        int? exit = null;
        try
        {
            if (Expired()) return new(generation, State.Stale);
            var args = Arguments(plan.Request);
            var check = await Guard(ct => Preflight(plan.Approval, plan.Request, args, progress, ct, plan.Review.Pin), token).ConfigureAwait(false);
            if (check.Value is not { } current)
                return new(generation, check.State == State.Cancelled ? State.Cancelled : State.Stale);
            if (Expired() || current.Pin != plan.Review.Pin || current.Fingerprint != plan.Review.Fingerprint ||
                !current.Members.SequenceEqual(plan.Review.Members)) return new(generation, State.Stale);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            var ct = timeout.Token;
            progress?.Report(DeploymentStage.Dispatching);
            var runner = new DeploymentCli(plan.Approval, socketCurrent!, ct);
            if (current.Pin != runner.Pin || Expired()) return new(generation, State.Stale);
            await runner.VerifyEngine(ct);
            var config = await runner.Config(ct);
            using var resolved = Config(config, b.Project);
            if (ConfigDigest(config, resolved.RootElement.GetProperty("services")) != current.Fingerprint)
                return new(generation, State.Stale);
            var latest = await Members(runner, b, ct);
            if (!latest.SequenceEqual(current.Members)) return new(generation, State.Stale);
            timeout.CancelAfter(TimeSpan.FromMinutes(15));
            var result = await runner.Compose(current.Arguments, dryRun: false, ct, () =>
            {
                Require(!Expired(), State.Stale);
                ct.ThrowIfCancellationRequested();
                dispatched = true;
            });
            exit = result.ExitCode;
            progress?.Report(DeploymentStage.CheckingResult);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            var after = await Members(runner, b, ct);
            await runner.VerifyEngine(ct);
            runner.Check(ct);
            ct.ThrowIfCancellationRequested();
            var reportedError = result.Error.Split('\n', StringSplitOptions.TrimEntries)
                .Any(line => line.StartsWith("error:", StringComparison.OrdinalIgnoreCase));
            var ready = plan.Request.Operation switch
            {
                DeploymentOperation.Down => after.IsEmpty,
                DeploymentOperation.Up or DeploymentOperation.ForceRecreate =>
                    current.Targets.All(name => after.Any(m => m.Service == name) &&
                        after.Where(m => m.Service == name).All(m => m.Status == "running" &&
                            (plan.Request.Operation != DeploymentOperation.ForceRecreate ||
                             !current.Members.Any(old => old.Id == m.Id)))) &&
                    after.Where(m => !current.Targets.Contains(m.Service!))
                        .SequenceEqual(current.Members.Where(m => !current.Targets.Contains(m.Service!))),
                _ => after.SequenceEqual(current.Members)
            };
            return new(generation, exit == 0 && !reportedError && ready ? State.Ready : State.Unknown, new(exit, after));
        }
        catch (Exception)
        {
            if (dispatched) return new(generation, State.Unknown, new(exit, []));
            return new(generation, token.IsCancellationRequested || lifetime.IsCancellationRequested ? State.Cancelled : State.Stale);
        }
        finally { lock (Deploying) Deploying.Remove(target); }
    }
}
