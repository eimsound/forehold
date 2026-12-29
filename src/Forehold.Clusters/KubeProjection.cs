using System.Globalization;
using System.Text.Json.Nodes;

namespace Forehold.Clusters;

internal static class KubeProjection
{
    internal static bool Dedicated(Request q) => (q.Group, q.Resource) is
        ("", "pods" or "services" or "configmaps" or "secrets" or "nodes" or "namespaces" or "persistentvolumes" or "persistentvolumeclaims" or "events")
        or ("apps", "deployments" or "statefulsets" or "daemonsets" or "replicasets")
        or ("batch", "jobs" or "cronjobs") or ("networking.k8s.io", "ingresses" or "networkpolicies") or ("discovery.k8s.io", "endpointslices")
        or ("storage.k8s.io", "storageclasses") or ("autoscaling", "horizontalpodautoscalers") or ("events.k8s.io", "events")
        or ("metrics.k8s.io", _);

    internal static Reference Ref(JsonNode? node) => new()
    {
        Name = node.S("name"), Namespace = node.S("namespace"), Uid = node.S("uid"),
        Controller = node.Yes("controller"), Kind = node.S("kind")
    };

    internal static Row Project(JsonNode obj, Request q)
    {
        var m = obj["metadata"];
        Row r = new() { Name = m.S("name"), Namespace = m.S("namespace"), Uid = m.S("uid"),
            Revision = m.S("resourceVersion"), Created = m.S("creationTimestamp") };
        foreach (var owner in m.Items("ownerReferences")) r.Owners.Add(Ref(owner));
        if (m?["labels"] is JsonObject labels) foreach (var pair in labels) r.Labels[pair.Key] = pair.Value?.ToString() ?? "";
        if (q.Group == "" && q.Resource == "secrets" && q.Operation is not (Operation.Lookup or Operation.Detail)) return r;
        r.RawJson = obj.ToJsonString();
        if (!Dedicated(q)) return r;
        if (q.Group == "metrics.k8s.io")
        {
            if (obj["usage"] != null) r.Samples.Add(Sample(obj, obj));
            foreach (var item in obj.Items("containers")) r.Samples.Add(Sample(obj, item!));
            return r;
        }
        var spec = obj["spec"];
        var status = obj["status"];
        r.Phase = status.S("phase");
        r.Reason = status.S("reason");
        if (m.Number("generation") is long gen) r.Generation = gen;
        if (status.Number("observedGeneration") is long observed) r.ObservedGeneration = observed;
        if ((spec.Number("replicas") ?? status.Number("desiredNumberScheduled")) is long desired) r.Desired = desired;
        if ((status.Number("readyReplicas") ?? status.Number("numberReady")) is long ready) r.Ready = ready;
        if ((status.Number("availableReplicas") ?? status.Number("numberAvailable")) is long available) r.Available = available;
        if ((status.Number("updatedReplicas") ?? status.Number("updatedNumberScheduled")) is long updated) r.Updated = updated;
        foreach (var c in status.Items("conditions")) r.Conditions.Add(new Condition { Type = c.S("type"), Status = c.S("status"), Reason = c.S("reason") });
        if ((q.Resource == "services" ? spec?["selector"] : spec?["selector"]?["matchLabels"]) is JsonObject selector)
            foreach (var pair in selector) r.Selector[pair.Key] = pair.Value?.ToString() ?? "";
        var pod = q.Resource switch
        {
            "pods" => spec,
            "cronjobs" => spec?["jobTemplate"]?["spec"]?["template"]?["spec"],
            _ => spec?["template"]?["spec"]
        };
        foreach (bool init in new[] { true, false })
        {
            var statuses = status.Items(init ? "initContainerStatuses" : "containerStatuses");
            foreach (var item in pod.Items(init ? "initContainers" : "containers"))
                r.Containers.Add(Container(item!, statuses.FirstOrDefault(x => x.S("name") == item.S("name")), init));
        }
        switch (q.Resource)
        {
            case "pods":
                r.PodIp = status.S("podIP");
                r.Node = spec.S("nodeName");
                break;
            case "events":
                r.Message = obj.S(q.Group == "" ? "message" : "note");
                r.Phase = obj.S("type");
                r.Reason = obj.S("reason");
                r.Involved = Ref(obj["involvedObject"] ?? obj["regarding"]);
                r.Count = obj["series"].Number("count") ?? obj.Number("count") ?? obj.Number("deprecatedCount") ?? 1;
                r.EventLastSeen = (obj["series"]?["lastObservedTime"] ?? obj["lastTimestamp"] ?? obj["deprecatedLastTimestamp"] ?? obj["eventTime"])?.ToString() ?? "";
                break;
            case "deployments": case "replicasets": case "statefulsets": case "daemonsets":
                var w = r.Workload = new() { ManagementPolicy = spec.S("podManagementPolicy"),
                    Strategy = (spec?["strategy"] ?? spec?["updateStrategy"]).S("type"),
                    CurrentRevision = status.S("currentRevision"), UpdateRevision = status.S("updateRevision") };
                if ((status.Number("currentReplicas") ?? status.Number("replicas") ?? status.Number("currentNumberScheduled")) is long current) w.Current = current;
                if ((status.Number("unavailableReplicas") ?? status.Number("numberUnavailable")) is long unavailable) w.Unavailable = unavailable;
                if (status.Number("numberMisscheduled") is long wrong) w.Misscheduled = wrong;
                foreach (var t in spec.Items("volumeClaimTemplates")) w.ClaimTemplates.Add((t?["metadata"]).S("name"));
                break;
            case "jobs":
                var j = r.Job = new() { StartTime = status.S("startTime"), CompletionTime = status.S("completionTime") };
                if (spec.Number("completions") is long completions) j.Completions = completions;
                if (spec.Number("parallelism") is long parallel) j.Parallelism = parallel;
                if (spec.Number("backoffLimit") is long backoff) j.BackoffLimit = backoff;
                if (spec?["suspend"] != null) j.Suspend = spec.Yes("suspend");
                if (status.Number("failed") is long failed) j.Failed = failed;
                if (status.Number("succeeded") is long success) j.Succeeded = success;
                if (status.Number("active") is long active) j.Active = active;
                break;
            case "cronjobs":
                var cron = r.Cron = new() { Schedule = spec.S("schedule"), TimeZone = spec.S("timeZone"),
                    ConcurrencyPolicy = spec.S("concurrencyPolicy"), LastSchedule = status.S("lastScheduleTime"),
                    LastSuccess = status.S("lastSuccessfulTime"), Active = status.Items("active").Count };
                if (spec?["suspend"] != null) cron.Suspend = spec.Yes("suspend");
                if (spec.Number("successfulJobsHistoryLimit") is long good) cron.SuccessfulHistoryLimit = good;
                if (spec.Number("failedJobsHistoryLimit") is long bad) cron.FailedHistoryLimit = bad;
                break;
            case "nodes":
                var info = status?["nodeInfo"];
                var alloc = status?["allocatable"];
                r.NodeInfo = new() { InternalIp = status.Items("addresses").FirstOrDefault(x => x.S("type") == "InternalIP").S("address"),
                    Kubelet = info.S("kubeletVersion"), Runtime = info.S("containerRuntimeVersion"), Architecture = info.S("architecture"),
                    Os = info.S("osImage"), AllocatableCpu = alloc.S("cpu"), AllocatableMemory = alloc.S("memory"),
                    AllocatablePods = alloc.S("pods"), Unschedulable = spec.Yes("unschedulable") };
                break;
            case "networkpolicies":
                var policy = r.Network = new() { IngressRules = spec.Items("ingress").Count, EgressRules = spec.Items("egress").Count,
                    SelectorTerms = (spec?["podSelector"]).Items("matchExpressions").Count };
                foreach (var type in spec.Items("policyTypes")) policy.PolicyTypes.Add(type!.ToString());
                if (spec?["podSelector"]?["matchLabels"] is JsonObject matches)
                {
                    foreach (var pair in matches) r.Selector[pair.Key] = pair.Value?.ToString() ?? "";
                    policy.SelectorTerms += matches.Count;
                }
                break;
            case "services": case "endpointslices": case "ingresses":
                Network(r, obj, spec, status, q.Resource);
                break;
            case "persistentvolumes": case "persistentvolumeclaims": case "storageclasses":
                var storage = r.Storage = new() { StorageClass = spec.S("storageClassName"), Volume = spec.S("volumeName"),
                    Requested = (spec?["resources"]?["requests"]).S("storage"), Capacity = (status?["capacity"] ?? spec?["capacity"]).S("storage"),
                    VolumeMode = spec.S("volumeMode"), Provisioner = obj.S("provisioner"), BindingMode = obj.S("volumeBindingMode"),
                    ReclaimPolicy = q.Resource == "storageclasses" ? obj.S("reclaimPolicy") : spec.S("persistentVolumeReclaimPolicy") };
                if (spec?["claimRef"] != null) storage.Claim = Ref(spec["claimRef"]);
                if (obj["allowVolumeExpansion"] != null) storage.AllowExpansion = obj.Yes("allowVolumeExpansion");
                foreach (var mode in spec.Items("accessModes")) storage.AccessModes.Add(mode!.ToString());
                break;
            case "horizontalpodautoscalers":
                var h = r.Autoscaler = new() { Target = Ref(spec?["scaleTargetRef"]), LastScale = status.S("lastScaleTime") };
                if (spec.Number("minReplicas") is long min) h.Minimum = min;
                if (spec.Number("maxReplicas") is long max) h.Maximum = max;
                if (status.Number("currentReplicas") is long count) h.Current = count;
                if (status.Number("desiredReplicas") is long target) r.Desired = target;
                if ((Cpu(spec, "metrics", "target") ?? spec.Number("targetCPUUtilizationPercentage")) is long goal) h.TargetCpuPercent = goal;
                if ((Cpu(status, "currentMetrics", "current") ?? status.Number("currentCPUUtilizationPercentage")) is long cpu) h.CurrentCpuPercent = cpu;
                break;
        }
        return r;
    }

