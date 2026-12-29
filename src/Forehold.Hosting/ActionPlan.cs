using Forehold.Connections;

namespace Forehold.Hosting;

public sealed class ActionPlan
{
    private readonly SessionLease lease;
    private readonly TimeProvider clock;
    private readonly long start;
    private readonly TimeSpan validity;
    private int consumed;
    public Guid Generation => lease.Generation;
    public DateTimeOffset ExpiresAt { get; }
    public string Payload { get; }

    public ActionPlan(SessionLease lease, string payload, TimeSpan validity, TimeProvider clock)
    {
        lease.ThrowIfExpired();
        if (lease.ReadOnly) throw new UnauthorizedAccessException();
        ArgumentException.ThrowIfNullOrWhiteSpace(payload);
        if (validity <= TimeSpan.Zero || validity > TimeSpan.FromMinutes(5))
            throw new ArgumentOutOfRangeException(nameof(validity));
        this.lease = lease;
        this.clock = clock;
        this.validity = validity;
        start = clock.GetTimestamp();
        ExpiresAt = clock.GetUtcNow() + validity;
        Payload = payload;
    }

    public string Confirm(SessionLease current)
    {
        if (current != lease) throw new UnauthorizedAccessException();
        if (Interlocked.Exchange(ref consumed, 1) != 0) throw new InvalidOperationException();
        if (clock.GetUtcNow() >= ExpiresAt || clock.GetElapsedTime(start) >= validity)
            throw new TimeoutException();
        lease.ThrowIfExpired();
        return Payload;
    }
}
