using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Forehold.Clusters;
using Forehold.Connections;
using Forehold.Desktop.Cluster;
using Fuju.Accessibility;
using Fuju.Editor;
using Fuju.Testing;
using Fuju.Typography;
using Xunit;

namespace Forehold.Desktop.Tests.ClusterUI;

public sealed partial class Interactions
{
    sealed class ButtonText(string text) : TextSource
    {
        public override int ParagraphCount => 1;
        public override int ParagraphStart(int paragraph) => 0;
        public override int SeparatorLength(int paragraph) => 0;
        public override ReadOnlySpan<char> ParagraphText(int paragraph) => text;
    }

    sealed class Controllers
    {
        const string Path = "/apis/apps/v1/namespaces/demo/deployments";
        const string Current = """
            {"apiVersion":"apps/v1","kind":"Deployment","metadata":{"name":"web","namespace":"demo","uid":"uid-a",
             "resourceVersion":"7","generation":12,"ownerReferences":[{"apiVersion":"apps/v1","kind":"Deployment",
             "name":"operator","controller":true,"uid":"parent"}]},"spec":{"replicas":1,"template":{"metadata":{}}}}
            """;
        internal string Name = "web";
        internal bool Empty;
        internal int Reads;
        internal volatile bool Denied, Replaced;
        internal readonly ConcurrentQueue<(string Method, string Request, string Body)> Mutations = new();
        internal int WriteAttempts => Mutations.Count(m => !m.Request.Contains("dryRun=All"));
        internal int Writes;

        internal (int, string) Serve(string method, string request, string payload)
        {
            if (method == "GET" && request == Path + "/" + Name) Interlocked.Increment(ref Reads);
            var current = Current.Replace("web", Name);
            if (Replaced) current = current.Replace("uid-a", "uid-b");
            if (method == "GET")
            {
                if (request.Contains("watch=true")) return (403, "{}");
                return request.Split('?')[0] switch
                {
                    "/apis/apps/v1" => (200, """{"groupVersion":"apps/v1","resources":[{"name":"deployments","kind":"Deployment","namespaced":true,"verbs":["list","get","create","patch","delete"]}]}"""),
                    Path => (200, $$"""{"kind":"DeploymentList","apiVersion":"apps/v1","metadata":{"resourceVersion":"7"},"items":[{{(Empty ? "" : current)}}]}"""),
                    var path when path == Path + "/" + Name || path == Path + "/" + Name + "/scale" => (200, current),
                    _ => (404, "{}")
                };
            }
            Mutations.Enqueue((method, request, payload));
            if (Denied) return (403, "{}");
            if (Replaced && method == "PATCH") return (409, "{}");
            if (!request.Contains("dryRun=All")) Interlocked.Increment(ref Writes);
            if (method == "DELETE") return (200, current);
            var data = JsonNode.Parse(payload)!;
            if (method == "PATCH") data["metadata"] = JsonNode.Parse(current)!["metadata"]!.DeepClone();
            if (!request.Contains("dryRun=All"))
            {
                data["metadata"]!["uid"] = "uid-a";
                data["metadata"]!["resourceVersion"] = "8";
            }
            return (method == "POST" ? 201 : 200, data.ToJsonString());
        }
    }

    UITest Workloads(PodStreamFixture api, Controllers controllers, out Shell shell)
    {
        api.Workloads = controllers.Serve;
        var ui = Streams(api, out shell, false, false);
        var s = shell;
        ui.Expect("workload-Create").IsVisible();
        ui.Click("nav-Deployment");
        Wait(ui, () => !s.Loading && !s.Filtering);
        Assert.Empty(s.Error);
        Assert.True(s.Browser!.Direct);
        ui.Window.Resize(new Fuju.Size(800, 560), 1);
        ui.RunUntilIdle();
        if (!controllers.Empty) ui.Click(ui.FindByText(controllers.Name));
        return ui;
    }

    static Shell.WorkloadDialog AllowWorkload(UITest ui, Shell s, string verb)
    {
        ui.Click("workload-" + verb);
        Assert.True(s.Browser!.Direct);
        Visible(ui, "workload-cancel");
        return ui.Find<Shell.WorkloadDialog>();
    }

    static void ReviewWorkload(UITest ui, Shell.WorkloadDialog dialog)
    {
        ui.Click("workload-preview");
        Wait(ui, () => !dialog.Busy);
        Assert.Empty(dialog.Error);
        Assert.NotNull(dialog.Preview);
        Assert.False(ui.Find<DiffEditorNode>().Hunks.IsEmpty);
    }

