using Forehold.Clusters;

namespace Forehold.Desktop.Cluster;

internal interface IResourceWatch
{
    IAsyncEnumerable<WatchBatch> SubscribeAsync(Request query, CancellationToken token);
}

public sealed partial class ClusterBrowser
{
    internal IResourceWatch? Watcher => io as IResourceWatch;

    internal void RevokeWatch()
    {
        lock (Gate) unauthorized = true;
    }
}

public sealed partial class ResourceView
{
    // The session's namespace feed shares the list cache but never becomes the selected resource.
    readonly bool sessionFeed;
    internal ResourceView(ClusterBrowser browser) : this(browser, ResourceType.Namespaces, "") => sessionFeed = true;

    bool CanWatch => sessionFeed ? !browser.RequiresApproval : IsCurrent;

    /// <summary>Apply a subscription in order, including empty resets and bookmark checkpoints.</summary>
    public async IAsyncEnumerable<Observation<ResourcePage>> WatchAsync(ResourcePage source,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token = default)
    {
        var watcher = browser.Watcher ?? throw new NotSupportedException();
        Request request;
        CancellationTokenSource stop;
        lock (browser.Gate)
        {
            request = SubscriptionRequest(source);
            stop = CancellationTokenSource.CreateLinkedTokenSource(token, browser.Lease.Lifetime, Queue);
        }
        using (stop)
        await foreach (var batch in watcher.SubscribeAsync(request, stop.Token).ConfigureAwait(false))
        {
            stop.Token.ThrowIfCancellationRequested();
            if (batch.WatchId != request.WatchId) throw new InvalidDataException();
            if (batch.State != State.Ok)
            {
                if (batch.State == State.Unauthorized) browser.RevokeWatch();
                if (batch.State is State.Missing or State.Expired) ExpireWatch(source);
                throw new IOException($"{batch.State} {batch.Diagnostic}");
            }
            if (!batch.Reset && batch.Changes.Count == 0)
            {
                if (batch.Cursor.Length > 0) source.Cursor = batch.Cursor;
                continue;
            }
            var next = new ResourcePage(source, this, batch, stop.Token);
            var published = Publish(source, next);
            if (published == null) yield break;
            source = next;
            yield return published;
        }
    }

    internal Request Subscription(ResourcePage source)
    {
        lock (browser.Gate) return SubscriptionRequest(source);
    }

    Request SubscriptionRequest(ResourcePage source)
    {
        if (!CanWatch) throw new OperationCanceledException();
        if (page.Invalid || page.Latest?.Value != source || source.WatchId.Length == 0 ||
            Type.Projection == Projection.Metrics || Type.Group == "metrics.k8s.io")
            throw new InvalidOperationException();
        var request = RequestFor(Operation.Subscribe);
        request.WatchId = source.WatchId;
        request.WatchCursor = source.Cursor;
        return request;
    }

    internal Observation<ResourcePage>? Publish(ResourcePage before, ResourcePage after)
    {
        lock (browser.Gate)
        {
            if (!CanWatch || page.Invalid || page.Pending != null || page.Latest is not { IsCurrent: true } prior ||
                prior.Value != before || before.Series != after.Series) return null;
            before.Stamp.Changed = true;
            Observation<ResourcePage>? result = null;
            bool Current()
            {
                lock (browser.Gate)
                    return !browser.RequiresApproval && !page.Invalid && page.Latest == result &&
                        (UsesNamespacePage || IsCurrent);
            }
            page.Latest = result = new(prior, after, Current);
            return UsesNamespacePage && !sessionFeed ? new(result, this) : result;
        }
    }

    internal void ExpireWatch(ResourcePage before)
    {
        lock (browser.Gate)
        {
            if (!CanWatch || page.Latest?.Value != before) return;
            before.Stamp.Changed = true;
            Invalidate();
            ResetDetail();
        }
    }
}
