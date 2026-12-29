using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Forehold.Application;
using Forehold.Clusters;

namespace Forehold.Service;

internal sealed partial class KubeGateway
{
    WorkloadTicket? workload;

    // The tab queue owns the ticket. Expiry and lease cancellation can independently
    // drop the confidential review, even if the browser never comes back.
    sealed class WorkloadTicket
    {
        readonly CancellationTokenSource expiry;
        WorkloadReview? review;
        internal WorkloadReview? Review => Volatile.Read(ref review);
        internal string Id { get; } = RandomNumberGenerator.GetHexString(32);

        internal WorkloadTicket(WorkloadReview value, CancellationToken lifetime)
        {
            review = value;
            expiry = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            expiry.Token.Register(() => Interlocked.Exchange(ref review, null)?.Discard());
            var remaining = value.Expires - DateTimeOffset.UtcNow;
            expiry.CancelAfter((int)Math.Clamp(remaining.TotalMilliseconds, 0, 60000));
        }

        internal WorkloadReview? Take()
        {
            var value = Interlocked.Exchange(ref review, null);
            expiry.Dispose();
            return value;
        }
    }

    void ForgetWorkload()
    {
        workload?.Take()?.Discard();
        workload = null;
    }

    static JsonObject WorkloadTarget(ManifestTarget t) => new()
    {
        ["group"] = t.Group, ["version"] = t.Version, ["resource"] = t.Resource,
        ["kind"] = t.Kind, ["namespace"] = t.Namespace, ["name"] = t.Name,
        ["uid"] = t.Uid, ["revision"] = t.Revision
    };

    async Task<JsonObject> ReviewWorkload(ClusterSession owner, JsonObject request, bool prepare, CancellationToken ct)
    {
        pending = null;
        streamPreview = null;
        var action = String(request, "action") switch
        {
            "Create" when owner.CanCreateWorkload => WorkloadAction.Create,
            "Apply" when !prepare && owner.CanApplyWorkload => WorkloadAction.Apply,
            "Delete" when owner.CanDeleteWorkload => WorkloadAction.Delete,
            "Create" or "Apply" or "Delete" => throw new Failure(403),
            _ => throw new Failure(400)
        };
        if (!Required<bool>(request, "approved")) throw new Failure(403);
        // Only lease, action, approval, the exact selection (except Create),
        // the open document for Apply, and a draft (except Delete).
        int fields = action == WorkloadAction.Create ? 4 : action == WorkloadAction.Apply ? 13 : 11;
        if (request.Count != fields) throw new Failure(400);
        string yaml = "";
        if (action != WorkloadAction.Delete)
        {
            var check = Draft(request, out yaml);
            if (check != State.Ok) return Result(check);
        }
        var target = action == WorkloadAction.Create ? null : YamlTarget(request);
        await ManifestPin(ct);
        ApplyChanges();
        if (action == WorkloadAction.Apply && (String(request, "document", 32) != handle ||
            baseline == null || !baseline.Target.Equals(target)) ||
            action == WorkloadAction.Delete && !FreshYaml(target!)) return Result(State.Expired);
        var (state, review) = await (action switch
        {
            WorkloadAction.Create => prepare ? owner.PrepareCreateAsync(yaml, ct) : owner.PreviewCreateAsync(yaml, ct),
            WorkloadAction.Apply => owner.PreviewApplyAsync(target!, yaml, ct),
            WorkloadAction.Delete => prepare ? owner.PrepareDeleteAsync(target!, ct) : owner.PreviewDeleteAsync(target!, ct),
            _ => throw new Failure(400)
        });
        if (state is State.Changed or State.Missing or State.Conflict) ForgetYaml();
        if (review == null) return Result(state);
        if (!owner.Active)
        {
            review.Discard();
            return Result(State.Unauthorized);
        }
        workload = new(review, owner.Lease.Lifetime);
        ApplyChanges();
        if (workload == null || !review.CanConfirm || ct.IsCancellationRequested)
        {
            ForgetWorkload();
            return Result(State.Expired);
        }
        return new()
        {
            ["state"] = "Ok", ["action"] = review.Action.ToString(), ["review"] = workload.Id,
            ["target"] = WorkloadTarget(review.Target), ["expires"] = review.Expires.ToUnixTimeMilliseconds(),
            ["before"] = prepare ? "" : review.BeforeYaml, ["after"] = prepare ? "" : review.AfterYaml
        };
    }

    JsonObject CloseWorkload(JsonObject request)
    {
        if (request.Count != 2) throw new Failure(400);
        if (String(request, "review", 32) == workload?.Id) ForgetWorkload();
        return new();
    }

    async Task<JsonObject> ConfirmWorkload(ClusterSession owner, JsonObject request, CancellationToken ct)
    {
        if (String(request, "review", 32) != workload?.Id) return Result(State.Expired);
        try
        {
            if (request.Count != 4 || !Required<bool>(request, "confirmed")) throw new Failure(400);
            var action = String(request, "action");
            if (workload.Review?.Action.ToString() != action) return Result(State.Expired);
            await ManifestPin(ct);
            ApplyChanges();
            profiles.Check(owner.Lease.Profile);
            // Detach before dispatch. Neither cancellation nor an ambiguous outcome permits a retry.
            var review = workload?.Take();
            workload = null;
            if (review == null) return Result(State.Expired);
            ForgetYaml();
            ForgetStreams();
            pending = null;
            selection = null;
            try
            {
                var (state, target) = await owner.ConfirmWorkloadAsync(review, ct);
                var result = Result(state);
                if (target != null) result["target"] = WorkloadTarget(target);
                return result;
            }
            catch { return Result(State.Uncertain); }
            finally { review.Discard(); }
        }
        finally { ForgetWorkload(); }
    }
}