    static long? Cpu(JsonNode? node, string key, string field) =>
        (node.Items(key).FirstOrDefault(x => (x?["resource"]).S("name") == "cpu")?["resource"]?[field]).Number("averageUtilization");

    static Container Container(JsonNode spec, JsonNode? status, bool init)
    {
        var last = status?["lastState"]?["terminated"];
        var state = status?["state"];
        Container c = new() { Init = init, Name = spec.S("name"), Image = spec.S("image"),
            RuntimeId = status.S("containerID"), ImageId = status.S("imageID"), LastRuntimeId = last.S("containerID"),
            LastReason = last.S("reason"), Reason = (state?["waiting"] ?? state?["terminated"]).S("reason"),
            EnvironmentKnown = spec.Items("envFrom").Count == 0, MountsKnown = true, PortsKnown = true };
        if (last.Number("exitCode") is long exit) c.LastExitCode = exit;
        if (status.Number("restartCount") is long restarts) c.Restarts = restarts;
        if (status?["ready"] != null) c.Ready = status.Yes("ready");
        foreach (var env in spec.Items("env"))
        {
            c.Environment.Add(env.S("name"));
            c.EnvironmentValues[env.S("name")] = env?["valueFrom"]?.ToJsonString() ?? env.S("value");
        }
        foreach (var mount in spec.Items("volumeMounts"))
            c.Mounts.Add(new VolumeMount { Name = mount.S("name"), Target = mount.S("mountPath"), ReadOnly = mount.Yes("readOnly") });
        foreach (var port in spec.Items("ports"))
            if (port.Number("hostPort") is > 0 and long published)
                c.HostPorts.Add(new HostPort { Address = port.S("hostIP"), Published = published, Target = port.Number("containerPort") ?? 0,
                    Protocol = port.S("protocol") == "" ? "tcp" : port.S("protocol").ToLowerInvariant() });
        return c;
    }

