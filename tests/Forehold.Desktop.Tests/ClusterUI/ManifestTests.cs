using Forehold.Application;
using Forehold.Clusters;
using Forehold.Connections;
using Forehold.Desktop.Cluster;
using Forehold.Diagnostics;
using Fuju.Editor;
using Fuju.Testing;
using Xunit;

namespace Forehold.Desktop.Tests.ClusterUI;

public sealed partial class Interactions
{
    sealed partial class ManifestFixture(SessionLease lease, bool node = false) : IClusterIO, IManifestIO
    {
        public SessionLease Lease => lease;
        internal int Reads, DryRuns, Saves;
        internal State Result = State.Submitted;
        internal Action? OnSave;
        internal TaskCompletionSource? Delay;
        internal const string Original = "apiVersion: apps/v1\nkind: Deployment\nmetadata:\n" +
            "  namespace: demo\n  name: web\n  uid: uid\n  resourceVersion: '1'\nspec:\n  replicas: 1\n";

        public Task<Reply> ReadAsync(Request request) => Task.FromResult(new Reply
        {
            State = State.Ok,
            Rows = { node
                ? new Row { Name = "worker", Uid = "uid", Revision = "1" }
                : new Row { Namespace = "demo", Name = "web", Uid = "uid", Revision = "1" } }
        });

        public Task<ManifestResult> ReadManifestAsync(ManifestTarget target)
        {
            Reads++;
            Assert.Equal(node ? "nodes" : "deployments", target.Resource);
            Assert.Equal(node ? "" : "demo", target.Namespace);
            Assert.Equal("uid", target.Uid);
            Assert.Equal("1", target.Revision);
            Assert.Equal(node ? "worker" : "web", target.Name);
            var yaml = node ? "apiVersion: v1\nkind: Node\nmetadata:\n  name: worker\n  uid: uid\n  resourceVersion: '1'\n" : Original;
            return Task.FromResult(new ManifestResult(State.Ok, new(target, yaml, true, async (text, save) =>
            {
                if (!save) { DryRuns++; return new(State.Ok, preview: text + "# server\n"); }
                Saves++;
                OnSave?.Invoke();
                if (Delay != null) await Delay.Task;
                if (Result == State.Interrupted) throw new IOException("private");
                if (Result != State.Submitted || lease.Lifetime.IsCancellationRequested) return new(Result);
                var next = target.Clone();
                next.Revision = "2";
                return new(State.Submitted, new(next, text + "# accepted\n", true, (_, _) => throw new Exception()));
            })));
        }

        public Task<(State, LogEntry?)> LogsAsync(PodSnapshot snapshot, bool previous) => throw new NotSupportedException();
        public Task<Reply> PreviewAsync(Reference source, int replicas) => throw new NotSupportedException();
        public Task<Reply> ConfirmAsync(string ticket, bool zero) => throw new NotSupportedException();
        public Task<Reply> ResolveAsync(Reference source, uint port) => throw new NotSupportedException();
        public Task<Reply> StartAsync(Choice choice, uint local) => throw new NotSupportedException();
        public Task<Reply> StopAsync(string ticket) => throw new NotSupportedException();
    }

    SessionLease ManifestLease(Session session, bool update = true)
    {
        var profile = Profile.ForTarget(new KubeconfigTarget(), Path.Combine(dir.FullName, "fixture"), "east");
        Files.Change(null, profile);
        return session.Activate(profile, "fixture", "east", "pin", !update);
    }

    UITest MountManifest(Session session, out ManifestFixture fixture, out Shell.ManifestDialog dialog, bool update = true)
    {
        fixture = new(ManifestLease(session, update));
        var ui = Mount(out var shell);
        shell.ActivateBrowser(new(fixture, new(ReadYaml: true, UpdateYaml: update), null, TimeProvider.System), "demo");
        ui.RunUntilIdle();
        ui.Click("nav-Deployment");
        Wait(ui, () => !shell.Loading && !shell.Filtering);
        ui.Click(ui.FindByText("web"));
        ui.Click("k-yaml");
        var d = dialog = ui.Find<Shell.ManifestDialog>();
        Wait(ui, () => !d.Busy);
        Assert.Empty(d.Error);
        Assert.Equal(1, fixture.Reads);
        return ui;
    }

