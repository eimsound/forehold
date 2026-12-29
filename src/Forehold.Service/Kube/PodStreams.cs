using System.Text.Json.Nodes;
using Forehold.Application;
using Forehold.Clusters;
using Forehold.Diagnostics;

namespace Forehold.Service;

internal sealed partial class KubeGateway
{
    readonly record struct Attempt(string Name, string RuntimeId, long Restarts);
    sealed record ObservedPod(string Uid, string Revision, Attempt[] Containers);
    sealed record Attempts(long Time, Dictionary<(string, string), ObservedPod> Pods);
    sealed record PreviewedStream(string Id, Attempts Source, PodStreamAttempt Attempt);
    Attempts? podPage, podDetail;
    PreviewedStream? streamPreview;

    void ForgetStreams(bool detailOnly = false)
    {
        streamPreview = null;
        podDetail = null;
        if (!detailOnly) podPage = null;
    }

    // Retain only identity fields from the last bounded page and explicit GET.
    void RememberStreams(Request query, Reply reply)
    {
        if ((query.Group, query.Version, query.Resource) != ("", "v1", "pods") ||
            query.Scope == Clusters.Scope.Cluster) return;
        Dictionary<(string, string), ObservedPod> pods = new();
        foreach (var row in reply.Rows)
        {
            if (row.Phase != "Running") continue;
            if (!pods.TryAdd((row.Namespace, row.Name), PodIdentity(row))) return;
        }
        var source = new Attempts(TimeProvider.System.GetTimestamp(), pods);
        if (query.Operation == Operation.Detail) podDetail = source;
        else podPage = source;
    }

    static ObservedPod PodIdentity(Row row)
    {
        var containers = new Attempt[row.Containers.Count];
        for (int i = 0; i < containers.Length; i++)
        {
            var c = row.Containers[i];
            containers[i] = new(c.Name, c.RuntimeId, c.Init || !c.HasRestarts ? -1 : c.Restarts);
        }
        return new(row.Uid, row.Revision, containers);
    }

    static bool Recent(Attempts source) =>
        TimeProvider.System.GetElapsedTime(source.Time) < TimeSpan.FromSeconds(30);

    JsonObject PreviewStream(ClusterSession owner, JsonObject request)
    {
        pending = null;
        var ns = Namespace(request);
        var name = Segment(request, "name");
        var uid = String(request, "uid", 256);
        var revision = String(request, "revision", 256);
        var container = Segment(request, "container");
        var runtime = String(request, "runtime", 512);
        var restarts = Required<long>(request, "restarts");
        var mode = String(request, "mode");
        if (mode is not ("follow" or "exec")) throw new Failure(400);
        var source = podDetail?.Pods.ContainsKey((ns, name)) == true ? podDetail : podPage;
        if (source == null || !Recent(source) || !source.Pods.TryGetValue((ns, name), out var row) ||
            row.Uid != uid || row.Revision != revision)
            return Result(State.Expired);
        var matches = row.Containers.Where(c => c.Name == container).Take(2).ToArray();
        if (matches.Length != 1 || restarts < 0 || matches[0].Restarts != restarts ||
            matches[0].RuntimeId != runtime) return Result(State.Changed);
        var c = matches[0];

        var identity = new Instance(owner.Lease.ProfileId.ToString(), owner.Lease.Generation, uid, runtime);
        var pod = new PodSnapshot(ns, name, new(new(identity, null, null, null, null, null), "Running", null,
            c.Restarts), c.Name, false) { RuntimeId = c.RuntimeId };
        try
        {
            var command = request.Strings("argv") ?? (mode == "exec" ? [String(request, "shell")] : Array.Empty<string>());
            var attempt = mode == "follow" ? owner.PrepareFollow(pod)
                : (bool?)request["tty"] == false ? owner.PrepareExec(pod, command)
                : owner.PrepareTerminal(pod, command, Required<int>(request, "columns"), Required<int>(request, "rows"));
            streamPreview = new(Id(), source, attempt);
            return new() { ["state"] = "Ok", ["review"] = streamPreview.Id };
        }
        catch (ArgumentException) { throw new Failure(400); }
    }

    async Task<JsonObject> ConfirmStream(ClusterSession owner, JsonObject request, CancellationToken ct)
    {
        var preview = streamPreview;
        streamPreview = null;
        if (streams == null) throw new Failure(403);
        if (preview == null || String(request, "review", 32) != preview.Id) throw new Failure(409);
        if (request.Count != 3) throw new Failure(400);
        if (!Required<bool>(request, "confirmed")) return Result(State.Denied);
        if (!Recent(preview.Source)) return Result(State.Expired);
        var lease = owner.Lease;
        void Check()
        {
            lease.ThrowIfExpired();
            profiles.Check(lease.Profile);
        }

        Check();
        using var starting = new CancellationTokenSource();
        using var abort = ct.Register(starting.Cancel);
        var (state, stream) = await preview.Attempt.StartAsync(true, starting.Token);
        if (stream == null)
        {
            if (state is State.Changed or State.Missing) ForgetStreams();
            return Result(state);
        }
        try
        {
            await abort.DisposeAsync();
            ct.ThrowIfCancellationRequested();
            Check();
        }
        catch { await stream.DisposeAsync(); throw; }
        IWebStreamSource source = stream.Terminal ? new PodTerminal(stream, Check) : new PodLogs(stream, Check);
        var grant = await streams.IssueAsync(source, lease.Lifetime, ct);
        return new() { ["state"] = "Ok", ["grant"] = grant };
    }
}