    static void Network(Row r, JsonNode obj, JsonNode? spec, JsonNode? status, string type)
    {
        r.ServiceType = spec.S("type");
        var net = r.Network = new() { ClusterIp = spec.S("clusterIP"), ExternalName = spec.S("externalName"),
            Affinity = spec.S("sessionAffinity"), AddressType = obj.S("addressType"), IngressClass = spec.S("ingressClassName") };
        foreach (var p in (spec ?? obj).Items("ports"))
        {
            NetworkPort port = new() { Name = p.S("name"), Protocol = p.S("protocol"), Target = p.S("targetPort") };
            if (p.Number("port") is long number) { port.Port = number; r.Ports.Add(number); }
            if (p.Number("nodePort") is long node) port.NodePort = node;
            net.Ports.Add(port);
        }
        net.PortCount = net.Ports.Count;
        if (type == "endpointslices")
        {
            r.Service = r.Labels.GetValueOrDefault("kubernetes.io/service-name", "");
            net.Endpoints = obj.Items("endpoints").Count;
            net.ReadinessKnown = true;
            foreach (var endpoint in obj.Items("endpoints"))
            {
                if (endpoint?["conditions"]?["ready"] == null) net.ReadinessKnown = false;
                else if (endpoint["conditions"].Yes("ready")) r.ReadyEndpoints++;
                if (endpoint?["targetRef"] != null) r.Targets.Add(Ref(endpoint["targetRef"]));
                foreach (var addr in endpoint.Items("addresses")) net.Addresses.Add(addr!.ToString());
            }
        }
        if (type is "services" or "ingresses")
            foreach (var addr in (status?["loadBalancer"]).Items("ingress"))
                net.Addresses.Add((addr?["ip"] ?? addr?["hostname"])?.ToString() ?? "");
        if (type != "ingresses") return;
        net.IngressRules = spec.Items("rules").Count;
        net.TlsCount = spec.Items("tls").Count;
        if (spec?["defaultBackend"]?["service"] is { } service)
            net.Routes.Add(new IngressRoute { Service = service.S("name"),
                Port = (service["port"]?["number"] ?? service["port"]?["name"])?.ToString() ?? "" });
        foreach (var rule in spec.Items("rules"))
        foreach (var path in (rule?["http"]).Items("paths"))
        {
            var backend = path?["backend"]?["service"];
            net.Routes.Add(new IngressRoute { Host = rule.S("host"), PathType = path.S("pathType"), Service = backend.S("name"),
                Port = (backend?["port"]?["number"] ?? backend?["port"]?["name"])?.ToString() ?? "" });
        }
    }

