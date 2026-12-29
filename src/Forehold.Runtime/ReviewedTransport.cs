using Forehold.Connections;

namespace Forehold.Runtime;

public sealed partial class RuntimeClient
{
    // Only the trusted application's reviewed factory creates these routes.
    // Public handler-based readers never acquire one. Every derived client
    // stays bound to the source selection and one exact operation lease.
    internal sealed class ReviewedRoute(SessionLease source, EngineKind kind, Uri address,
        Func<string> fingerprint, Func<SessionLease, bool, HttpMessageHandler> create)
    {
        internal bool Matches(SessionLease lease, EngineKind driver) =>
            driver == kind && !source.Lifetime.IsCancellationRequested &&
            (lease == source || source.ReadOnly && !lease.ReadOnly && lease.Profile == source.Profile && lease.Endpoint == source.Endpoint);

        internal string Check(SessionLease lease)
        {
            source.ThrowIfExpired();
            lease.ThrowIfExpired();
            if (!Matches(lease, kind)) throw new UnauthorizedAccessException();
            var pin = fingerprint();
            if (string.IsNullOrWhiteSpace(pin) || lease != source && lease.Fingerprint != pin)
                throw new UnauthorizedAccessException();
            return pin;
        }

        internal HttpClient Stream(SessionLease lease) =>
            new(create(lease, true)) { BaseAddress = address, Timeout = Timeout.InfiniteTimeSpan };

        internal async Task<RuntimeClient> Open(SessionLease lease, CancellationToken token)
        {
            Check(lease);
            return await OpenCoreAsync(create(lease, true), address, kind, token, null, this, lease);
        }

        internal async Task<RuntimeClient> Connect()
        {
            var client = await OpenCoreAsync(create(source, false), address, kind, source.Lifetime, null, this, source);
            try
            {
                Check(source);
                return client;
            }
            catch { client.Dispose(); throw; }
        }
    }

    readonly ReviewedRoute? route;
    readonly SessionLease? boundLease;

    internal bool MatchesOperation(SessionLease lease) => route != null
        ? boundLease == lease && route.Matches(lease, Kind)
        : (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) && MatchesSocket(lease);

    internal string OperationFingerprint(SessionLease lease)
    {
        lease.ThrowIfExpired();
        if (!MatchesOperation(lease)) throw new UnauthorizedAccessException();
        return route?.Check(lease) ?? SocketFingerprint(lease.Endpoint);
    }

    Task<RuntimeClient> PinnedReader(SessionLease lease, string pin, CancellationToken token) =>
        route?.Open(lease, token) ?? OpenUnix(lease.Endpoint, Kind, token, pin);

    /// <summary>Open dedicated operation connections for this active socket or reviewed
    /// remote session. The caller retains the reader and the original lease generation.</summary>
    public async Task<Writer> OpenDirectWriterAsync(SessionLease lease, EnginePin? pin = null, TimeProvider? clock = null)
    {
        session.ThrowIfCancellationRequested();
        var fingerprint = OperationFingerprint(lease);
        pin ??= new(await EngineIdentityAsync(lease.Lifetime), fingerprint);
        RequirePin(lease, pin);
        var client = await PinnedReader(lease, pin.SocketFingerprint, session);
        client.operationLease = lease.Lifetime.Register(client.lifetime.Cancel);
        if (client.ApiVersion != ApiVersion)
        {
            client.Dispose();
            throw new UnauthorizedAccessException();
        }
        return await Writer.Bind(client, lease, clock, pin);
    }

    internal async Task<Writer> OpenOperationWriterAsync(SessionLease source, SessionLease lease)
    {
        if (!source.ReadOnly || lease.ReadOnly || source.Profile != lease.Profile || source.Endpoint != lease.Endpoint ||
            lease.Fingerprint != OperationFingerprint(source)) throw new UnauthorizedAccessException();
        if (route == null)
            return await OpenSocketWriterAsync(lease, Kind, lease.Endpoint, lease.Fingerprint);
        var client = await route.Open(lease, lease.Lifetime);
        if (client.ApiVersion != ApiVersion)
        {
            client.Dispose();
            throw new UnauthorizedAccessException();
        }
        return await Writer.Bind(client, lease, null);
    }

    public sealed partial class Writer
    {
        internal Task<RuntimeClient> OpenOperationReaderAsync()
        {
            if (!client.MatchesOperation(lease)) throw new UnauthorizedAccessException();
            return client.PinnedReader(lease, Pin.SocketFingerprint, client.session);
        }
    }
}
