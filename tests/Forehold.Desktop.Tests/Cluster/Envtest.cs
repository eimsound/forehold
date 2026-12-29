using System.Security.Cryptography;
using Forehold.Clusters;
using Forehold.Connections;
using Forehold.Desktop.Cluster;
using Forehold.Hosting;
using Xunit;

namespace Forehold.Desktop.Tests.Cluster;

public sealed class Envtest
{
    sealed class IsolatedFactAttribute : FactAttribute
    {
        public IsolatedFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("FOREHOLD_KUBECONFIG") == null)
                Skip = "Run under tools/envtest/run.py with isolated credentials.";
        }
    }

    [IsolatedFact]
    public async Task RestrictedWorkspace()
    {
        var file = Environment.GetEnvironmentVariable("FOREHOLD_KUBECONFIG")!;
        var context = Environment.GetEnvironmentVariable("FOREHOLD_LIMITED_CONTEXT")!;
        var ns = Environment.GetEnvironmentVariable("FOREHOLD_NAMESPACE")!;
        var tasks = new TaskRegistry();
        await using var workspace = new ClusterWorkspace(tasks);
        Assert.Null(workspace.Current);
        Assert.Empty(tasks.Snapshot());
        var preview = await workspace.PreviewAsync(file);
        Assert.Null(workspace.Current);
        var store = new ProfileStore(Path.Combine(Path.GetDirectoryName(file)!, "desktop-test-" + Guid.NewGuid()));
        Assert.Throws<ArgumentException>(() => preview.Import(store, [context, context.ToLowerInvariant()]));
        Assert.Empty(store.Load());
        var profiles = preview.Import(store, [context, Environment.GetEnvironmentVariable("FOREHOLD_ADMIN_CONTEXT")!]);
        Assert.Equal(2, profiles.Length);
        Assert.Empty(preview.Import(store, [context]));
        var profile = profiles[0];

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => workspace.ReviewAsync(profile, "00"));
        var review = await workspace.ReviewAsync(profile, preview.Fingerprint);
        Assert.Equal(context, review.Context.Context);
        Assert.Equal(ns, review.Context.Namespace);
        var (state, browser) = await review.ApproveAsync();
        Assert.Equal(State.Ok, state);
        Assert.NotNull(browser);
        Assert.DoesNotContain(tasks.Snapshot(), t => t.Target.StartsWith("List") || t.Target.StartsWith("Discover"));
        Assert.Equal(State.Denied, (await browser.NamespacesAsync()).State);
        var pods = browser.Select(ResourceType.Pods, ns);
        var page = await pods.RowsAsync();
        Assert.Equal(State.Ok, page.State);
        var pod = page.Value!.Items.Single(p => p.Name == "web");
        Assert.True(pod.ContainerCount > 0);
        Assert.Equal(pod.Uid, (await pods.DetailAsync(pod)).Value!.Uid);
        var hpas = browser.Select(ResourceType.BuiltIns.Single(t => t.Projection == Projection.Autoscaler), ns);
        var managed = (await hpas.RowsAsync()).Value!.Items.Single(i => i.Name == "managed");
        var summary = managed.CopyDetails().Autoscaler!;
        Assert.Equal("managed", summary.Target!.Name);
        Assert.Equal(1, summary.Minimum);
        Assert.Equal(5, summary.Maximum);
        Assert.Contains(KubeColumn.For(hpas), c => c.Show(managed) == "Deployment/managed");
        Assert.Equivalent(summary, (await hpas.DetailAsync(managed, refresh: true)).Value!.CopyDetails().Autoscaler);
        var services = browser.Select(ResourceType.BuiltIns.Single(t => t.Projection == Projection.Service), ns);
        var service = (await services.RowsAsync()).Value!.Items.Single(i => i.Name == "web");
        Assert.Equal(80, Assert.Single(service.CopyDetails().Network!.Ports).Port);
        Assert.Null(service.EndpointCount);
        Assert.Contains((await browser.GroupsAsync()).Value!, g => g.Group == "forehold.test");
        var widgets = (await browser.DiscoverAsync("forehold.test", "v1")).Value!.Single(t => t.Resource == "widgets");
        var custom = browser.Select(widgets, ns);
        Assert.Equal(Projection.Metadata, widgets.Projection);
        Assert.Equal("sample", (await custom.RowsAsync()).Value!.Items.Single().Name);
        Assert.Equal(State.Ok, (await custom.LookupAsync("sample")).State);
        var deployments = browser.Select(ResourceType.Deployments, ns);
        var web = (await deployments.RowsAsync()).Value!.Items.Single(d => d.Name == "web");
        var plan = await browser.PreviewScaleAsync(web, 3);
        Assert.Equal(State.Ok, plan.State);
        Assert.Equal(3, plan.Value!.Server);
        Assert.Equal(web.Uid, plan.Value.Target.Uid);
        var replacement = await workspace.ReviewAsync(profile);
        Assert.False(plan.IsCurrent);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => browser.ConfirmScaleAsync(plan.Value));
        await workspace.DisconnectAsync(review.Lease);
        Assert.Same(replacement.Lease, workspace.Current);
        await workspace.DisconnectAsync(replacement.Lease);
    }
}
