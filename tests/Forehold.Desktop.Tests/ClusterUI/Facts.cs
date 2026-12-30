using Forehold.Clusters;
using Forehold.Connections;
using Forehold.Desktop.Cluster;
using Xunit;

namespace Forehold.Desktop.Tests.ClusterUI;

public sealed partial class Interactions
{
    static Shell.SummaryFact[] Facts(string kind, Row data)
    {
        var type = ResourceType.BuiltIns.Single(t => t.Kind == kind);
        return Shell.ObjectFacts(new(type, data, new()), KubeColumn.For(type.Projection, false)).ToArray();
    }

    [Fact]
    public void LabelFilterReusesListAndBackRestoresObjectAndSearch()
    {
        using var session = new Session();
        var io = Transport(session);
        var web = Item("web");
        web.Revision = "27";
        web.Labels["app"] = "frontend";
        var same = Item("config");
        same.Labels["app"] = "frontend";
        var other = Item("other");
        other.Labels["app"] = "Frontend";
        io.Respond = _ => Task.FromResult(Rows(web, same, other));
        using var ui = Mount(out var shell);
        shell.ActivateBrowser(ClusterBrowser.CreateDirect(io), "demo");
        ui.RunUntilIdle();
        ChooseKind(ui, "ConfigMap");
        Idle(ui, shell);
        ui.Type("k-filter", "we");
        Idle(ui, shell);
        Assert.Equal("web", Assert.Single(shell.KPage).Name);
        ui.Click("k-name");
        ui.Click("k-copy-uid");
        Assert.Equal("web", ui.Platform.TestClipboard.Text);
        ui.Click("k-copy-version");
        Assert.Equal("27", ui.Platform.TestClipboard.Text);
        ui.Click("k-copy-label-app");
        Assert.Equal("app=frontend", ui.Platform.TestClipboard.Text);
        ui.Click("k-filter-label-app");
        Idle(ui, shell);
        Assert.Null(shell.CurrentItem);
        Assert.Equal("app=frontend", shell.Query);
        Assert.Equal(["web", "config"], shell.KPage.Select(row => row.Name));
        ui.Click("back");
        Idle(ui, shell);
        Assert.Equal("we", shell.Query);
        Assert.Equal("web", shell.CurrentItem!.Uid);
        Assert.Equal(1, io.Reads);
    }

    [Fact]
    public void WorkloadsDistinguishTemplatesRuntimeAndMissingCounts()
    {
        var row = Item("db");
        row.Workload = new()
        {
            ManagementPolicy = "Parallel", CurrentRevision = "old", UpdateRevision = "new",
            ClaimTemplates = { "data", "logs" }
        };
        row.Containers.Add(new Container { Name = "db", Image = "db:v2" });
        row.Service = "headless";
        var facts = Facts("StatefulSet", row);
        foreach (var value in new[] { "Parallel", "old", "new", "data", "logs", "db:v2" })
            Assert.Contains(facts, f => f.Value == value);
        Assert.DoesNotContain(facts, f => f.Value == UiText.Words.UnknownOrIncomplete || f.Label == UiText.Words.RestartCount);
        Assert.Equal("headless", Assert.Single(facts, f => f.Link != null).Link!.Id.Name);

        var job = Facts("Job", new() { Job = new() { Parallelism = 0, Suspend = false } });
        Assert.Contains(job, f => f.Label == Expected("Parallelism", "并行度") && f.Value == "0");
        Assert.Contains(job, f => f.Label == Expected("Backoff limit", "重试上限") && f.Value == "—");
        Assert.Contains(job, f => f.Value == UiText.Words.No);
        var cron = Facts("CronJob", new()
        {
            Cron = new() { SuccessfulHistoryLimit = 0, FailedHistoryLimit = 7 },
            Targets = { Ref("Job", "daily"), Ref("Pod", "wrong") }
        });
        Assert.Contains(cron, f => f.Value == "0");
        Assert.Contains(cron, f => f.Value == "7");
        Assert.Equal("daily", Assert.Single(cron, f => f.Link != null).Link!.Id.Uid);
    }

