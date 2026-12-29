using Forehold.Clusters;

namespace Forehold.Desktop.Cluster;

internal interface IManifestIO
{
    Task<ManifestResult> ReadManifestAsync(ManifestTarget target);
}

// Keep the Application baseline (or its opaque Web handle) inside the adapter.
// Avoid record-generated ToString on all objects containing confidential data.
public sealed class ManifestDocument(ManifestTarget target, string yaml, bool editable,
    Func<string, bool, Task<ManifestResult>> submit, Action? release = null)
{
    internal void Release() => release?.Invoke();
    public ManifestTarget Target => target.Clone();
    public string Yaml => yaml;
    public bool Editable => editable;
    internal Task<ManifestResult> SubmitAsync(string draft, bool save) => submit(draft, save);
}

public sealed class ManifestResult(State state, ManifestDocument? document = null, string? preview = null)
{
    public State State => state;
    public ManifestDocument? Document => document;
    public string? Preview => preview;
}

public sealed partial class ResourceView
{
    internal bool FreshManifestRow(ResourceItem item)
    {
        lock (browser.Gate)
        {
            if (!IsCurrent || Type != item.Type || Namespace != All && Namespace != item.Namespace) return false;
            if (detail?.Latest is { Value: var selected } d && selected == item) return !d.IsStale;
            return page.Latest is { IsStale: false, Value: { } rows } && rows.Contains(item);
        }
    }
}

public sealed partial class ClusterBrowser
{
    internal bool OffersManifest(ResourceItem row) => (Direct || Grants.ReadYaml) && SupportsManifest(row);

    internal bool SupportsManifest(ResourceItem row) =>
        io is IManifestIO && (Direct || row.Type.Namespaced &&
        (row.Type.Generation == null || row.Type.Verbs.Contains("get")) &&
        (ResourceType.BuiltIns.Any(t => t.Gvr == row.Type.Gvr && t.Kind == row.Type.Kind &&
            t.Resource is "pods" or "services" or "persistentvolumeclaims" or "deployments" or "replicasets"
                or "statefulsets" or "daemonsets" or "jobs" or "cronjobs" or "ingresses" or "horizontalpodautoscalers"
                or "events" or "endpointslices" && t.Projection != Projection.Metrics)
         || row.Type.Gvr == ("events.k8s.io", "v1", "events") && row.Type.Kind == "Event"));

    public bool CanOpenManifest(ResourceItem row) =>
        OffersManifest(row) && (row.Type.Namespaced ? ValidNamespace(row.Namespace) : row.Namespace == "") && !string.IsNullOrWhiteSpace(row.Name) &&
        !string.IsNullOrWhiteSpace(row.Revision) && !string.IsNullOrWhiteSpace(row.Uid) &&
        active?.FreshManifestRow(row) == true;

    public bool CanEditManifest(ResourceItem row, ManifestDocument doc) =>
        doc.Editable && (Direct || Grants.ReadYaml && Grants.UpdateYaml && !Lease.ReadOnly &&
        row.Type.Kind is not ("Event" or "EndpointSlice") &&
        (row.Type.Generation == null || row.Type.Verbs.Contains("update")));

    public Task<ManifestResult> OpenManifestAsync(ResourceItem row)
    {
        lock (Gate)
        {
            Check();
            if (!CanOpenManifest(row)) throw new InvalidOperationException();
            var target = TargetFor(row);
            return ManifestCommand(row, null, false, () => ((IManifestIO)io).ReadManifestAsync(target));
        }
    }

    OpenYaml? EditableManifest(ResourceItem row, ManifestDocument doc) =>
        CanEditManifest(row, doc) && active?.PendingAction is OpenYaml open &&
        open.Row == row && open.Document == doc ? open : null;

    public bool CanSubmitManifest(ResourceItem row, ManifestDocument doc)
    {
        lock (Gate) return !RequiresApproval && EditableManifest(row, doc) != null;
    }

    public Task<ManifestResult> SubmitManifestAsync(ResourceItem row, ManifestDocument doc, string draft, bool save)
    {
        lock (Gate)
        {
            Check();
            if (EditableManifest(row, doc) is not { } open) throw new InvalidOperationException();
            return ManifestCommand(row, open, save, () => doc.SubmitAsync(draft, save));
        }
    }

    sealed class OpenYaml(ResourceItem row, ManifestDocument document)
    {
        internal ResourceItem Row => row;
        internal ManifestDocument Document => document;
    }

    public void CloseManifest(ManifestDocument? document)
    {
        lock (Gate)
            if (active?.PendingAction is OpenYaml open && open.Document == document)
                active.PendingAction = null;
        document?.Release();
    }

    // Reserve the wire once. A document outlives the list's freshness timer, but never
    // selection changes. Every dispatch still requires a conditional server check.
    Task<ManifestResult> ManifestCommand(ResourceItem row, OpenYaml? open, bool save, Func<Task<ManifestResult>> send)
    {
        var view = active!;
        AcquireCommand();
        var ticket = view.PendingAction = new object();
        return Task.Run(async () =>
        {
            try
            {
                lock (Gate)
                {
                    Check();
                    if (view.PendingAction != ticket || open == null && !CanOpenManifest(row))
                        return new ManifestResult(State.Expired);
                }
                ManifestResult result;
                try { result = await send().ConfigureAwait(false); }
                catch
                {
                    result = new(save ? State.Uncertain : open == null ? State.Unavailable : State.Expired);
                }
                lock (Gate)
                {
                    var state = result.State;
                    if (state == State.Unauthorized) unauthorized = true;
                    bool ended = state is State.Changed or State.Conflict or State.Missing or State.Expired
                        or State.Unauthorized or State.Uncertain or State.Submitted;
                    bool current = view.IsCurrent && view.PendingAction == ticket;
                    if (ended) view.Invalidate();
                    if (!current) return new ManifestResult(save || state == State.Unauthorized ? state : State.Expired);
                    view.PendingAction = result.Document is { } next ? new OpenYaml(row, next) : ended ? null : open;
                    return result;
                }
            }
            finally { wire.Release(); }
        });
    }
}