    UITest MountNode(Session session, out ManifestFixture io, out Shell shell)
    {
        io = new(ManifestLease(session), node: true);
        var ui = Mount(out shell);
        shell.ActivateBrowser(ClusterBrowser.CreateDirect(io), "default");
        ui.RunUntilIdle();
        ui.Click("nav-Node");
        Idle(ui, shell);
        Assert.Equal("default", shell.ScopeName);
        Assert.Empty(shell.View!.Namespace);
        ui.Click(ui.FindByText("worker"));
        return ui;
    }

    [Theory]
    [InlineData("default")]
    [InlineData(ResourceView.All)]
    public void ManifestSaveClusterScopedNodeWithSelectedNamespace(string scope)
    {
        using var session = new Session();
        using var ui = MountNode(session, out var io, out var shell);
        shell.ScopeName = scope;
        ui.Click("k-yaml");
        var dialog = ui.Find<Shell.ManifestDialog>();
        Wait(ui, () => !dialog.Busy);
        Assert.Empty(dialog.Error);
        dialog.Draft.Insert(0, "# edited\n");
        ui.Expect("manifest-save").IsEnabled();
        ui.Click("manifest-save");
        Assert.NotEmpty(ui.FindAllContainingText("v1 · Node worker"));
        ui.Click("manifest-confirm");
        Wait(ui, () => !dialog.Busy);
        Assert.Equal(1, io.Saves);
        Assert.False(dialog.Dirty);
        Assert.Contains("Node worker · UID uid", shell.Notice);
    }

    [Fact]
    public void ManifestSaveDismissesConfirmationOnNamespaceChange()
    {
        using var session = new Session();
        using var ui = MountManifest(session, out var io, out var dialog);
        dialog.Draft.Insert(0, "# edited\n");
        ui.Click("manifest-save");
        ui.Expect("manifest-confirm").IsEnabled();
        ui.Find<Shell>().ScopeName = "other";
        ui.RunUntilIdle();
        ui.Expect("manifest-confirm").IsAbsent();
        ui.Expect("manifest-save").IsDisabled();
        Assert.Equal(0, io.Saves);
    }

