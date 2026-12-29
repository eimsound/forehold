using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Forehold.Clusters;

namespace Forehold.Desktop.Cluster;

internal sealed partial class SessionIO : IResourceWatch
{
    public async IAsyncEnumerable<WatchBatch> SubscribeAsync(Request query,
        [EnumeratorCancellation] CancellationToken token)
    {
        if (WebApi.LiveServer == null)
        {
            yield return new WatchBatch { WatchId = query.WatchId, State = State.Unsupported };
            yield break;
        }
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Lease.Lifetime, Channel.Lifetime, WebApi.PageLifetime, token);
        var ct = stop.Token;
        JsonObject? reply = null;
        var state = State.Unavailable;
        try
        {
            reply = await Post("subscribe", new()
            {
                ["group"] = query.Group, ["version"] = query.Version, ["resource"] = query.Resource,
                ["scope"] = query.Scope.ToString(), ["namespace"] = query.Namespace,
                ["watchId"] = query.WatchId, ["cursor"] = query.WatchCursor
            }, ct);
            state = Status(reply);
        }
        catch (HttpRequestException e)
        {
            if (e.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Conflict or HttpStatusCode.Forbidden)
            {
                selection.Invalidate(Lease);
                state = State.Unauthorized;
            }
            else if (e.StatusCode == HttpStatusCode.NotFound) state = State.Unsupported;
            else if (e.StatusCode == HttpStatusCode.TooManyRequests) state = State.Throttled;
        }
        if (state != State.Ok)
        {
            yield return new WatchBatch { WatchId = query.WatchId, State = state };
            yield break;
        }
        if (reply?["grant"] is not JsonObject grant || (string?)grant["gateway"] != "kube" || (bool?)grant["duplex"] != false)
            throw new InvalidDataException();
        await using var socket = await WebStream.OpenAsync(grant, Channel.Tab, ct);
        while (await WatchWire.ReadAsync(socket, query.WatchId, ct) is { } batch)
        {
            ct.ThrowIfCancellationRequested();
            if (batch.State == State.Unauthorized) selection.Invalidate(Lease);
            yield return batch;
            if (batch.State != State.Ok) yield break;
        }
    }
}
