using System.Text.Json;
using Forehold.Clusters;
using Forehold.Connections;
using Forehold.Hosting;
using Xunit;

namespace Forehold.Application.Tests;

public class ClusterWorkloads
{

    const string Draft = """
        apiVersion: apps/v1
        kind: Deployment
        metadata: {name: workload-test, namespace: forehold}
        spec:
          selector:
            matchLabels: {app: workload-test}
          template:
            metadata:
              labels: {app: workload-test}
            spec:
              containers:
              - {name: web, image: example.invalid/confidential}
        """;

    [Fact]
    public async Task GrantsAreIndependent()
    {
        await using var api = await NativeApi.StartAsync();
        await using var slot = new DesktopSlot(new());
        var profile = api.Admin;
        var pin = Convert.ToHexString((await slot.CandidatesAsync(profile)).Candidates.Fingerprint.Span);
        var writer = await slot.PinnedManifestCandidatesAsync(profile, "", "", pin, true, true, true);
        Assert.Equal(State.Ok, await writer.ApproveAsync());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => writer.PrepareCreateAsync(Draft));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => writer.PrepareDeleteAsync(new()));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => writer.PreviewCreateAsync(Draft));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => writer.PreviewApplyAsync(new(), Draft));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => writer.PreviewDeleteAsync(new()));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            slot.PinnedWorkloadCandidatesAsync(profile, "", "", pin, new("*", true)));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            slot.PinnedWorkloadCandidatesAsync(profile, "", "", pin, new("forehold", Delete: true)));
        var creator = await slot.PinnedWorkloadCandidatesAsync(profile, "", "", pin, new("forehold", Create: true));
        Assert.False(creator.CanCreateWorkload);
        Assert.Equal(State.Ok, await creator.ApproveAsync());
        Assert.True(creator.CanCreateWorkload);
        Assert.False(creator.CanApplyWorkload || creator.CanDeleteWorkload || creator.CanReadManifest);
        Assert.Equal(State.Invalid, (await creator.PreviewCreateAsync(Draft + "\n---\n{}")).State);
        Assert.Equal(State.Denied, (await creator.PreviewCreateAsync(Draft.Replace("forehold", "other"))).State);
        Assert.Equal(State.Invalid, (await creator.PrepareCreateAsync(Draft + "\n---\n{}")).State);
        Assert.Equal(State.Denied, (await creator.PrepareCreateAsync(Draft.Replace("forehold", "other"))).State);
        var apply = await slot.PinnedWorkloadCandidatesAsync(profile, "", "", pin,
            new("forehold", Apply: true), readManifest: true);
        Assert.Equal(State.Ok, await apply.ApproveAsync());
        Assert.True(apply.CanApplyWorkload);
        Assert.False(apply.CanCreateWorkload || apply.CanDeleteWorkload || apply.CanUpdateManifest);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => apply.PreviewApplyAsync(new() { Namespace = "other" }, Draft));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => creator.PreviewCreateAsync(Draft));
    }

    [Fact]
    public async Task ConfigDriftConsumesApproval()
    {
        await using var api = await NativeApi.StartAsync();
        var copy = Path.GetTempFileName();
        try
        {
            File.Copy(api.Admin.LocalPath, copy, true);
            var profile = Profile.ForTarget(new KubeconfigTarget(), copy, api.Admin.Context!);
            await using var slot = new DesktopSlot(new());
            var pin = Convert.ToHexString((await slot.CandidatesAsync(profile)).Candidates.Fingerprint.Span);
            var active = await slot.PinnedWorkloadCandidatesAsync(profile, "", "", pin, new("forehold", Create: true));
            Assert.Equal(State.Ok, await active.ApproveAsync());
            var yaml = Draft.Replace("workload-test", "config-drift");
            var review = (await active.PreviewCreateAsync(yaml)).Review!;
            await File.AppendAllTextAsync(copy, "\n# changed\n");
            Assert.Equal(State.Changed, (await active.ConfirmWorkloadAsync(review)).State);
            Assert.Equal(State.Expired, (await active.ConfirmWorkloadAsync(review)).State);
            Assert.Equal(State.Changed, (await active.PreviewCreateAsync(yaml)).State);
            Assert.Equal(State.Missing, (await active.ReadAsync(new() { Operation = Operation.Lookup, Group = "apps",
                Version = "v1", Resource = "deployments", Scope = Scope.Namespace, Namespace = "forehold", Name = "config-drift" })).State);
        }
        finally { File.Delete(copy); }
    }

    [Fact]
    public async Task ScopedLifecycle()
    {
        var tasks = new TaskRegistry();
        await using var slot = new DesktopSlot(tasks);
        await using var other = new DesktopSlot(tasks);
        await using var api = await NativeApi.StartAsync();
        async Task<ClusterSession> Open(DesktopSlot owner, bool admin)
        {
            var profile = admin ? api.Admin : api.Limited;
            var pin = Convert.ToHexString((await owner.CandidatesAsync(profile)).Candidates.Fingerprint.Span);
            var session = await owner.PinnedWorkloadCandidatesAsync(profile, "", "", pin,
                new("forehold", true, true, true), readManifest: true);
            Assert.Equal(State.Ok, await session.ApproveAsync());
            return session;
        }

        var active = await Open(slot, true);
        var limited = await Open(other, false);
        var query = new Request { Operation = Operation.Lookup, Group = "apps", Version = "v1", Resource = "deployments",
            Scope = Scope.Namespace, Namespace = "forehold", Name = "workload-test" };
        Assert.Equal(State.Denied, (await limited.PreviewCreateAsync(Draft)).State);
        var denied = (await limited.PrepareCreateAsync(Draft)).Review!;
        Assert.Equal(State.Denied, (await limited.ConfirmWorkloadAsync(denied)).State);
        Assert.Equal(State.Expired, (await limited.ConfirmWorkloadAsync(denied)).State);

        var prepared = (await active.PrepareCreateAsync(Draft)).Review!;
        Assert.Empty(prepared.BeforeYaml);
        Assert.Empty(prepared.AfterYaml);
        Assert.Empty(prepared.Diff());
        Assert.Equal(State.Missing, (await active.ReadAsync(query)).State);
        prepared.Target.Name = "other";
        var created = await active.ConfirmWorkloadAsync(prepared);
        Assert.Equal(State.Submitted, created.State);
        Assert.Equal(query.Name, created.Target!.Name);
        var preparedDelete = (await active.PrepareDeleteAsync(created.Target)).Review!;
        Assert.Equal(created.Target, preparedDelete.Target);
        Assert.Empty(preparedDelete.BeforeYaml);
        Assert.Empty(preparedDelete.AfterYaml);
        Assert.Equal(State.Ok, (await active.ReadAsync(query)).State);
        Assert.Equal(State.Submitted, (await active.ConfirmWorkloadAsync(preparedDelete)).State);
        Assert.Equal(State.Expired, (await active.ConfirmWorkloadAsync(preparedDelete)).State);
        Assert.Equal(State.Missing, (await active.ReadAsync(query)).State);

        var dismissed = (await active.PreviewCreateAsync(Draft)).Review!;
        dismissed.Discard();
        Assert.Equal(State.Expired, (await active.ConfirmWorkloadAsync(dismissed)).State);
        var old = (await active.PreviewCreateAsync(Draft)).Review!;
        var create = (await active.PreviewCreateAsync(Draft)).Review!;
        Assert.False(old.CanConfirm);
        Assert.Equal(State.Expired, (await active.ConfirmWorkloadAsync(old)).State);
        Assert.Empty(create.BeforeYaml);
        Assert.Contains("confidential", create.AfterYaml);
        Assert.Contains("+kind: Deployment", create.Diff());
        Assert.DoesNotContain("confidential", JsonSerializer.Serialize(create));
        Assert.Equal(State.Missing, (await active.ReadAsync(query)).State);
        await Assert.ThrowsAsync<InvalidOperationException>(() => limited.ConfirmWorkloadAsync(create));
        create.Target.Name = "other";
        var results = await Task.WhenAll(active.ConfirmWorkloadAsync(create), active.ConfirmWorkloadAsync(create));
        Assert.Single(results, x => x.State == State.Expired);
        var target = Assert.Single(results, x => x.State == State.Submitted).Target!;
        Assert.Equal(query.Name, target.Name);
        var change = Draft.Replace("namespace: forehold", "namespace: forehold, labels: {source: review}");
        Assert.Equal(State.Denied, (await limited.PreviewApplyAsync(target, change)).State);
        Assert.Equal(State.Denied, (await limited.PreviewDeleteAsync(target)).State);
        var apply = (await active.PreviewApplyAsync(target, change)).Review!;
        Assert.Contains("source: review", apply.Diff());
        Assert.DoesNotContain("source: review", (await active.ReadManifestAsync(target)).Document!.Yaml);
        var next = (await active.ConfirmWorkloadAsync(apply)).Target!;
        Assert.NotEqual(target.Revision, next.Revision);
        Assert.Equal(State.Conflict, (await active.PreviewDeleteAsync(target)).State);
        Assert.Equal(State.Conflict, (await active.PrepareDeleteAsync(target)).State);
        var delete = (await active.PreviewDeleteAsync(next)).Review!;
        Assert.Empty(delete.AfterYaml);
        Assert.Contains("-kind: Deployment", delete.Diff());
        Assert.Equal(State.Ok, (await active.ReadManifestAsync(next)).State);
        Assert.Equal(State.Submitted, (await active.ConfirmWorkloadAsync(delete)).State);
        Assert.Equal(State.Missing, (await active.ReadAsync(query)).State);
        Assert.Equal(State.Missing, (await active.PreviewApplyAsync(next, change)).State);
        Assert.DoesNotContain(tasks.Snapshot(), t => t.Target.Contains("confidential") || t.Target.Contains(create.Ticket));
        Assert.Contains(tasks.Snapshot(), t => t.Target.StartsWith("ConfirmWorkload") && t.State == Outcome.Unconfirmed);
        var pending = (await active.PreviewCreateAsync(Draft)).Review!;
        await slot.DisconnectAsync(active.Lease);
        Assert.False(pending.CanConfirm);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => active.ConfirmWorkloadAsync(pending));
        Assert.Equal(State.Missing, (await limited.ReadAsync(query)).State);
    }
}
