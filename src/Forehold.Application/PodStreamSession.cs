using Forehold.Clusters;
using Forehold.Connections;

namespace Forehold.Application;

public sealed record PodStreamPolicy(string Namespace, bool Follow = false, bool Exec = false);
public enum PodShell { Sh = 1, Bash = 2 }

public sealed partial class DesktopSlot
{
    public Task<ClusterSession> PinnedPodStreamCandidatesAsync(Profile profile, string binary, string sha256,
        string fingerprintHex, PodStreamPolicy policy, bool scale = false, bool forward = false,
        bool readManifest = false, bool updateManifest = false, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentException.ThrowIfNullOrWhiteSpace(fingerprintHex);
        if (!PodStreamOwner.ValidLabel(policy.Namespace)) throw new ArgumentException(nameof(policy));
        return Cluster(profile, fingerprintHex, scale, forward, token,
            readManifest, updateManifest, policy);
    }
}

public sealed partial class ClusterSession
{
    public bool CanFollowPodLogs => Active && (direct || connection.Streams?.Policy?.Follow == true);
    public bool CanExecPod => Active && !Lease.ReadOnly && (direct || connection.Streams?.Policy?.Exec == true);

    public PodStreamAttempt PrepareFollow(PodSnapshot pod) => Prepare(pod, null, null);

    public PodStreamAttempt PrepareTerminal(PodSnapshot pod, PodShell shell, int columns, int rows)
    {
        if (!Enum.IsDefined(shell)) throw new ArgumentOutOfRangeException(nameof(shell));
        return Prepare(pod, shell, PodStreamClient.Size(columns, rows));
    }

    public PodStreamAttempt PrepareTerminal(PodSnapshot pod, string[] command, int columns, int rows) =>
        PrepareCommand(pod, command, PodStreamClient.Size(columns, rows));

    public PodStreamAttempt PrepareExec(PodSnapshot pod, string[] command) => PrepareCommand(pod, command, null);

    PodStreamAttempt PrepareCommand(PodSnapshot pod, string[] command, PodStreamSize? size)
    {
        Require(direct);
        ArgumentNullException.ThrowIfNull(command);
        var argv = command.ToArray();
        if (argv.Length == 0 || string.IsNullOrEmpty(argv[0]) || argv.Any(arg => arg == null || arg.Contains('\0')))
            throw new ArgumentException("Expected a command argument vector.", nameof(command));
        return Prepare(pod, null, size, argv);
    }

    PodStreamAttempt Prepare(PodSnapshot pod, PodShell? shell, PodStreamSize? size, string[]? command = null)
    {
        bool follow = shell == null && command == null;
        Require(follow ? CanFollowPodLogs : CanExecPod);
        var source = pod.Overview.Evidence.Source;
        if ((!direct && pod.Namespace != connection.Streams!.Policy!.Namespace) || source.Profile != Lease.ProfileId.ToString() ||
            source.Generation != Lease.Generation) throw new UnauthorizedAccessException();
        if (!PodStreamOwner.ValidLabel(pod.Namespace) || pod.Init || pod.Overview.State != "Running" || pod.Overview.Restarts is null or < 0 or > int.MaxValue ||
            pod.Name is not { Length: > 0 and <= 253 } || !pod.Name.Split('.').All(PodStreamOwner.ValidLabel) ||
            !PodStreamOwner.ValidLabel(pod.Container) || source.WorkloadId.Length > 256 ||
            pod.RuntimeId is not { Length: > 0 and <= 512 } || pod.RuntimeId != source.ContainerInstanceId ||
            pod.RuntimeId.IndexOf("://", StringComparison.Ordinal) <= 0 || pod.RuntimeId.EndsWith("://", StringComparison.Ordinal) ||
            (source.WorkloadId + pod.RuntimeId).Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))
            throw new ArgumentException("Running container identity required.", nameof(pod));

        return new(this, connection, pod, shell, command, new()
        {
            Namespace = pod.Namespace, Name = pod.Name, Uid = source.WorkloadId,
            Container = pod.Container, Restarts = (int)pod.Overview.Restarts.Value, RuntimeId = pod.RuntimeId,
            Mode = shell switch
            {
                PodShell.Sh => PodStreamMode.Sh, PodShell.Bash => PodStreamMode.Bash,
                _ => follow ? PodStreamMode.Follow : PodStreamMode.NoStream
            },
            Size = size
        });
    }
}

/// <summary>Keep with the authenticated owner. Confirmation consumes the frozen selection once.</summary>
public sealed class PodStreamAttempt
{
    readonly ClusterSession session;
    readonly Connection connection;
    readonly PodStreamOpen request;
    readonly long deadline = Environment.TickCount64 + 60_000;
    int consumed;
    public PodSnapshot Target { get; }
    public PodShell? Shell { get; }

    public IReadOnlyList<string>? Command { get; }
    public bool Terminal => request.Size != null;

    internal PodStreamAttempt(ClusterSession session, Connection connection, PodSnapshot target, PodShell? shell,
        string[]? command, PodStreamOpen request)
    {
        (this.session, this.connection, Target, Shell, this.request) = (session, connection, target, shell, request);
        Command = command?.AsReadOnly();
    }

    public async Task<(State State, PodStream? Stream)> StartAsync(bool confirmed, CancellationToken token = default)
    {
        if (Interlocked.Exchange(ref consumed, 1) != 0 || Environment.TickCount64 >= deadline)
            return (State.Expired, null);
        if (!confirmed) return (State.Denied, null);
        connection.Lease.ThrowIfExpired();
        token.ThrowIfCancellationRequested();
        if (connection.Streams!.Policy != null && !await session.ConfigurationCurrentAsync(token))
            return (State.Changed, null);
        var stream = new PodStream(connection.Lease, Terminal, Command);
        var state = await stream.StartAsync(connection, request, token).ConfigureAwait(false);
        return (state, state == State.Ok ? stream : null);
    }
}

internal sealed class PodStreamOwner(ClusterClient client, PodStreamPolicy? policy)
{
    static readonly SemaphoreSlim Capacity = new(8, 8);
    readonly Lock gate = new();
    readonly HashSet<TaskCompletionSource> active = [];
    long next;
    internal PodStreamPolicy? Policy => policy;
    internal static bool ValidLabel(string text) => text is { Length: > 0 and <= 63 } &&
        text[0] != '-' && text[^1] != '-' && text.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-');

    internal PodStreamClient Open(IEnumerable<string>? command, bool terminal) =>
        PodStreamClient.CreateInProcess(client, command, terminal, new(TailLines: 0));

    internal State Enter(SessionLease lease, TaskCompletionSource finished)
    {
        lock (gate)
        {
            lease.ThrowIfExpired();
            if (active.Count >= 2) return State.Limit;
            if (policy != null && Environment.TickCount64 < next) return State.Throttled;
            if (!Capacity.Wait(0)) return State.Limit;
            active.Add(finished);
            next = Environment.TickCount64 + 1000;
            return State.Ok;
        }
    }

    internal void Leave(TaskCompletionSource finished, State state)
    {
        lock (gate)
        {
            if (state == State.Throttled) next = Environment.TickCount64 + 60_000;
            active.Remove(finished);
            Capacity.Release();
            finished.SetResult();
        }
    }

    internal Task DrainAsync()
    {
        lock (gate) return Task.WhenAll(active.Select(x => x.Task));
    }
}
