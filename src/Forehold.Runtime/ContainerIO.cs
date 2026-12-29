using Forehold.Connections;
using System.Text.Json;

namespace Forehold.Runtime;

public sealed record ContainerAttempt(string Id, string StartedAt);
public sealed record EnginePin(string Identity, string SocketFingerprint);
public enum ContainerIOFailure { Denied, AttemptChanged, Expired, Protocol, Unavailable }

public sealed class ContainerIOException(ContainerIOFailure reason) : IOException(reason.ToString())
{
    public ContainerIOFailure Reason { get; } = reason;
}

public sealed partial class RuntimeClient
{
    // Nothing from engine replies, request URIs or socket exceptions may reach task history or UI errors.
    static Exception Failure(Exception error, CancellationToken token) =>
        token.IsCancellationRequested ? new OperationCanceledException(token) : error switch
        {
            ContainerIOException known => known,
            UnauthorizedAccessException or HttpRequestException { StatusCode: System.Net.HttpStatusCode.Forbidden
                or System.Net.HttpStatusCode.Unauthorized } => new ContainerIOException(ContainerIOFailure.Denied),
            TimeoutException => new ContainerIOException(ContainerIOFailure.Expired),
            InvalidDataException or JsonException or EndOfStreamException => new ContainerIOException(ContainerIOFailure.Protocol),
            _ => new ContainerIOException(ContainerIOFailure.Unavailable)
        };

    static bool MatchesTarget(SessionLease lease, EngineKind kind)
    {
        var profile = lease.Profile;
        var (target, path) = profile.Target is DiscoveredTarget entry
            ? entry.Resolve() : (profile.Target, profile.LocalPath);
        return path == lease.Endpoint && (target, kind) is
            (SocketTarget { Kind: SocketKind.Docker }, EngineKind.Docker) or
            (SocketTarget { Kind: SocketKind.Podman }, EngineKind.Podman);
    }

    public bool MatchesSocket(SessionLease lease) =>
        unixPath == lease.Endpoint && MatchesTarget(lease, Kind);

    void RequirePin(SessionLease lease, EnginePin pin)
    {
        lease.ThrowIfExpired();
        // Before the handshake both labels name the driver. Once the lease
        // carries real pins a caller cannot replace them.
        var driverOnly = lease.Identity == Kind.ToString() && lease.Fingerprint == Kind.ToString();
        if (!MatchesOperation(lease) ||
            string.IsNullOrWhiteSpace(pin.Identity) || string.IsNullOrWhiteSpace(pin.SocketFingerprint) ||
            !driverOnly && (lease.Identity != pin.Identity || lease.Fingerprint != pin.SocketFingerprint) ||
            OperationFingerprint(lease) != pin.SocketFingerprint)
            throw new UnauthorizedAccessException();
    }

    static string ExactId(string id) => Full(id).AsSpan().IndexOfAnyExcept("0123456789abcdef") < 0
        ? id : throw new InvalidDataException();

    async Task<bool> RunningAsync(ContainerAttempt attempt, CancellationToken token)
    {
        var details = await InspectAsync(ExactId(attempt.Id), token);
        var state = details.Data.GetProperty("State");
        var start = state.GetProperty("StartedAt");
        if (!start.TryGetDateTimeOffset(out var stamp) || stamp.Year <= 1 ||
            attempt.StartedAt is not { Length: >= 20 } ||
            !(attempt.StartedAt.EndsWith('Z') || attempt.StartedAt[^6] is '+' or '-') ||
            start.GetString() != attempt.StartedAt || state.GetProperty("Status").GetString() != "running" ||
            !state.GetProperty("Running").GetBoolean() ||
            state.TryGetProperty("Paused", out var paused) && paused.GetBoolean() ||
            state.TryGetProperty("Restarting", out var restarting) && restarting.GetBoolean() ||
            state.TryGetProperty("Dead", out var dead) && dead.GetBoolean())
            throw new ContainerIOException(ContainerIOFailure.AttemptChanged);
        return details.Tty ?? throw new InvalidDataException();
    }

    // Dedicated HTTP/1.1 connections. A failed upgrade or POST must never be retried
    // on a stale pooled connection, and streams must not occupy inventory connections.
    HttpClient StreamTransport(SessionLease lease, EnginePin pin)
    {
        RequirePin(lease, pin);
        if (route != null) return route.Stream(lease);
        return new(new SocketsHttpHandler
        {
            UseProxy = false, UseCookies = false, AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.Zero,
            PlaintextStreamFilter = Once,
            MaxResponseDrainSize = 0,
            ConnectCallback = (_, ct) => ConnectUnix(lease.Endpoint, pin.SocketFingerprint, lease.Lifetime, ct)
        }) { BaseAddress = new("http://localhost/"), Timeout = Timeout.InfiniteTimeSpan };
    }
}
