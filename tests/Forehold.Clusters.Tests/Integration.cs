using Xunit;

namespace Forehold.Clusters.Tests;

public class Integration
{
    public sealed class EnvtestFactAttribute : FactAttribute
    {
        public EnvtestFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("FOREHOLD_TEST_SCALE") != "isolated-envtest")
                Skip = "Run under tools/envtest/run.py with FOREHOLD_TEST_SCALE=isolated-envtest.";
        }
    }

    [EnvtestFact]
    public async Task RestrictedContext()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var client = ClusterClient.CreateInProcess(timeout.Token);
        var request = new Request { Operation = Operation.Candidates,
            File = Environment.GetEnvironmentVariable("FOREHOLD_KUBECONFIG")! };
        request.Fingerprint = (await client.CallAsync(request)).Fingerprint;
        request.Operation = Operation.Activate;
        request.Context = "Forehold-Limited";
        Assert.Equal(State.Ok, (await client.CallAsync(request)).State);
        Assert.Equal(State.Ok, (await client.CallAsync(new Request { Operation = Operation.Discover })).State);
        Assert.Equal(State.Denied, (await client.CallAsync(new Request { Operation = Operation.List,
            Version = "v1", Scope = Scope.Cluster, Resource = "namespaces" })).State);
        var list = new Request { Operation = Operation.List, Group = "apps", Version = "v1",
            Scope = Scope.Namespace, Namespace = "forehold", Resource = "deployments" };
        async Task<Row> Read(string name)
        {
            var result = await client.CallAsync(list);
            Assert.Equal(State.Ok, result.State);
            return Assert.Single(result.Rows, row => row.Name == name);
        }
        async Task<Reply> Preview(string name) => await client.PreviewScaleAsync(
            new Reference { Namespace = list.Namespace, Name = name, Kind = "Deployment",
                Uid = (await Read(name)).Uid }, 3);
        Assert.Equal(State.Ok, (await Preview("managed")).State);
        var preview = await Preview("web");
        Assert.Equal(State.Ok, preview.State);
        Assert.Equal(3, preview.Plan!.Server);
        Assert.Equal(1, (await Read("web")).Desired);
        var page = await client.CallAsync(list);
        var query = list.Clone();
        query.Operation = Operation.Subscribe;
        query.WatchId = page.WatchId;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        await using (var changes = client.SubscribeAsync(query, stop.Token).GetAsyncEnumerator())
        {
            var pending = changes.MoveNextAsync().AsTask();
            // Dispatch while the watch is idle. It must not queue behind a change.
            Assert.Equal(State.Submitted, (await client.ConfirmScaleAsync(preview.Plan.Token).WaitAsync(TimeSpan.FromSeconds(5))).State);
            Assert.True(await pending.WaitAsync(TimeSpan.FromSeconds(5)));
            var update = Assert.Single(changes.Current.Changes, c => c.Row.Name == "web");
            Assert.Equal(3, update.Row.Desired);
            Assert.NotEmpty(changes.Current.Cursor);
            query.WatchCursor = changes.Current.Cursor;
        }
        await using (var resumed = client.SubscribeAsync(query, stop.Token).GetAsyncEnumerator())
        {
            var waiting = resumed.MoveNextAsync().AsTask();
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        }
        Assert.Equal(3, (await Read("web")).Desired);
        Assert.Equal(State.Expired, (await client.ConfirmScaleAsync(preview.Plan.Token)).State);
    }
}