    sealed partial class ManifestFixture : IWorkloadIO
    {
        internal readonly List<WorkloadAction> Submitted = [];

        public Task<(State, WorkloadDiff?)> PreviewWorkloadAsync(WorkloadAction action, ManifestTarget? target, string yaml)
            => ReviewNode(action, target, yaml);

        public Task<(State, WorkloadDiff?)> PrepareWorkloadAsync(WorkloadAction action, ManifestTarget? target, string yaml)
            => ReviewNode(action, target, "");

        Task<(State, WorkloadDiff?)> ReviewNode(WorkloadAction action, ManifestTarget? target, string after)
        {
            target ??= new ManifestTarget { Version = "v1", Resource = "nodes", Kind = "Node", Name = "example-node" };
            var diff = new WorkloadDiff(target, "", after, DateTimeOffset.UtcNow.AddMinutes(1), () =>
            {
                Submitted.Add(action);
                return Task.FromResult<(State, ManifestTarget?)>((State.Submitted, null));
            }, () => { });
            return Task.FromResult<(State, WorkloadDiff?)>((State.Ok, diff));
        }
    }

    [Theory]
    [InlineData(WorkloadAction.Apply)]
    [InlineData(WorkloadAction.Delete)]
    public void WorkloadClusterScopedNodeWithSelectedNamespace(WorkloadAction action)
    {
        using var session = new Session();
        using var ui = MountNode(session, out var io, out var shell);
        var dialog = AllowWorkload(ui, shell, action.ToString());
        Assert.Empty(dialog.Error);
        if (action == WorkloadAction.Apply)
        {
            ui.Click("workload-read");
            Wait(ui, () => !dialog.Busy);
            Assert.Empty(dialog.Error);
            ReviewWorkload(ui, dialog);
            ui.Expect("workload-apply").IsEnabled();
            Assert.NotEmpty(ui.FindAllContainingText(" · worker\nUID uid"));
            ui.Click("workload-apply");
        }
        else
        {
            ui.Within(dialog).ExpectText(Expected("Delete worker?", "确认删除 worker 吗？")).IsVisible();
            ui.Click("workload-preview");
            Wait(ui, () => !dialog.Busy);
            ui.Expect("workload-status").HasText(Expected("Dry run passed.", "预演通过。"));
        }
        Assert.Empty(io.Submitted);
        ui.Click("workload-confirm");
        Wait(ui, () => !shell.Saving);
        Assert.Equal(action, Assert.Single(io.Submitted));
        Assert.Contains("Node worker · UID uid", shell.Notice);
    }