    [Fact]
    public void ExpandMappingsRoutesAndTargetsWithoutInventingEndpoints()
    {
        var service = Facts("Service", new()
        {
            Ports = { 80, 443 },
            Network = new()
            {
                Addresses = { "192.0.2.1", "example.org" },
                Ports = { new NetworkPort { Name = "web", Port = 80 },
                    new NetworkPort { Port = 443, Protocol = "TCP", Target = "https", NodePort = 30223 } }
            }
        });
        Assert.Contains(service, f => f.Value == "example.org");
        Assert.Contains(service, f => f.Value.Contains("443/TCP") && f.Value.Contains("https") && f.Value.Contains("30223"));
        Assert.DoesNotContain(service, f => f.Value is "443" or "80" || f.Value.EndsWith('·'));
        var ingress = Facts("Ingress", new()
        {
            Network = new() { Routes = { new IngressRoute { Host = "one.example", Service = "web", Port = "http" },
                new IngressRoute { Service = "db", PathType = "Prefix" }, new IngressRoute { Host = "no-backend" } } }
        });
        Assert.Contains(ingress, f => f.Value.Contains("Prefix") && f.Value.Contains("db"));
        Assert.Equal(["web", "db"], ingress.Where(f => f.Link != null).Select(f => f.Link!.Id.Name));
        Assert.All(ingress, f => Assert.False(f.Link?.Label.EndsWith('·') == true));

        var slice = new Row { Service = "db", Network = new() { Endpoints = 2 }, Targets = { Ref("Pod", "one") } };
        Assert.Contains(Facts("EndpointSlice", slice), f => f.Label == UiText.Words.ReadyEndpoints && f.Value == "—");
        slice.Network.ReadinessKnown = true;
        Assert.Contains(Facts("EndpointSlice", slice), f => f.Label == UiText.Words.ReadyEndpoints && f.Value == "0");
    }

    [Fact]
    public void ScalarEvidenceKeepsZeroFalseAndMissingDistinct()
    {
        var deployment = Facts("Deployment", new() { Workload = new() { Strategy = "Recreate", Current = 0 } });
        Assert.Contains(deployment, f => f.Value == "Recreate");
        Assert.Contains(deployment, f => f.Label == UiText.Words.Current && f.Value == "0");
        var daemon = Facts("DaemonSet", new() { Workload = new() { Misscheduled = 0 } });
        Assert.Contains(daemon, f => f.Label == Expected("Misscheduled", "错调度") && f.Value == "0");
        var hpa = Facts("HorizontalPodAutoscaler", new()
        {
            Autoscaler = new() { CurrentCpuPercent = 0, Target = Ref("Deployment", "web", "") }
        });
        Assert.Contains(hpa, f => f.Label == "CPU %" && f.Value == "0");
        Assert.Contains(hpa, f => f.Label == Expected("Target CPU %", "目标 CPU %") && f.Value == "—");
        Assert.Contains(hpa, f => f.Link?.Id is { Kind: "Deployment", Name: "web", Uid: "" });
        var policy = Facts("NetworkPolicy", new() { Network = new() { IngressRules = 0 } });
        Assert.Contains(policy, f => f.Label == Expected("Ingress rules", "入站规则") && f.Value == "0");
        Assert.Contains(policy, f => f.Label == Expected("Egress rules", "出站规则") && f.Value == "—");
        var storage = Facts("StorageClass", new() { Storage = new() { AllowExpansion = false } });
        Assert.Contains(storage, f => f.Value == UiText.Words.No);
    }

