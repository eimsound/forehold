using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using static Forehold.Clusters.Fields;

namespace Forehold.Clusters;

public record PortMapping(Choice Target, uint LocalPort = 0);

public sealed partial class ClusterClient
{
    public async Task<IReadOnlyList<Reply>> StartForwardsAsync(IEnumerable<PortMapping> ports,
        string address = "127.0.0.1", CancellationToken ct = default)
    {
        List<Reply> results = [];
        bool complete = false;
        try
        {
            foreach (var port in ports)
            {
                var reply = await StartForwardAsync(port.Target, address, port.LocalPort, ct);
                results.Add(reply);
                if (reply.State != State.Ok) return results;
            }
            complete = true;
            return results;
        }
        finally
        {
            if (!complete)
                foreach (var item in results.Where(r => r.State == State.Ok)) await StopForwardAsync(item.Token);
        }
    }
}

internal sealed class KubeForwards(KubeTransport http, KubeStreams streams, CancellationToken lifetime)
{
    readonly ConcurrentDictionary<string, Forward> active = new();

    internal void PodRemoved(string ns, string name, string uid)
    {
        foreach (var forward in active.Values)
            if (forward.Pod.Namespace == ns && forward.Pod.Name == name && forward.Pod.Uid == uid)
                forward.End(State.Changed, "Pod was deleted or replaced");
    }

    internal async Task<Reply> RunAsync(Request q, CancellationToken ct)
    {
        if (q.Operation == Operation.Resolve) return await ResolveAsync(q.Source ?? throw new InvalidDataException("Missing source"), q.Port, ct);
        if (q.Operation == Operation.StartForward)
        {
            var choice = q.Choice;
            if (choice?.Pod == null || choice.Remote is 0 or > 65535 || q.LocalPort > 65535) return new() { State = State.Invalid };
            var address = IPAddress.Parse(q.Address == "" ? "127.0.0.1" : q.Address);
            using (var probe = await DialAsync(choice, ct))
                await probe.CloseOutputAsync(ct);
            var listener = new TcpListener(address, (int)q.LocalPort);
            listener.Start();
            var id = Guid.NewGuid().ToString("N");
            var port = (uint)((IPEndPoint)listener.LocalEndpoint).Port;
            var forward = new Forward(listener, choice.Pod, lifetime);
            active[id] = forward;
            _ = ListenAsync(forward, choice);
            _ = CheckAsync(forward, choice.Pod);
            return new() { State = State.Ok, Address = address.ToString(), LocalPort = port, Token = id };
        }
        if (!active.TryGetValue(q.Token, out var entry)) return new() { State = State.Missing };
        if (q.Operation == Operation.StopForward) entry.End(State.Stopped);
        if (!entry.Done.Task.IsCompleted) return new() { State = State.Ok };
        var result = await entry.Done.Task;
        active.TryRemove(q.Token, out _);
        return result;
    }

    sealed class Forward
    {
        readonly CancellationTokenSource stop = new();
        internal readonly TaskCompletionSource<Reply> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TcpListener Listener;
        internal CancellationToken Token { get; }
        readonly CancellationTokenRegistration registration;
        int ended;
        internal readonly Reference Pod;
        internal Forward(TcpListener listener, Reference pod, CancellationToken lifetime)
        {
            Token = stop.Token;
            Pod = pod;
            Listener = listener;
            registration = lifetime.Register(() => End(State.Stopped));
        }
        internal void End(State state, string diagnostic = "")
        {
            if (Interlocked.Exchange(ref ended, 1) != 0) return;
            Listener.Stop();
            stop.Cancel();
            registration.Dispose();
            stop.Dispose();
            Done.TrySetResult(new() { State = state, Diagnostic = diagnostic });
        }
    }

    async Task<PortTunnel> DialAsync(Choice choice, CancellationToken ct)
    {
        var pod = choice.Pod;
        string path = KubeStreams.Pod(pod.Namespace, pod.Name);
        await streams.VerifyAsync(path, pod.Uid, ct);
        var socket = await http.SocketAsync(path + "/portforward?ports=" + choice.Remote,
            [PortTunnel.Protocol, "v4.channel.k8s.io"], ct);
        try { await streams.VerifyAsync(path, pod.Uid, ct); }
        catch { socket.Dispose(); throw; }
        return new(socket, choice.Remote);
    }