    [Fact]
    public void WorkloadDeleteExpiresOnNamespaceChange()
    {
        using var api = new PodStreamFixture(Path.Combine(dir.FullName, "config"));
        var server = new Controllers();
        using var ui = Workloads(api, server, out var shell);
        var dialog = AllowWorkload(ui, shell, "Delete");
        ui.Expect("workload-confirm").IsEnabled();
        shell.ScopeName = "other";
        ui.RunUntilIdle();
        Assert.NotEmpty(dialog.Error);
        ui.Expect("workload-confirm").IsAbsent();
        Assert.Empty(server.Mutations);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WorkloadCreateFromEmptyList(bool file)
    {
        using var api = new PodStreamFixture(Path.Combine(dir.FullName, "config"));
        var server = new Controllers { Empty = true };
        using var ui = Workloads(api, server, out var s);
        Shot(ui, "workload-empty");
        ui.Click("workload-Create");
        ui.Click("workload-abort");
        var dialog = AllowWorkload(ui, s, "Create");
        ui.Expect("workload-code").IsFocused();
        Assert.False(ui.Find<CodeEditorNode>().IsReadOnly);
        Assert.Equal(Shell.WorkloadTemplate(ResourceType.Deployments, "demo"), dialog.Draft!.Text);
        ui.Expect("workload-preview").HasText(Expected("Dry Run", "预演"));
        ui.Expect("workload-create").HasText(Expected("Create", "创建"));
        ui.Expect("workload-abort").HasText(Expected("Cancel", "取消"));
        ui.Expect("workload-status").HasText("");
        if (file)
        {
            var path = Path.Combine(dir.FullName, "fixture.yml");
            File.WriteAllText(path, Shell.WorkloadTemplate(ResourceType.Deployments, "demo").Replace("example-deployment", "mine"));
            ui.Click("workload-file");
            ui.AnswerFilePicker(path);
            Wait(ui, () => !dialog.Busy);
            Assert.Contains("mine", dialog.Draft!.Text);
        }
        Assert.Empty(server.Mutations);
        if (!file) Shot(ui, "workload-editor");
        ui.Click("workload-preview");
        Wait(ui, () => !dialog.Busy);
        ui.Expect("workload-status").HasText(Expected("Dry run passed.", "预演通过。"));
        ui.Expect("workload-confirm").IsAbsent();
        Assert.Null(dialog.Preview);
        Assert.Empty(ui.FindAll(n => n is DiffEditorNode));
        var check = Assert.Single(server.Mutations);
        Assert.Contains("dryRun=All", check.Request);
        Assert.Equal(file ? "mine" : "example-deployment", (string?)JsonNode.Parse(check.Body)!["metadata"]!["name"]);
        if (!file) Shot(ui, "workload-create-passed");
        OpenCreate(ui, dialog);
        ui.Press(Fuju.Key.Escape);
        ui.Expect("workload-confirm").IsAbsent();
        OpenCreate(ui, dialog);
        Assert.Single(server.Mutations);
        Assert.Equal(0, server.Writes);
        if (!file) ShotCallout(ui, "workload-create");
        ui.DoubleClick(ui.FindByTestId("workload-confirm"));
        Wait(ui, () => !s.Saving);
        Assert.Equal(1, server.Writes);
        Assert.Collection(server.Mutations,
            m => Assert.Contains("dryRun=All", m.Request),
            m => Assert.DoesNotContain("dryRun", m.Request));
        Assert.Equal(2, api.Requests.Count(path => path.Contains("/deployments?limit=")));
        Assert.All(server.Mutations, m => Assert.Equal("POST", m.Method));
        Assert.False(s.Snapshot!.IsCurrent);
    }

    [Theory]
    [InlineData("Apply", false)]
    [InlineData("Apply", true)]
    [InlineData("Delete", false)]
    [InlineData("Delete", true)]
    public void WorkloadExactController(string verb, bool fail)
    {
        using var api = new PodStreamFixture(Path.Combine(dir.FullName, "config"));
        var server = new Controllers();
        using var ui = Workloads(api, server, out var s);
        Shot(ui, "workload-row");
        var dialog = AllowWorkload(ui, s, verb);
        Assert.Equal("operator", s.CurrentItem!.Owner);
        if (verb == "Apply")
        {
            Assert.NotEmpty(ui.FindAllContainingText(Expected("Controller operator", "控制器 operator")));
            Assert.Empty(server.Mutations);
            ui.Click("workload-read");
            Wait(ui, () => !dialog.Busy);
            Assert.Empty(dialog.Error);
            Assert.DoesNotContain("ownerReferences", dialog.Draft!.Text);
            dialog.Draft.Text = dialog.Draft.Text.Replace("replicas: 1", "replicas: 2");
            ReviewWorkload(ui, dialog);
        }
        else
        {
            Wait(ui, () => !dialog.Busy);
            Assert.Empty(dialog.Error);
            Assert.Null(dialog.Preview);
            Assert.Empty(server.Mutations);
            var modal = ui.Within(dialog);
            modal.ExpectText(Expected("Delete Deployment", "删除 Deployment")).IsVisible();
            modal.ExpectText(Expected("Delete demo / web?", "确认删除 demo / web 吗？")).IsVisible();
            Assert.Equal(2, modal.FindAllByRole(SemanticRole.Label).Count);
            Assert.Equal(3, modal.FindAllByRole(SemanticRole.Button).Count);
            modal.FindByRole(SemanticRole.Button, Expected("Cancel", "取消"));
            modal.FindByRole(SemanticRole.Button, Expected("Delete", "删除"));
            modal.Expect("workload-cancel").IsFocused();
            modal.Expect("workload-confirm").IsEnabled();
            modal.Expect("workload-status").IsAbsent();
            modal.Expect("workload-preview").IsEnabled().HasText(Expected("Dry Run", "预演"));
            Shot(ui, "workload-Delete-open");
            ui.DoubleClick(ui.FindByTestId("workload-preview"));
            Wait(ui, () => !dialog.Busy);
            Assert.Null(dialog.Preview);
            Assert.Empty(ui.Window.Popups);
            modal.Expect("workload-status").HasText(Expected("Dry run passed.", "预演通过。"));
            modal.Expect("workload-cancel").IsFocused();
            modal.Expect("workload-confirm").IsEnabled();
            Assert.Empty(modal.FindAll(n => n is DiffEditorNode or CodeEditorNode));
            Assert.Contains("dryRun=All", Assert.Single(server.Mutations).Request);
        }
        Assert.Equal(0, server.Writes);
        Shot(ui, "workload-" + verb);
        if (fail)
        {
            server.Replaced = verb == "Apply";
            server.Denied = verb == "Delete";
        }
        if (verb == "Apply")
        {
            ui.Expect("workload-apply").HasText(Expected("Apply", "应用"));
            ui.Expect("workload-confirm").IsAbsent();
            ui.Click("workload-apply");
            CheckCallout(ui, "workload-apply", "workload-confirm");
            ShotCallout(ui, "workload-apply-confirm");
            ui.Press(Fuju.Key.Enter);
            ui.Press(Fuju.Key.Enter);
            Assert.Single(server.Mutations);
            ui.DoubleClick(ui.FindByTestId("workload-confirm"));
        }
        else ui.Click("workload-confirm");
        Wait(ui, () => fail ? !dialog.Busy : !s.Saving);
        Assert.Equal(1, server.WriteAttempts);
        Assert.Equal(fail ? 0 : 1, server.Writes);
        Assert.False(s.Snapshot!.IsCurrent);
        if (!fail) Shot(ui, "workload-submitted");
        if (fail)
        {
            Assert.NotEmpty(dialog.Error);
            ui.Expect("workload-confirm").IsAbsent();
            if (verb == "Delete") Assert.Equal(Expected("Permission denied.", "权限不足。"), dialog.Error);
            ui.Click(verb == "Delete" ? "workload-cancel" : "workload-close");
        }
        Assert.Equal(2, server.Mutations.Count);
        if (verb == "Delete")
        {
            Assert.Equal(3, server.Reads);
            Assert.DoesNotContain("dryRun", server.Mutations.Last().Request);
        }
        Assert.All(server.Mutations, m =>
        {
            Assert.StartsWith("/apis/apps/v1/namespaces/demo/deployments/web", m.Request);
            Assert.Equal(verb == "Apply" ? "PATCH" : "DELETE", m.Method);
            var data = JsonNode.Parse(m.Body)!;
            var pin = data[verb == "Apply" ? "metadata" : "preconditions"]!;
            Assert.Equal("uid-a", (string?)pin["uid"]);
            Assert.Equal("7", (string?)pin["resourceVersion"]);
            Assert.Null(data["propagationPolicy"]);
        });
    }

    [Theory]
    [InlineData("edit")]
    [InlineData("invalid")]
    [InlineData("target")]
    [InlineData("scope")]
    public void WorkloadApplyDismissalAndStaleReview(string reason)
    {
        using var api = new PodStreamFixture(Path.Combine(dir.FullName, "config"));
        var server = new Controllers();
        using var ui = Workloads(api, server, out var s);
        var dialog = AllowWorkload(ui, s, "Apply");
        ui.Click("workload-read");
        Wait(ui, () => !dialog.Busy);
        dialog.Draft!.Text = dialog.Draft.Text.Replace("replicas: 1", "replicas: 2");
        var edited = dialog.Draft.Text;
        ReviewWorkload(ui, dialog);
        var preview = dialog.Preview;
        var diff = ui.Find<DiffEditorNode>();
        foreach (bool outside in new[] { false, true })
        {
            ui.Click("workload-apply");
            ui.Expect("workload-confirm").IsEnabled();
            if (outside) ui.Window.Click(UITest.CenterOf(diff));
            else ui.Press(Fuju.Key.Escape);
            ui.Expect("workload-confirm").IsAbsent();
            Assert.Same(diff, ui.Find<DiffEditorNode>());
            Assert.Same(preview, dialog.Preview);
            Assert.Equal(edited, dialog.Draft.Text);
        }
        ui.Click("workload-apply");
        ui.Expect("workload-confirm").IsEnabled();
        if (reason == "target")
        {
            var profile = s.Target;
            s.Target = null;
            ui.RunUntilIdle();
            s.Target = profile;
        }
        else if (reason == "invalid")
        {
            s.View!.Invalidate();
            s.AgeVersion++;
        }
        else if (reason == "scope") s.ScopeName = "other";
        else dialog.Draft.Insert(0, "# revised\n");
        ui.RunUntilIdle();
        ui.Expect("workload-confirm").IsAbsent();
        if (reason is "invalid" or "scope") ui.Expect("workload-apply").IsDisabled();
        if (reason == "edit") Assert.Null(dialog.Preview);
        if (reason == "target") ui.Expect("workload-apply").IsEnabled();
        Assert.EndsWith(edited, dialog.Draft.Text);
        Assert.Single(server.Mutations);
        Assert.Equal(0, server.Writes);
    }

    [Theory]
    [InlineData("rollout")]
    [InlineData("scale")]
    [InlineData("yaml")]
    [InlineData("delete")]
    public void DirectManagedWorkloadChangesUseOneLease(string action)
    {
        using var api = new PodStreamFixture(Path.Combine(dir.FullName, "config"));
        var server = new Controllers();
        using var ui = Workloads(api, server, out var shell);
        var browser = shell.Browser!;
        shell.Options = shell.Options with { ConfirmChanges = false };
        switch (action)
        {
            case "rollout":
                ui.Click("rollout");
                break;
            case "scale":
                ui.Click("k-Scale");
                ui.Type("parameter", "2");
                ui.Click("preview-action");
                break;
            case "yaml":
                ui.Click("k-yaml");
                var dialog = ui.Find<Shell.ManifestDialog>();
                Wait(ui, () => !dialog.Busy);
                Assert.Empty(dialog.Error);
                dialog.Draft.Text = dialog.Draft.Text.Replace("replicas: 1", "replicas: 2");
                ui.Click("manifest-dry-run");
                Wait(ui, () => !dialog.Busy);
                Assert.Empty(dialog.Error);
                ui.Click("manifest-save");
                Wait(ui, () => !dialog.Busy);
                Assert.Empty(dialog.Error);
                break;
            default:
                Wait(ui, () => shell.Readings.ContainsKey(ResourceType.Pods));
                ui.Click("workload-Delete");
                break;
        }
        Wait(ui, () => !shell.Inspecting && !shell.Dispatching);
        if (action == "delete")
        {
            Assert.StartsWith(Expected("Delete", "删除") + " · web · ", shell.Notice);
            Assert.Empty(shell.Readings);
        }
        Assert.Same(browser, shell.Browser);
        Assert.False(browser.Lease.Lifetime.IsCancellationRequested);
        Assert.Equal(1, server.Writes);
        var submitted = Assert.Single(server.Mutations, m => !m.Request.Contains("dryRun=All"));
        Assert.Contains("uid-a", submitted.Body);
        Assert.Contains("resourceVersion", submitted.Body);
        if (action == "rollout") Assert.Contains("restartedAt", submitted.Body);
        if (action == "scale") Assert.Contains("/scale?", submitted.Request);
        if (action is "scale" or "yaml") Assert.Equal(2, server.Mutations.Count);
    }

    [Fact]
    public void WorkloadDeleteDirectChecksAndSubmitsOnlyOnce()
    {
        using var api = new PodStreamFixture(Path.Combine(dir.FullName, "config"));
        var server = new Controllers();
        using var ui = Workloads(api, server, out var s);
        AllowWorkload(ui, s, "Delete");
        Assert.Empty(server.Mutations);
        ui.DoubleClick(ui.FindByTestId("workload-confirm"));
        Wait(ui, () => !s.Saving);
        Assert.Empty(ui.Window.Popups);
        Assert.Equal(2, server.Reads);
        Assert.DoesNotContain("dryRun", Assert.Single(server.Mutations).Request);
        Assert.All(server.Mutations, m => Assert.Equal("DELETE", m.Method));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WorkloadDeleteWaitsForDryRunBeforeCancel(bool direct)
    {
        using var release = new ManualResetEventSlim();
        using var api = new PodStreamFixture(Path.Combine(dir.FullName, "config"));
        var server = new Controllers();
        using var ui = Workloads(api, server, out var s);
        var dialog = AllowWorkload(ui, s, "Delete");
        using var waiting = new ManualResetEventSlim();
        api.Workloads = (method, request, payload) =>
        {
            var response = server.Serve(method, request, payload);
            // Stall preparation before dispatch, or the explicit dry-run request itself.
            if (direct ? method == "GET" && request.EndsWith("/deployments/web") : method == "DELETE")
            {
                waiting.Set();
                release.Wait(TimeSpan.FromSeconds(12));
            }
            return response;
        };
        try
        {
            var button = direct ? "workload-confirm" : "workload-preview";
            ui.Click(button);
            Wait(ui, () => waiting.IsSet);
            Assert.True(dialog.Busy);
            ui.Expect("workload-confirm").IsDisabled();
            ui.Expect("workload-preview").IsDisabled();
            Shot(ui, direct ? "workload-Delete-busy" : "workload-Delete-checking");
            var control = ui.FindByTestId(button);
            var label = ui.Within(control).Find<Fuju.TextNode>();
            Assert.Equal(Expected("Working…", "正在处理…"), label.Content);
            Assert.False(label.IsTrimmed);
            Assert.Equal(1, label.LineCount);
            var layout = new TextLayout(new ButtonText(label.Content));
            var system = ui.Platform.TextSystem;
            layout.Layout(system, new TextLayoutOptions(system.ResolveFont(label.FontDescriptor), label.TextSize));
            Assert.True(layout.Width > 0 && label.Bounds.Width >= layout.Width);
            Assert.True(control.Bounds.Width >= layout.Width + control.ContentPadding.Horizontal);
            ui.Press(Fuju.Key.Escape);
            Assert.True(s.Saving);
            ui.Expect("workload-cancel").IsDisabled();
            if (direct)
            {
                var profile = s.Target;
                s.Target = null;
                ui.RunUntilIdle();
                s.Target = profile;
                ui.RunUntilIdle();
            }
        }
        finally { release.Set(); }
        Wait(ui, () => !dialog.Busy || !dialog.IsMounted);
        Assert.Equal(0, server.Writes);
        ui.Expect("workload-cancel").IsFocused();
        if (direct)
        {
            ui.Expect("workload-confirm").IsAbsent();
            Assert.Null(dialog.Preview);
        }
        ui.Press(Fuju.Key.Escape);
        Assert.False(s.Saving);
        ui.Click("workload-Delete");
        var next = ui.Find<Shell.WorkloadDialog>();
        Assert.False(dialog.IsMounted);
        Assert.Null(next.Preview);
        ui.Click("workload-cancel");
        Assert.Equal(1, server.Reads);
        if (direct) Assert.Empty(server.Mutations);
        else Assert.Contains("dryRun=All", Assert.Single(server.Mutations).Request);
        Assert.Equal(0, server.Writes);
    }

    [Fact]
    public void WorkloadDeleteTargetChangeAfterDispatchDoesNotRetry()
    {
        using var release = new ManualResetEventSlim();
        using var api = new PodStreamFixture(Path.Combine(dir.FullName, "config"));
        var server = new Controllers();
        using var ui = Workloads(api, server, out var s);
        var dialog = AllowWorkload(ui, s, "Delete");
        api.Workloads = (method, request, payload) =>
        {
            var response = server.Serve(method, request, payload);
            if (method == "DELETE") release.Wait(TimeSpan.FromSeconds(12));
            return response;
        };
        try
        {
            ui.Click("workload-confirm");
            Wait(ui, () => server.WriteAttempts == 1);
            Assert.True(dialog.Busy);
            var profile = s.Target;
            s.Target = null;
            ui.RunUntilIdle();
            s.Target = profile;
            ui.RunUntilIdle();
            ui.Expect("workload-confirm").IsDisabled();
        }
        finally { release.Set(); }
        Wait(ui, () => !s.Saving);
        Assert.Equal(2, server.Reads);
        Assert.DoesNotContain("dryRun", Assert.Single(server.Mutations).Request);
    }

    [Theory]
    [InlineData("workload-confirm")]
    [InlineData("workload-preview")]
    public void WorkloadDeleteDeniedCannotConfirm(string button)
    {
        using var api = new PodStreamFixture(Path.Combine(dir.FullName, "config"));
        var server = new Controllers { Denied = true };
        using var ui = Workloads(api, server, out var s);
        var dialog = AllowWorkload(ui, s, "Delete");
        ui.Click(button);
        Wait(ui, () => !dialog.Busy);
        ui.Within(dialog).ExpectText(Expected("Permission denied.", "权限不足。")).IsVisible();
        Shot(ui, "workload-Delete-denied");
        ui.Expect("workload-confirm").IsAbsent();
        ui.Click("workload-cancel");
        Assert.False(s.Saving);
        Assert.Single(server.Mutations);
        Assert.Equal(button == "workload-confirm" ? 1 : 0, server.WriteAttempts);
        Assert.Equal(0, server.Writes);
    }

    [Fact]
    public void WorkloadDeleteDoesNotRenewExpiredApproval()
    {
        using var api = new PodStreamFixture(Path.Combine(dir.FullName, "config"));
        var server = new Controllers();
        using var ui = Workloads(api, server, out var s);
        var dialog = AllowWorkload(ui, s, "Delete");
        ui.Click("workload-preview");
        Wait(ui, () => !dialog.Busy);
        Assert.Null(dialog.Preview);
        var view = s.View!;
        api.Workloads = (method, request, payload) =>
        {
            // Retire the new pending action while the preparation read is still in flight.
            if (method == "GET" && request.EndsWith("/deployments/web")) view.ClearDetail();
            return server.Serve(method, request, payload);
        };
        ui.Click("workload-confirm");
        Wait(ui, () => !dialog.Busy);
        Assert.Null(dialog.Preview);
        ui.Expect("workload-confirm").IsAbsent();
        ui.Expect("workload-status").HasText(Expected("Review expired. Refresh and try again.", "预演已过期，请刷新后重试。"));
        Assert.Equal(2, server.Reads);
        Assert.Contains("dryRun=All", Assert.Single(server.Mutations).Request);
    }

    [Theory]
    [InlineData("uid")]
    [InlineData("resourceVersion")]
    public void WorkloadDeleteRechecksIdentityAtConfirmation(string field)
    {
        using var api = new PodStreamFixture(Path.Combine(dir.FullName, "config"));
        var server = new Controllers();
        using var ui = Workloads(api, server, out var s);
        var dialog = AllowWorkload(ui, s, "Delete");
        api.Workloads = (method, request, payload) =>
        {
            var response = server.Serve(method, request, payload);
            if (server.Reads != 2 || method != "GET" || !request.EndsWith("/deployments/web")) return response;
            var changed = JsonNode.Parse(response.Item2)!;
            changed["metadata"]![field] = field == "uid" ? "uid-b" : "8";
            return (200, changed.ToJsonString());
        };
        ui.Click("workload-confirm");
        Wait(ui, () => !dialog.Busy);
        Assert.Equal(2, server.Reads);
        Assert.Empty(server.Mutations);
        ui.Expect("workload-confirm").IsAbsent();
        ui.Expect("workload-status").HasText(Expected("Target changed. Refresh and try again.", "目标已更改，请刷新后重试。"));
    }

    [Fact]
    public void WorkloadDeleteWrapsLongNameAndDefaultsToCancel()
    {
        using var api = new PodStreamFixture(Path.Combine(dir.FullName, "config"));
        var server = new Controllers { Name = new string('w', 253) };
        using var ui = Workloads(api, server, out var s);
        var dialog = AllowWorkload(ui, s, "Delete");
        Wait(ui, () => !dialog.Busy);
        Assert.Empty(dialog.Error);
        var question = ui.FindByText(Expected($"Delete demo / {server.Name}?", $"确认删除 demo / {server.Name} 吗？"));
        Assert.True(question.Bounds.Height > 40);
        ui.Expect("workload-confirm").IsVisible();
        Shot(ui, "workload-Delete-long");
        ui.Press(Fuju.Key.Enter);
        Assert.False(s.Saving);
        Assert.Empty(server.Mutations);
        Assert.Equal(0, server.Writes);
    }

    [Fact]
    public void WorkloadReplacementCannotResume()
    {
        using var api = new PodStreamFixture(Path.Combine(dir.FullName, "config"));
        var server = new Controllers();
        using var ui = Workloads(api, server, out var s);
        ui.Click("workload-Delete");
        server.Replaced = true;
        ui.Click("workload-confirm");
        var dialog = ui.Find<Shell.WorkloadDialog>();
        Wait(ui, () => !dialog.Busy);
        Assert.NotEmpty(dialog.Error);
        ui.Click("workload-cancel");
        Assert.False(s.Saving);
        Assert.Empty(server.Mutations);
    }

    [Fact]
    public void WorkloadCancelDiscardAndStaleTarget()
    {
        using var api = new PodStreamFixture(Path.Combine(dir.FullName, "config"));
        var server = new Controllers();
        using var ui = Workloads(api, server, out var s);
        var browser = s.Browser!;
        Assert.True(browser.Granted(WorkloadAction.Delete, "demo"));
        var dialog = AllowWorkload(ui, s, "Delete");
        browser = s.Browser!;
        Assert.True(browser.Granted(WorkloadAction.Delete, "other"));
        Assert.True(browser.Granted(WorkloadAction.Apply, "demo"));
        Assert.True(browser.Granted(WorkloadAction.Create, "demo"));
        ui.Click("workload-preview");
        Wait(ui, () => !dialog.Busy);
        Assert.Null(dialog.Preview);
        Assert.Null(s.View!.PendingAction);
        var canceled = Assert.IsType<WorkloadDiff>(ui.Await(browser.PrepareWorkloadAsync(s.View,
            WorkloadAction.Delete, s.CurrentItem, "")).Diff);
        Assert.Empty(canceled.Before);
        Assert.Empty(canceled.After);
        Assert.True(browser.CanConfirmWorkload(s.View, canceled));
        browser.DiscardWorkload(s.View, canceled);
        ui.Press(Fuju.Key.Escape);
        Assert.False(s.Saving);
        Assert.Equal(State.Expired, ui.Await(browser.ConfirmWorkloadAsync(s.View!, canceled)).State);
        ui.RunAnimations();
        Assert.False(dialog.IsMounted);
        ui.Click("workload-Delete");
        dialog = ui.Find<Shell.WorkloadDialog>();
        ui.Click("workload-preview");
        Wait(ui, () => !dialog.Busy);
        Assert.Null(dialog.Preview);
        Assert.Null(s.View!.PendingAction);
        s.View.Invalidate();
        s.AgeVersion++;
        ui.RunUntilIdle();
        ui.Expect("workload-confirm").IsAbsent();
        ui.Click("workload-cancel");
        ui.Expect("workload-Apply").IsDisabled();
        ui.Expect("workload-Delete").IsDisabled();
        Assert.Equal(2, server.Mutations.Count);
        Assert.All(server.Mutations, m => Assert.Contains("dryRun=All", m.Request));
        Assert.Equal(0, server.Writes);
    }

    [Fact]
    public void WorkloadModifiedDraftAndWrongNamespaceCannotConfirm()
    {
        using var api = new PodStreamFixture(Path.Combine(dir.FullName, "config"));
        var server = new Controllers { Empty = true };
        using var ui = Workloads(api, server, out var s);
        var dialog = AllowWorkload(ui, s, "Create");
        var draft = dialog.Draft!;
        var original = draft.Text;
        draft.Text = original.Replace("'demo'", "'other'");
        ui.Click("workload-preview");
        Wait(ui, () => !dialog.Busy);
        Assert.NotEmpty(dialog.Error);
        Assert.Empty(server.Mutations);
        draft.Text = original;
        OpenCreate(ui, dialog);
        draft.Insert(0, "# revised\n");
        ui.RunUntilIdle();
        ui.Expect("workload-confirm").IsAbsent();
        ui.PressShortcut('s');
        ui.Click("workload-cancel");
        ui.Click("workload-discard");
        Assert.False(s.Saving);
        Assert.Empty(server.Mutations);
    }

    [Fact]
    public void WorkloadTemplatesAndApplyMetadata()
    {
        var types = ResourceType.BuiltIns.Where(t => t.Group is "apps" or "batch").ToArray();
        Assert.Equal(6, types.Length);
        foreach (var type in types)
        {
            var yaml = Shell.WorkloadTemplate(type, "123");
            var target = new ManifestTarget { Group = type.Group, Version = "v1", Kind = type.Kind, Namespace = "123" };
            Assert.Null(Shell.ManifestDialog.Inspect(yaml, target, default, create: true));
            Assert.Contains("containers:", yaml);
        }
        const string extra = "  creationTimestamp: 2025-01-01\n  finalizers:\n    - protected\n  generation: 2\n";
        const string labels = "  labels:\n    generation: '01'\n  annotations:\n    note: |\n      generation: 2\n";
        var expected = ManifestFixture.Original.Replace("  name: web", labels + "  name: web");
        Assert.Equal(expected, Shell.ApplyDraft(expected.Replace("  name: web", extra + "  name: web")));
    }
}