    static Sample Sample(JsonNode obj, JsonNode source)
    {
        Sample sample = new() { Container = source.S("name"), Window = obj.S("window"), Timestamp = obj.S("timestamp") };
        if (Quantity(source["usage"].S("cpu"), 1_000_000_000) is long cpu) sample.CpuNanos = cpu;
        if (Quantity(source["usage"].S("memory"), 1) is long memory) sample.MemoryBytes = memory;
        return sample;
    }

    internal static long? Quantity(string value, decimal scale)
    {
        if (value == "") return null;
        int n = value.Length;
        while (n > 0 && char.IsAsciiLetter(value[n - 1])) n--;
        decimal factor = value[n..] switch
        {
            "n" => .000000001m, "u" => .000001m, "m" => .001m, "" => 1, "k" or "K" => 1000,
            "M" => 1e6m, "G" => 1e9m, "T" => 1e12m, "P" => 1e15m, "E" => 1e18m,
            "Ki" => 1L << 10, "Mi" => 1L << 20, "Gi" => 1L << 30, "Ti" => 1L << 40,
            "Pi" => 1L << 50, "Ei" => 1L << 60, _ => throw new InvalidDataException("Unknown quantity unit")
        };
        return checked((long)decimal.Ceiling(decimal.Parse(value[..n], NumberStyles.Float, CultureInfo.InvariantCulture) * factor * scale));
    }
}