    [Fact]
    public async Task ManifestAvailabilityAndSelectionFences()
    {
        var profile = Profile.ForTarget(new KubeconfigTarget(), Path.Combine(dir.FullName, "fixture"), "east");
        using var session = new Session();
        var io = new ManifestFixture(session.Activate(profile, "fixture", "east", "pin", false));
        var browser = new ClusterBrowser(io, new(ReadYaml: true, UpdateYaml: true), null, TimeProvider.System);
        var noGrant = new ClusterBrowser(io, new(Scale: true, Forward: true), null, TimeProvider.System);
        // Independent of navigation shortcuts and projections. Match worker manifestKinds exactly.
        HashSet<(string Group, string Version, string Resource, string Kind)> expected =
        [
            ("", "v1", "pods", "Pod"),
            ("", "v1", "services", "Service"),
            ("", "v1", "persistentvolumeclaims", "PersistentVolumeClaim"),
            ("apps", "v1", "deployments", "Deployment"),
            ("apps", "v1", "replicasets", "ReplicaSet"),
            ("apps", "v1", "statefulsets", "StatefulSet"),
            ("apps", "v1", "daemonsets", "DaemonSet"),
            ("batch", "v1", "jobs", "Job"),
            ("batch", "v1", "cronjobs", "CronJob"),
            ("networking.k8s.io", "v1", "ingresses", "Ingress"),
            ("autoscaling", "v2", "horizontalpodautoscalers", "HorizontalPodAutoscaler"),
            ("", "v1", "events", "Event"),
            ("events.k8s.io", "v1", "events", "Event"),
            ("discovery.k8s.io", "v1", "endpointslices", "EndpointSlice")
        ];
        ResourceType Discovered(string group, string version, string name, string kind) =>
            ResourceType.Discovered(io.Lease.Generation, group, version,
                new() { Name = name, Kind = kind, Namespaced = true, Verbs = { "get", "update" } });
        ResourceType[] discovered =
        [
            Discovered("events.k8s.io", "v1", "events", "Event"),
            Discovered("", "v1", "secrets", "Secret"),
            Discovered("", "v1", "configmaps", "ConfigMap"),
            Discovered("networking.k8s.io", "v1", "networkpolicies", "NetworkPolicy"),
            Discovered("metrics.k8s.io", "v1beta1", "pods", "PodMetrics"),
            Discovered("forehold.test", "v1", "widgets", "Widget"),
            Discovered("forehold.test", "v1", "deployments", "Deployment"),
            Discovered("apps", "v1beta1", "deployments", "Deployment"),
            Discovered("apps", "v1", "deployments", "Other"),
            Discovered("apps", "v1", "deployments/scale", "Scale")
        ];
        foreach (var type in ResourceType.BuiltIns.Concat(discovered))
        {
            var view = browser.Select(type, type.Namespaced ? "demo" : "");
            var item = (await view.RowsAsync()).Value!.Items.Single();
            Assert.False(noGrant.OffersManifest(item));
            var key = (type.Group, type.Version, type.Resource, type.Kind);
            bool allowed = expected.Remove(key);
            Assert.True(browser.OffersManifest(item) == allowed, $"Unexpected YAML availability for {key}");
            Assert.Equal(allowed, browser.CanOpenManifest(item));
            if (!allowed)
            {
                Assert.Throws<InvalidOperationException>(() => { _ = browser.OpenManifestAsync(item); });
                continue;
            }
            var editable = new ManifestDocument(new(), "", true, (_, _) => throw new InvalidOperationException());
            Assert.Equal(type.Kind is not ("Event" or "EndpointSlice"), browser.CanEditManifest(item, editable));
            Assert.False(noGrant.CanEditManifest(item, editable));
        }
        Assert.Empty(expected);
        var wrongScope = browser.Select(ResourceType.Deployments, "other");
        Assert.False(browser.CanOpenManifest((await wrongScope.RowsAsync()).Value!.Items.Single()));
        Assert.Equal(0, io.Reads);
        var deployments = browser.Select(ResourceType.Deployments, ResourceView.All);
        var first = (await deployments.RowsAsync()).Value!.Items.Single();
        var doc = (await browser.OpenManifestAsync(first)).Document!;
        deployments.ClearDetail();
        Assert.Throws<InvalidOperationException>(() => { _ = browser.SubmitManifestAsync(first, doc, doc.Yaml, true); });
        await deployments.RowsAsync(refresh: true);
        Assert.False(browser.CanOpenManifest(first));
        var exact = browser.Select(ResourceType.Deployments, "demo");
        var selected = (await exact.LookupAsync("web")).Value!;
        Assert.True(browser.CanOpenManifest(selected));
        var active = (await browser.OpenManifestAsync(selected)).Document!;
        browser.ClearSelection();
        Assert.Throws<InvalidOperationException>(() => { _ = browser.SubmitManifestAsync(selected, active, active.Yaml, true); });
        Assert.Equal(0, io.Saves);
    }

    [Fact]
    public async Task ManifestSubmittedWithoutReplacementAfterLeaseExpiry()
    {
        var profile = Profile.ForTarget(new KubeconfigTarget(), Path.Combine(dir.FullName, "fixture"), "east");
        using var session = new Session();
        var io = new ManifestFixture(session.Activate(profile, "fixture", "east", "pin", false));
        io.OnSave = () => session.Invalidate(io.Lease);
        var browser = new ClusterBrowser(io, new(ReadYaml: true, UpdateYaml: true), null, TimeProvider.System);
        var view = browser.Select(ResourceType.Deployments, "demo");
        var item = (await view.RowsAsync()).Value!.Items.Single();
        var doc = (await browser.OpenManifestAsync(item)).Document!;
        var result = await browser.SubmitManifestAsync(item, doc, doc.Yaml, true);
        Assert.Equal(State.Submitted, result.State);
        Assert.Null(result.Document);
        Assert.False(browser.CanOpenManifest(item));
        Assert.Equal(1, io.Saves);
    }

