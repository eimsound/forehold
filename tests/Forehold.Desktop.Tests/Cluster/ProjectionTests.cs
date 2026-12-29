using Forehold.Clusters;
using Forehold.Desktop.Cluster;
using Xunit;

namespace Forehold.Desktop.Tests.Cluster;

public sealed class ProjectionTests
{
    static ResourceType Type(string resource) => ResourceType.BuiltIns.Single(t =>
        t.Resource == resource && t.Projection != Projection.Metrics);

    static ResourcePage Page(string resource, params Row[] rows)
    {
        var reply = new Reply();
        reply.Rows.AddRange(rows);
        return new(Type(resource), reply.Clone());
    }

    static Condition Condition(string type, string state = "True") => new() { Type = type, Status = state };

    [Fact]
    public void CountCurrentPodFailuresOnceAcrossContainers()
    {
        var page = Page("pods",
            new() { Phase = "Running", Containers = { new Container { Reason = "ContainerCreating" },
                new Container { Reason = "CrashLoopBackOff", Ready = false } } },
            new() { Phase = "Pending", Containers = { new Container { Init = true, Reason = "ImagePullBackOff" } } },
            new() { Phase = "Running", Containers = { new Container { Ready = false } } },
            new() { Phase = "Failed", Reason = "Evicted" },
            new() { Phase = "Pending", Conditions = { Condition("PodScheduled", "False") } },
            new() { Phase = "Running", Containers = { new Container { Ready = true, LastReason = "OOMKilled", Restarts = 2 } } },
            new() { Phase = "Succeeded", Containers = { new Container { Ready = false, Reason = "Completed" } } },
            new() { Phase = "Pending" }, new() { Phase = "Running", Containers = { new Container() } });
        Assert.Equal(5, page.Issues);
        Assert.Equal("CrashLoopBackOff", Assert.Single(page.Filter("crashloop")).Status);
        Assert.All(page.Items.Skip(5), item => Assert.False(item.HasIssue));
        Assert.Null(page.Items[^1].ReadyContainers);
    }

    [Fact]
    public void ConditionsAndMissingCounts()
    {
        Assert.Equal(1, Page("jobs",
            new() { Conditions = { Condition("Complete") }, Job = new() { Failed = 1 } },
            new() { Conditions = { Condition("Failed") } }, new() { Job = new() { Suspend = true } }).Issues);
        Assert.Equal(2, Page("nodes", new() { Conditions = { Condition("Ready", "Unknown") } },
            new() { Conditions = { Condition("Ready"), Condition("DiskPressure") } },
            new() { Conditions = { Condition("Ready") }, NodeInfo = new() { Unschedulable = true } }, new()).Issues);
        Assert.Equal(1, Page("events", new() { Phase = "Warning", Count = 10 }, new() { Phase = "Normal" }).Issues);
        Assert.Equal(1, Page("statefulsets", new() { Desired = 2, Ready = 0 }, new() { Desired = 2 }, new() { Desired = 0 }).Issues);
        Assert.Equal(1, Page("daemonsets", new Row { Workload = new() { Misscheduled = 1 } }).Issues);
        Assert.Equal(1, Page("horizontalpodautoscalers", new Row { Conditions = { Condition("AbleToScale", "False") } }).Issues);
        Assert.Equal(1, Page("persistentvolumeclaims", new() { Phase = "Lost" }, new() { Phase = "Bound" }).Issues);
        var endpoints = Page("endpointslices", new() { Network = new() { Endpoints = 2, ReadinessKnown = true } },
            new() { Network = new() { Endpoints = 2 } }, new(), new() { ReadyEndpoints = 2 });
        Assert.Equal(1, endpoints.Issues);
        Assert.Equal(new long?[] { 0, null, null, 2 }, endpoints.Items.Select(r => r.ReadyEndpoints));
    }

    [Fact]
    public void LabelPredicatesAreIsolatedEvenDuringNestedFilters()
    {
        var page = Page("pods", new() { Phase = "Pending" }, new() { Phase = "Running" });
        static bool First(ResourceItem item, string text) => text == "selected" && item.Phase == "Pending";
        bool Second(ResourceItem item, string text)
        {
            if (item.Phase == "Pending")
                Assert.Same(page.Items[0], Assert.Single(page.Filter(text, First, default)));
            return text == "selected" && item.Phase == "Running";
        }

        Assert.Same(page.Items[1], Assert.Single(page.Filter(" selected ", Second, default)));
        Assert.Empty(page.Filter("selected"));
        Assert.Empty(page.Filter("等待中"));
        Assert.Same(page.Items[0], Assert.Single(page.Filter("PENDING", default)));
    }

    [Fact]
    public void LocalizedStatusAndDurationRequireActualEvidence()
    {
        var page = Page("jobs",
            new() { Job = new() { StartTime = "2026-01-01T00:00:00Z", CompletionTime = "2026-01-01T00:01:02Z" } },
            new() { Job = new() { StartTime = "2026-01-01T00:00:00Z" } });
        var complete = Assert.Single(page.Filter(Expected("Complete", "已完成"), ClusterPresentation.MatchesLabel, default));
        Assert.Equal(62, complete.DurationSeconds);
        Assert.Null(page.Items[1].DurationSeconds);
        Assert.Contains(KubeColumn.For(Projection.Job, false), c => c.Show(complete) == Expected("Complete", "已完成"));
    }

    [Fact]
    public void NoManufacturedCountsOnOlderReplies()
    {
        foreach (var type in ResourceType.BuiltIns)
        {
            var columns = KubeColumn.For(type.Projection, false);
            var empty = new ResourceItem(type, new(), new());
            Assert.All(columns, column => Assert.Equal("—", column.Show(empty)));
            Assert.False(empty.HasIssue);
        }
        Assert.Equal(Projection.Metadata, Type("secrets").Projection);
        Assert.Equal(Projection.Metadata, Type("configmaps").Projection);
        Assert.Equal(Projection.Metadata, ResourceType.Discovered(Guid.NewGuid(), "custom", "v1",
            new Resource { Kind = "Node", Name = "nodes" }).Projection);
    }

    [Fact]
    public void NullableNumericSortTypedReferencesAndFilter()
    {
        var page = Page("jobs", new() { Job = new() { Succeeded = 10 } },
            new() { Job = new() { Succeeded = 2 } }, new(), new() { Job = new() { Succeeded = 0 } });
        var column = KubeColumn.For(Projection.Job, true).Single(c => c.Name == UiText.Words.Succeeded);
        Assert.True(column.Compare(page.Items[0], page.Items[1]) > 0);
        Assert.Equal("—", column.Show(page.Items[2]));
        Assert.Equal("0", column.Show(page.Items[3]));
        var routes = Page("ingresses", new Row { Network = new() { Routes =
            { new IngressRoute { Service = "web", Host = "example.org" }, new IngressRoute { Service = "admin" } } } });
        var ingress = Assert.Single(routes.Filter("ADMIN"));
        ingress!.CopyDetails().Network!.Routes.Clear();
        Assert.Contains(KubeColumn.For(Projection.Ingress, false), c => c.Show(ingress) == "example.org");
    }
}