    [Fact]
    public void MissingClaimLocalizedNodeAndMetadataOnlyCustomKind()
    {
        var volume = Facts("PersistentVolume", new() { Storage = new() { Claim = new() { Namespace = "demo" } } });
        Assert.Contains(volume, f => f.Label == "PersistentVolumeClaim" && f.Value == "—");
        Assert.DoesNotContain(volume, f => f.Link != null);
        var node = Item("node");
        node.NodeInfo = new() { InternalIp = "192.0.2.10", AllocatablePods = "0", Unschedulable = false };
        node.Conditions.Add(new Condition { Type = "Ready", Status = "False" });
        var nodes = new ResourcePage(ResourceType.BuiltIns.Single(t => t.Kind == "Node"), Rows(node));
        Assert.Single(nodes.Filter("NOTREADY"));
        Assert.Single(nodes.Filter("NOT READY", ClusterPresentation.MatchesLabel, default));
        Assert.Single(nodes.Filter(Expected("Not ready", "未就绪"), ClusterPresentation.MatchesLabel, default));
        Assert.Contains(Facts("Node", node), f => f.Value == "0");

        var custom = ResourceType.Discovered(Guid.NewGuid(), "example.org", "v1",
            new Resource { Kind = "Node", Name = "nodes" });
        node.Containers.Add(new Container { Image = "hidden" });
        node.Involved = Ref("Pod", "hidden");
        var page = new ResourcePage(custom, Rows(node));
        Assert.Empty(page.Filter("hidden"));
        Assert.Empty(page.Filter("hidden", static (_, _) => true, default));
        var facts = Shell.ObjectFacts(page.Items.Single(), KubeColumn.For(custom.Projection, false)).ToArray();
        Assert.Contains(facts, f => f.Value.Contains("example.org/v1"));
        Assert.DoesNotContain(facts, f => f.Link != null || f.Value is "hidden" or "192.0.2.10");
    }

    [Fact]
    public void FailingPodToEventAndBackUsesObservedUids()
    {
        using var session = new Session();
        var io = Transport(session);
        io.Respond = r =>
        {
            var reply = Data(r);
            if (r.Resource == "pods")
            {
                reply.Rows[0].PodIp = "192.0.2.50";
                reply.Rows[0].Containers[0].LastExitCode = 137;
            }
            if (r.Resource == "events")
            {
                reply.Rows[0].Phase = "Warning";
                reply.Rows[0].Message = "Image unavailable for checkout";
                reply.Rows[0].EventLastSeen = "2026-01-01T12:00:00Z";
            }
            return Task.FromResult(reply);
        };
        using var ui = Mount(out var s);
        s.ActivateBrowser(new ClusterBrowser(io, default, null, TimeProvider.System), "demo");
        ui.RunUntilIdle();
        ui.Click("nav-Deployment");
        Idle(ui, s);
        ui.Click(ui.FindByText("release"));
        ui.Click("related-Children");
        ui.Click("load-ReplicaSets");
        Idle(ui, s);
        ui.Click("load-Pods");
        Idle(ui, s);
        Assert.NotEmpty(ui.FindAllContainingText("CrashLoopBackOff"));
        ui.Click("jump-Pod-broken");
        Idle(ui, s);
        Assert.Equal("broken", s.CurrentItem!.Uid);
        ui.Within("k-facts").FindByText("192.0.2.50");
        Shot(ui, "pod-facts");
        Assert.Contains(Facts("Pod", s.CurrentItem.Data), f => f.Label == UiText.Words.LastExitCode && f.Value == "137");
        ui.Click("related-Events");
        Assert.Equal(4, io.Reads);
        ui.Click("load-Events");
        Idle(ui, s);
        Assert.Equal("ev", Assert.Single(s.Related[Relation.Events].Value!).Id.Uid);
        ui.Click("jump-Event-ev");
        Idle(ui, s);
        ui.Within("k-facts").FindByText("Image unavailable for checkout");
        Assert.Equal("ev", s.CurrentItem!.Uid);
        ui.ExpectText("2026-01-01T12:00:00Z").IsVisible();
        ui.Within("k-facts").FindByText(Expected("Warning", "警告"));
        Shot(ui, "event-facts");
        ui.Click("related-Owners");
        ui.Click("jump-Pod-broken");
        Idle(ui, s);
        Assert.Equal("broken", s.CurrentItem!.Uid);
        Assert.Equal(7, io.Reads);
        Assert.Equal(0, io.Tails);
    }