    [Fact]
    public void LiveMetadataUpdatesOpenManifestWithoutChangingItsDraft()
    {
        using var session = new Session();
        using var ui = MountManifest(session, out var io, out var dialog);
        var shell = ui.Find<Shell>();
        var draft = dialog.Draft;
        var p = io.Lease.Profile;
        shell.Target = new(p.Id, p.LocalPath, p.Context, p.Target, "renamed");
        ui.RunUntilIdle();
        Assert.NotEmpty(ui.FindAllContainingText($"renamed · Deployment"));
        Assert.Same(io.Lease, shell.Browser!.Lease);
        Assert.Same(draft, dialog.Draft);
        Assert.Equal(1, io.Reads);
    }

    [Fact]
    public void ManifestDiffButtonsFollowChangesWithoutModifyingDraft()
    {
        using var session = new Session();
        using var ui = MountManifest(session, out var io, out var dialog);
        ui.Click("manifest-diff");
        ui.Expect("diff-previous").IsDisabled();
        ui.Expect("diff-next").IsDisabled();
        ui.Click("manifest-edit");
        var text = ManifestFixture.Original.Replace("metadata:", "# metadata\nmetadata:")
            .Replace("replicas: 1", "replicas: 2");
        dialog.Draft.Text = text;
        ui.Click("manifest-diff");
        var diff = ui.Find<DiffEditorNode>();
        Assert.Equal(2, diff.Hunks.Length);
        ui.Click("diff-next");
        var first = diff.Selection;
        ui.Expect("manifest-comparison").IsFocused();
        ui.Click("diff-next");
        Assert.NotEqual(first, diff.Selection);
        ui.Click("diff-previous");
        Assert.Equal(first, diff.Selection);
        ui.Click("manifest-edit");
        Assert.Equal(text, dialog.Draft.Text);
        Assert.Equal((1, 0, 0), (io.Reads, io.DryRuns, io.Saves));
    }

