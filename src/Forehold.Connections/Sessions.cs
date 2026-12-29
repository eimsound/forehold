namespace Forehold.Connections;

public sealed class SessionLease
{
    private readonly CancellationTokenSource lifetime = new();
    public Guid Generation { get; } = Guid.NewGuid();
    public CancellationToken Lifetime => lifetime.Token;
    public Profile Profile { get; }
    public Guid ProfileId => Profile.Id;
    public string Endpoint { get; }
    public string Identity { get; }
    public string Fingerprint { get; }
    public bool ReadOnly { get; }

    internal SessionLease(Profile profile, string endpoint, string identity, string fingerprint, bool readOnly)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentException.ThrowIfNullOrWhiteSpace(endpoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(identity);
        ArgumentException.ThrowIfNullOrWhiteSpace(fingerprint);
        Profile = profile;
        Endpoint = endpoint;
        Identity = identity;
        Fingerprint = fingerprint;
        ReadOnly = readOnly;
    }

    public void ThrowIfExpired() => Lifetime.ThrowIfCancellationRequested();
    internal void Expire() => _ = lifetime.CancelAsync();
}

public sealed class Session : IDisposable
{
    private readonly Lock gate = new();
    private SessionLease? current;
    private bool disposed;
    public SessionLease? Current { get { lock (gate) return current; } }

    public SessionLease Activate(Profile profile, string endpoint, string identity, string fingerprint, bool readOnly = true)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var next = new SessionLease(profile, endpoint, identity, fingerprint, readOnly);
            current?.Expire();
            return current = next;
        }
    }

    public SessionLease Reconnect(SessionLease expected, string endpoint, string identity, string fingerprint)
    {
        lock (gate)
        {
            if (current != expected || current is null) throw new OperationCanceledException();
            return Activate(expected.Profile, endpoint, identity, fingerprint, expected.ReadOnly);
        }
    }

    public bool Invalidate(SessionLease expected)
    {
        lock (gate)
        {
            if (current != expected || current is null) return false;
            current.Expire();
            current = null;
            return true;
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            current?.Expire();
            current = null;
        }
    }
}