    [Fact]
    public void ExplicitVolumeClaimScopeAndNameOnlyStorageLinks()
    {
        using var session = new Session();
        var io = Transport(session);
        var volume = new Row { Name = "disk", Uid = "pv", Storage = new()
            { Claim = new() { Namespace = "demo", Name = "data", Uid = "bound" } } };
        var claim = Item("data");
        claim.Uid = "bound";
        claim.Storage = new() { Volume = "disk", StorageClass = "fast" };
        io.Respond = request => Task.FromResult(request.Resource switch
        {
            "persistentvolumes" => Rows(volume),
            "persistentvolumeclaims" when request.Namespace == "demo" && request.Scope == Scope.Namespace => Rows(claim),
            "storageclasses" when request.Scope == Scope.Cluster => Rows(new Row { Name = "fast", Uid = "ssd" }),
            _ => Rows()
        });
        using var ui = Mount(out var s);
        ui.Window.Resize(new Fuju.Size(1350, 1450), 1);
        s.ActivateBrowser(new ClusterBrowser(io, default, null, TimeProvider.System), "");
        ui.RunUntilIdle();
        ChooseKind(ui, "PersistentVolume");
        Idle(ui, s);
        ui.Click(ui.FindByText("disk"));
        Assert.Equal(1, io.Reads);
        ui.Click("jump-PersistentVolumeClaim-data");
        Idle(ui, s);
        Assert.Equal("bound", s.CurrentItem!.Uid);
        ui.Click("related-Owners");
        ui.Expect("jump-PersistentVolume-disk").IsVisible();
        ui.Click("jump-StorageClass-fast");
        Idle(ui, s);
        Assert.Equal("fast", s.Query);
        Assert.Null(s.CurrentItem);
        Assert.Equal("ssd", Assert.Single(s.KPage).Uid);
        Assert.Equal(3, io.Reads);
    }

    [Fact]
    public void VirtualizedRoutesUseOnlyTheSourceNamespace()
    {
        using var session = new Session();
        var io = Transport(session);
        var ingress = Item("edge");
        ingress.Network = new();
        for (var i = 0; i < 256; i++)
            ingress.Network.Routes.Add(new IngressRoute { Service = $"backend-{i}", Host = $"host-{i}.example" });
        io.Respond = r => Task.FromResult(r.Resource == "ingresses" ? Rows(ingress) :
            r.Resource == "services" && r.Namespace == "demo" ? Rows(Item("backend-0")) : Rows());
        using var ui = Mount(out var s);
        ui.Window.Resize(new Fuju.Size(1350, 1200), 1);
        s.ActivateBrowser(new ClusterBrowser(io, default, null, TimeProvider.System), "");
        ui.RunUntilIdle();
        ChooseKind(ui, "Ingress");
        ui.Click("all-ns");
        Idle(ui, s);
        ui.Click(ui.FindByText("edge"));
        Assert.InRange(ui.FindAllContainingText(".example").Count, 2, 60);
        ui.Click("related-Network");
        Assert.InRange(ui.FindAll(n => n.TestIdentifier?.StartsWith("jump-Service-") == true).Count, 2, 50);
        Assert.Equal(2, io.Reads);
        ui.Click("jump-Service-backend-0");
        Idle(ui, s);
        Assert.Null(s.CurrentItem);
        Assert.Equal("backend-0", s.Query);
        Assert.Single(s.KPage);
        Assert.Equal(3, io.Reads);
    }

    [Theory]
    [InlineData("foreign", false)]
    [InlineData("demo", true)]
    [InlineData("demo", false)]
    public void HpaTargetRejectsForeignExpiredOrRecreatedObjects(string ns, bool stale)
    {
        using var session = new Session();
        var io = Transport(session);
        var clock = new TestTime();
        var hpa = Item("scale");
        hpa.Autoscaler = new() { Target = new() { Kind = "Deployment", Namespace = ns, Name = "api", Uid = "old" } };
        io.Respond = r => Task.FromResult(r.Resource == "horizontalpodautoscalers" ? Rows(hpa) : Rows(Item("api")));
        using var ui = Mount(out var s);
        ui.Window.Resize(new Fuju.Size(1350, 1200), 1);
        s.ActivateBrowser(new ClusterBrowser(io, default, null, clock), "demo");
        ui.RunUntilIdle();
        ChooseKind(ui, "HorizontalPodAutoscaler");
        Idle(ui, s);
        ui.Click(ui.FindByText("scale"));
        ui.Click("related-Owners");
        if (stale) clock.Ticks = 31;
        ui.Click("jump-Deployment-api");
        Idle(ui, s);
        if (ns == "foreign" || stale)
        {
            Assert.Equal("scale", s.CurrentItem!.Uid);
            Assert.Equal(1, io.Reads);
        }
        else
        {
            Assert.Null(s.CurrentItem);
            Assert.Equal(UiText.Words.Reselect, s.Error);
            Assert.Equal(2, io.Reads);
        }
    }
}