    [Fact]
    public void ManifestDiagnosticsDiffPreviewAndSave()
    {
        using var session = new Session();
        using var ui = MountManifest(session, out var io, out var dialog);
        Shot(ui, "manifest-editor");
        dialog.Draft.Text = "invalid: [";
        ui.Click("manifest-check");
        Wait(ui, () => !dialog.Busy);
        Assert.Equal(1, dialog.Draft.Diagnostics.Length);
        foreach (string bad in new[] { "uid: other", "uid: uid\n  name: web", "uid: &alias uid" })
        {
            dialog.Draft.Text = ManifestFixture.Original.Replace("uid: uid", bad);
            ui.Click("manifest-save");
            ui.Click("manifest-confirm");
            Wait(ui, () => !dialog.Busy);
            Assert.Equal(1, dialog.Draft.Diagnostics.Length);
            Assert.Equal(0, io.Saves);
            Assert.Empty(ui.Host.OpenPopupHosts);
            ui.RunAnimations();
            Assert.Empty(ui.Window.Popups);
        }
        dialog.Draft.Text = new string('x', LocalYaml.MaxChars + 1);
        ui.Click("manifest-diff");
        Assert.Equal(UiText.Words.DiffLimit, dialog.Error);
        dialog.Draft.Text = ManifestFixture.Original.Replace("replicas: 1", "replicas: 2");
        Assert.True(dialog.Draft.Diagnostics.IsEmpty);
        ui.Click("manifest-diff");
        Assert.Equal(1, ui.Find<DiffEditorNode>().Hunks.Length);
        ui.Click("manifest-edit");
        var local = Path.Combine(dir.FullName, "local.yml");
        File.WriteAllText(local, "sample: value\n");
        ui.Click("manifest-local");
        ui.AnswerFilePicker(local);
        Wait(ui, () => !dialog.Busy);
        Assert.Empty(dialog.Error);
        Assert.False(ui.Find<DiffEditorNode>().Hunks.IsEmpty);
        ui.FindByText(Expected("Local file → Current edits", "本地文件 → 当前修改"));
        var draft = dialog.Draft.Text;
        ui.Expect("manifest-dry-run").IsEnabled().HasText(Expected("Dry Run", "预演"));
        ui.Expect("manifest-save").IsEnabled().HasText(Expected("Save", "保存"));
        ui.Click("manifest-dry-run");
        Wait(ui, () => !dialog.Busy);
        Assert.Empty(dialog.Error);
        Assert.Equal(1, io.DryRuns);
        Assert.Equal(0, io.Saves);
        Assert.True(dialog.Dirty);
        Assert.Equal(draft, dialog.Draft.Text);
        Assert.Empty(ui.Window.Popups);
        ui.Expect("manifest-status").HasText(Expected("Dry Run passed. Nothing was saved.", "预演通过，未保存。"));
        ui.FindByText(Expected("Current edits → Server preview", "当前修改 → 服务器预览"));
        Assert.Equal(1, ui.Find<DiffEditorNode>().Hunks.Length);
        ui.Window.Resize(new Fuju.Size(800, 560), 1);
        ui.RunUntilIdle();
        Shot(ui, "manifest-preview");
        ui.Click("manifest-save");
        Assert.Equal(0, io.Saves);
        CheckCallout(ui, "manifest-save", "manifest-confirm");
        ShotCallout(ui, "manifest-confirm");
        ui.DoubleClick(ui.FindByTestId("manifest-confirm"));
        Wait(ui, () => !dialog.Busy);
        Assert.Equal(1, io.DryRuns);
        Assert.Equal(1, io.Saves);
        Assert.False(dialog.Dirty);
        Assert.EndsWith("# accepted\n", dialog.Draft.Text);
        Assert.False(ui.Find<Shell>().Snapshot!.IsCurrent);
        ui.Click("manifest-close");
        Assert.False(ui.Find<Shell>().Saving);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ManifestSaveDismissalAndStaleReview(bool invalidate)
    {
        using var session = new Session();
        using var ui = MountManifest(session, out var io, out var dialog);
        dialog.Draft.Insert(0, "# keep\n");
        var edited = dialog.Draft.Text;
        ui.Click("manifest-diff");
        var diff = ui.Find<DiffEditorNode>();
        foreach (bool outside in new[] { false, true })
        {
            ui.Expect("manifest-save").HasText(Expected("Save", "保存"));
            ui.PressShortcut('s');
            ui.PressShortcut('s');
            ui.Press(Fuju.Key.Enter);
            ui.Press(Fuju.Key.Enter);
            ui.Expect("manifest-confirm-question").IsFocused();
            if (outside) ui.Window.Click(UITest.CenterOf(diff));
            else ui.Press(Fuju.Key.Escape);
            ui.Expect("manifest-confirm").IsAbsent();
            Assert.Same(diff, ui.Find<DiffEditorNode>());
            Assert.Equal(edited, dialog.Draft.Text);
        }
        ui.Click("manifest-save");
        ui.Expect("manifest-confirm").IsEnabled();
        if (invalidate)
        {
            session.Invalidate(io.Lease);
            Wait(ui, () => dialog.Blocked);
            Assert.NotEmpty(dialog.Error);
            ui.Expect("manifest-save").IsDisabled();
        }
        else dialog.Draft.Insert(0, "# revised\n");
        ui.RunUntilIdle();
        ui.Expect("manifest-confirm").IsAbsent();
        Assert.EndsWith(edited, dialog.Draft.Text);
        Assert.True(dialog.Dirty);
        Assert.Equal(0, io.Saves);
        Assert.Equal(0, io.DryRuns);
    }

    [Theory]
    [InlineData(State.Conflict)]
    [InlineData(State.Interrupted)]
    [InlineData(State.Uncertain)]
    public void ManifestDirectSaveRetainsDraftWithoutReplay(State state)
    {
        using var session = new Session();
        using var ui = MountManifest(session, out var io, out var dialog);
        io.Result = state;
        dialog.Draft.Insert(0, "# recovery\n");
        ui.PressShortcut('s');
        ui.Click("manifest-confirm");
        Wait(ui, () => !dialog.Busy);
        Assert.True(dialog.Blocked);
        Assert.True(dialog.Dirty);
        Assert.DoesNotContain("private", dialog.Error);
        ui.PressShortcut('s');
        Assert.Equal(0, io.DryRuns);
        Assert.Equal(1, io.Saves);
        ui.Click("manifest-export");
        ui.AnswerFilePicker(dir.FullName);
        Wait(ui, () => !dialog.Busy);
        Assert.Equal(dialog.Draft.Text, File.ReadAllText(Assert.Single(Directory.GetFiles(dir.FullName, "*.yaml"))));
        ui.Click("manifest-close");
        ui.Click("manifest-discard");
        Assert.False(ui.Find<Shell>().Saving);
    }

    [Fact]
    public void ManifestDryRunRequiresMatchingIdentityAndCurrentApproval()
    {
        using var session = new Session();
        using var ui = MountManifest(session, out var io, out var dialog);
        dialog.Draft.Text = ManifestFixture.Original.Replace("uid: uid", "uid: other");
        ui.Click("manifest-dry-run");
        Wait(ui, () => !dialog.Busy);
        Assert.Equal(1, dialog.Draft.Diagnostics.Length);
        Assert.Equal(0, io.DryRuns);

        dialog.Draft.Text = ManifestFixture.Original;
        session.Invalidate(io.Lease);
        Wait(ui, () => dialog.Blocked);
        ui.Expect("manifest-dry-run").IsDisabled();
        Assert.Equal(0, io.DryRuns);
        Assert.Equal(0, io.Saves);
    }

    [Fact]
    public void ManifestReadOnlyAndLeaseLoss()
    {
        using var session = new Session();
        using var ui = MountManifest(session, out var io, out var dialog, false);
        ui.Expect("manifest-save").IsDisabled();
        ui.Expect("manifest-dry-run").IsDisabled();
        ui.PressShortcut('s');
        Assert.Equal(0, io.Saves);
        session.Invalidate(io.Lease);
        Wait(ui, () => dialog.Blocked);
        ui.Click("manifest-close");
    }

    [Fact]
    public void ManifestLateCompletionDoesNotReplaceDraft()
    {
        using var session = new Session();
        using var ui = MountManifest(session, out var io, out var dialog);
        io.Delay = new(TaskCreationOptions.RunContinuationsAsynchronously);
        dialog.Draft.Insert(0, "# first\n");
        ui.Click("manifest-save");
        ui.Click("manifest-confirm");
        Wait(ui, () => io.Saves == 1);
        dialog.Draft.Insert(0, "# newer\n");
        io.Delay.SetResult();
        Wait(ui, () => !dialog.Busy);
        Assert.StartsWith("# newer", dialog.Draft.Text);
        Assert.True(dialog.Dirty);
        Assert.True(dialog.Blocked);
    }

    [Fact]
    public void DisposableManifestDesktop()
    {
        if (Environment.GetEnvironmentVariable("FOREHOLD_MANIFEST_ENVTEST") != "1") return;
        var profile = Profile.ForTarget(new KubeconfigTarget(), Environment.GetEnvironmentVariable("FOREHOLD_KUBECONFIG")!,
            Environment.GetEnvironmentVariable("FOREHOLD_ADMIN_CONTEXT")!);
        Files.Change(null, profile);
        using var ui = Mount(out var s);
        Wait(ui, () => !s.Connecting);
        ui.Click("nav-Deployment");
        Wait(ui, () => !s.Loading && !s.Filtering);
        ui.Click(ui.FindByText("managed"));
        ui.Click("k-yaml");
        Assert.True(s.Browser!.Direct);
        var dialog = ui.Find<Shell.ManifestDialog>();
        Wait(ui, () => !dialog.Busy);
        Assert.Empty(dialog.Error);
        dialog.Draft.Text = dialog.Draft.Text.Replace("example.invalid/web:v1", "example.invalid/web:v3");
        Assert.True(dialog.Dirty);
        ui.Click("manifest-save");
        ui.Click("manifest-confirm");
        Wait(ui, () => !dialog.Busy);
        Assert.Empty(dialog.Error);
        Assert.False(dialog.Dirty);
        Assert.False(s.Snapshot!.IsCurrent);
        Assert.DoesNotContain(s.Activities, t => t.Target.Contains("example.invalid"));
    }
}
