using Forehold.Clusters;
using Scope = Forehold.Clusters.Scope;

namespace Forehold.Desktop.Cluster;

public sealed partial class ClusterBrowser
{
    internal static bool IsRelatedScope(string ns) => ValidNamespace(ns);
}

internal enum Relation { Jobs, ReplicaSets, Pods, Services, Slices, Events }

internal sealed record RelatedRow(ObjectIdentity Id, string Via, string Phase, string Reason,
    long? Ready, long? Desired, long? Count, bool Issue, string OwnerUid);

// A single Summary owns these slots. Retain compact matches only, never whole secondary pages.
internal sealed class RelatedReads(ClusterBrowser browser, ResourceView view, ResourceItem source,
    Observation<ResourcePage>? page, Observation<ResourceItem>? detail)
{
    readonly Dictionary<Relation, ReadSlot<RelatedRow[]>> slots = [];
    readonly bool listed = page?.Value?.Contains(source) == true;
    bool retired;

    internal static ResourceType TypeFor(Relation relation) => relation switch
    {
        Relation.Jobs => ResourceType.BuiltIns.Single(t => t.Resource == "jobs"),
        Relation.Pods => ResourceType.Pods,
        Relation.ReplicaSets => ResourceType.BuiltIns.Single(t => t.Resource == "replicasets"),
        Relation.Services => ResourceType.BuiltIns.Single(t => t.Projection == Projection.Service),
        Relation.Slices => ResourceType.BuiltIns.Single(t => t.Projection == Projection.EndpointSlice),
        Relation.Events => ResourceType.BuiltIns.Single(t => t.Projection == Projection.Event),
        _ => throw new ArgumentOutOfRangeException(nameof(relation))
    };

    internal static bool Supports(ResourceItem item, Relation relation) => relation switch
    {
        Relation.Jobs => item.Type.Gvr == ("batch", "v1", "cronjobs"),
        Relation.ReplicaSets => item.Type.Gvr == ResourceType.Deployments.Gvr,
        Relation.Pods => item.Type.Projection == Projection.Replicas ||
            item.Type is { Group: "apps", Version: "v1", Resource: "statefulsets" or "daemonsets" }
                or { Group: "batch", Version: "v1", Resource: "jobs" }
            || item.Type.Projection == Projection.Service && item.Data.Selector.Count > 0,
        Relation.Services => item.Type.Projection == Projection.Pod && item.Data.Labels.Count > 0,
        Relation.Slices => item.Type.Projection is Projection.Service or Projection.Pod or Projection.Replicas,
        Relation.Events => item.Type.Namespaced && item.Type.Projection is not (Projection.Metrics or Projection.Event),
        _ => false
    };

    internal void Retire()
    {
        lock (browser.Gate) retired = true;
    }

    internal Task<Observation<RelatedRow[]>> ReadAsync(Relation relation, bool refresh = false)
    {
        lock (browser.Gate)
        {
            view.RequireCurrent(source);
            if (!browser.Current(view) || !source.Type.Namespaced || !ClusterBrowser.IsRelatedScope(source.Namespace) ||
                view.Namespace != ResourceView.All && view.Namespace != source.Namespace || !Supports(source, relation))
                throw new InvalidOperationException();

            var parent = relation switch
            {
                Relation.Pods when source.Type.Gvr == ResourceType.Deployments.Gvr => Relation.ReplicaSets,
                Relation.Slices when source.Type.Projection == Projection.Replicas => Relation.Pods,
                _ => (Relation?)null
            };
            var prior = parent.HasValue ? slots.GetValueOrDefault(parent.Value)?.Latest : null;
            bool Valid() => !retired && (detail != null
                    ? detail.Value == source && !detail.IsStale
                    : listed && view.FreshManifestRow(source))
                && (parent == null || prior is { IsStale: false });
            if (!Valid()) throw new InvalidOperationException();
            if (!slots.TryGetValue(relation, out var slot) || slot.Latest?.IsCurrent == false && slot.Pending == null)
                slots[relation] = slot = new();
            var type = TypeFor(relation);
            var request = new Request
            {
                Operation = Operation.List, Group = type.Group, Version = type.Version, Resource = type.Resource,
                Scope = Scope.Namespace, Namespace = source.Namespace
            };
            return browser.Read(slot, refresh, default, () => browser.Query(request,
                reply => Match(type, relation, reply, prior?.Value), related: true), view, Valid);
        }
    }

    RelatedRow[] Match(ResourceType type, Relation relation, Reply reply, RelatedRow[]? parents)
    {
        var names = parents?.Select(p => (p.Id.Name, p.Id.Uid)).ToHashSet();
        var result = new List<RelatedRow>();
        foreach (var row in reply.Rows)
        {
            if (row.Namespace != source.Namespace || row.Name == "" || row.Uid == "") continue;
            string via = "", ownerUid = "";
            switch (relation)
            {
                case Relation.Events:
                    if (row.Involved == null || !References(row.Involved)) continue;
                    via = source.Name;
                    break;
                case Relation.Services:
                    if (!Selects(row, source.Data)) continue;
                    break;
                case Relation.Pods when source.Type.Projection == Projection.Service:
                    if (!Selects(source.Data, row)) continue;
                    break;
                case Relation.Slices when source.Type.Projection == Projection.Service:
                    if (row.Service != source.Name || row.Owners.Any(o => o.Kind == "Service" && !References(o))) continue;
                    via = row.Service;
                    break;
                case Relation.Slices:
                    if (!row.Targets.Any(t => names == null ? References(t) : Matches(t, "Pod"))) continue;
                    via = row.Service;
                    break;
                default:
                    var owner = row.Owners.FirstOrDefault(o => o.Controller &&
                        (names == null ? References(o) : Matches(o, "ReplicaSet")));
                    if (owner == null) continue;
                    via = owner.Name;
                    ownerUid = owner.Uid;
                    break;
            }
            var item = new ResourceItem(type, row, row);
            var issue = item.Phase is "Failed" or "Warning" or "Pending" ||
                item.Ready < item.Desired || item.ReadyEndpoints == 0 ||
                item.Phase != "Succeeded" && (item.ReadyContainers < item.RegularContainers || item.Restarts > 0);
            result.Add(new(new(type.Kind, row.Namespace, row.Name, row.Uid), via, row.Phase,
                item.ContainerReason ?? item.Reason, item.ReadyContainers ?? item.ReadyEndpoints ?? item.Ready,
                type.Projection == Projection.Pod ? item.RegularContainers : item.Desired,
                item.EventCount ?? item.Restarts, issue, ownerUid));
        }
        return [.. result.OrderByDescending(r => r.Issue).ThenBy(r => r.Via, StringComparer.Ordinal)];

        bool Matches(Reference r, string kind) => r.Kind == kind && (r.Namespace == "" || r.Namespace == source.Namespace)
            && names!.Contains((r.Name, r.Uid));
        bool References(Reference r) => r.Kind == source.Type.Kind && r.Uid == source.Uid && r.Name == source.Name
            && (r.Namespace == "" || r.Namespace == source.Namespace);
        static bool Selects(Row service, Row pod) => service.Selector.Count > 0 &&
            service.Selector.All(pair => pod.Labels.TryGetValue(pair.Key, out var value) && pair.Value == value);
    }
}
