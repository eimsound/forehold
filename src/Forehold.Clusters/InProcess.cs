namespace Forehold.Clusters;

internal sealed class KubeSession : IDisposable
{
    readonly CancellationTokenSource stop = new();
    internal CancellationToken Lifetime => stop.Token;
    internal KubeTransport Http { get; }
    internal KubeSync Sync { get; }
    internal KubeWrites Writes { get; }
    internal KubeStreams Streams { get; }
    internal KubeDiscovery Discovery { get; }
    internal KubeForwards Forwards { get; }

    internal KubeSession(KubeConfig config)
    {
        Http = new(config);
        Discovery = new(Http);
        Sync = new(Http);
        Writes = new(Http, Discovery, config.Candidate.Namespace);
        Streams = new(Http);
        Forwards = new(Http, Streams, Lifetime);
        Sync.PodRemoved += Forwards.PodRemoved;
    }

    internal Task<Reply> DispatchAsync(Request q, CancellationToken ct) => q.Operation switch
    {
        Operation.Discover => Discovery.DiscoverAsync(q, ct),
        Operation.List or Operation.Detail or Operation.Lookup or Operation.Watch or Operation.CheckChanges or Operation.Metrics => Sync.ReadAsync(q, ct),
        Operation.Logs or Operation.CheckedLogs => Streams.LogsAsync(q, new(TailLines: 1000), ct, byteLimit: 256 * 1024),
        Operation.Resolve or Operation.StartForward or Operation.StopForward or Operation.MonitorForward => Forwards.RunAsync(q, ct),
        _ => Writes.RunAsync(q, ct)
    };

    public void Dispose()
    {
        stop.Cancel();
        Http.Dispose();
    }
}