    async Task ListenAsync(Forward forward, Choice choice)
    {
        try
        {
            while (!forward.Token.IsCancellationRequested)
            {
                TcpClient local;
                try { local = await forward.Listener.AcceptTcpClientAsync(forward.Token); }
                catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ConnectionAborted or SocketError.ConnectionReset)
                {
                    // A client can abort before the accept completes.
                    continue;
                }
                _ = RelayAsync(forward, local, choice);
            }
        }
        catch (Exception ex) { forward.End(State.Interrupted, ex.Message); }
    }

    static bool TargetLost(KubeError error) =>
        error.State is State.Changed or State.Missing or State.Unauthorized or State.Denied;

    async Task RelayAsync(Forward forward, TcpClient local, Choice choice)
    {
        using (local)
        try
        {
            using var tunnel = await DialAsync(choice, forward.Token);
            await tunnel.CopyAsync(local.GetStream(), forward.Token);
        }
        catch (KubeError ex) when (TargetLost(ex)) { forward.End(ex.State, ex.Message); }
        catch (Exception) { /* Each local connection owns only its own tunnel. */ }
    }

    async Task CheckAsync(Forward forward, Reference pod)
    {
        while (!forward.Token.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(1000, forward.Token);
                await streams.VerifyAsync(KubeStreams.Pod(pod.Namespace, pod.Name), pod.Uid, forward.Token);
            }
            catch (KubeError ex) when (TargetLost(ex)) { forward.End(ex.State, ex.Message); }
            catch (Exception) { /* Retry transient verification failures on the next tick. */ }
        }
    }

    static bool Ready(JsonNode pod) => pod["metadata"]?["deletionTimestamp"] == null &&
        pod["status"].Items("conditions").Any(c => c.S("type") == "Ready" && c.Yes("status"));

    async Task<Reply> ResolveAsync(Reference source, uint port, CancellationToken ct)
    {
        if (source == null || source.Uid == "" || port is 0 or > 65535) throw new InvalidDataException("Expected source UID and TCP port");
        var ns = source.Namespace;
        var path = source.Kind switch
        {
            "Pod" => KubeStreams.Pod(ns, source.Name),
            "Service" => Collection("", "v1", "services", ns) + "/" + Segment(source.Name),
            "Deployment" or "ReplicaSet" or "StatefulSet" => Collection("apps", "v1", source.Kind.ToLowerInvariant() + "s", ns) + "/" + Segment(source.Name),
            _ => throw new KubeError(State.Unsupported, "Unsupported forwarding source")
        };
        var obj = await streams.VerifyAsync(path, source.Uid, ct);
        Reply reply = new() { State = State.Ok };
        void Add(JsonNode pod, string remote, Reference? evidence = null)
        {
            if (!Ready(pod)) return;
            if (!uint.TryParse(remote, out var number))
            {
                var match = pod["spec"].Items("containers").SelectMany(c => c.Items("ports"))
                    .FirstOrDefault(p => p.S("name") == remote && p.S("protocol") is "" or "TCP");
                number = (uint)(match.Number("containerPort") ?? 0);
            }
            var target = KubeProjection.Ref(pod["metadata"]);
            target.Kind = "Pod";
            if (target.Uid != "" && number is > 0 and <= 65535 && !reply.Choices.Any(c => c.Pod.Uid == target.Uid && c.Remote == number))
                reply.Choices.Add(new Choice { Source = source, Pod = target, Port = port, Remote = number, Evidence = evidence });
        }
        if (source.Kind == "Pod") Add(obj, port.ToString());
        else if (source.Kind == "Service")
        {
            var servicePort = obj["spec"].Items("ports").FirstOrDefault(p => p.Number("port") == port && p.S("protocol") is "" or "TCP");
            if (servicePort == null) throw new KubeError(State.Missing, "Service TCP port missing");
            string remote = servicePort.S("targetPort");
            if (remote == "") remote = port.ToString();
            var selector = obj["spec"]?["selector"] as JsonObject;
            JsonNode? slices = null;
            try
            {
                slices = await http.JsonAsync(Collection("discovery.k8s.io", "v1", "endpointslices", ns) +
                    "?labelSelector=" + Uri.EscapeDataString("kubernetes.io/service-name=" + source.Name), ct);
            }
            catch (KubeError ex) when (selector?.Count > 0 && ex.State is State.Denied or State.Missing) { }
            if (slices.Items("items").Count > 0)
            {
                foreach (var slice in slices.Items("items"))
                {
                    var mapped = slice.Items("ports").FirstOrDefault(p => p.S("name") == servicePort.S("name") && p.S("protocol") is "" or "TCP");
                    foreach (var ep in slice.Items("endpoints"))
                    {
                        var target = ep?["targetRef"];
                        if (!(ep?["conditions"]).Yes("ready") || target.S("kind") != "Pod" || target.S("uid") == "" ||
                            target.S("namespace") != "" && target.S("namespace") != ns) continue;
                        var pod = await streams.VerifyAsync(KubeStreams.Pod(ns, target.S("name")), target.S("uid"), ct);
                        Add(pod, mapped?.S("port") is { Length: > 0 } p ? p : remote, KubeProjection.Ref(slice?["metadata"]));
                    }
                }
            }
            else if (selector?.Count > 0)
            {
                var filter = string.Join(",", selector.Select(kv => $"{kv.Key}={kv.Value}"));
                var pods = await http.JsonAsync(Collection("", "v1", "pods", ns) + "?labelSelector=" + Uri.EscapeDataString(filter), ct);
                foreach (var pod in pods.Items("items")) Add(pod!, remote);
            }
        }
        else
        {
            var owners = new HashSet<string> { source.Uid };
            if (source.Kind == "Deployment")
            {
                var sets = await http.JsonAsync(Collection("apps", "v1", "replicasets", ns), ct);
                foreach (var set in sets.Items("items"))
                    if ((set?["metadata"]).Items("ownerReferences").Any(o => o.S("uid") == source.Uid)) owners.Add(set!["metadata"].S("uid"));
            }
            var pods = await http.JsonAsync(Collection("", "v1", "pods", ns), ct);
            foreach (var pod in pods.Items("items"))
                if ((pod?["metadata"]).Items("ownerReferences").Any(o => owners.Contains(o.S("uid")))) Add(pod!, port.ToString());
        }
        return reply;
    }
}
