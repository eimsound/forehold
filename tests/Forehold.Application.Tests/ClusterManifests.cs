using Forehold.Clusters;
using Forehold.Connections;
using Forehold.Hosting;
using Xunit;

namespace Forehold.Application.Tests;

public class ClusterManifests
{

    [Fact]
    public async Task OptInOnly()
    {
        var file = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(file, """
                apiVersion: v1
                kind: Config
                clusters:
                - name: fixture
                  cluster: {server: 'https://127.0.0.1:1'}
                users:
                - name: reader
                  user: {token: placeholder}
                contexts:
                - name: dev
                  context: {cluster: fixture, user: reader}
                """);
            await using var slot = new DesktopSlot(new());
            var profile = Profile.ForTarget(new KubeconfigTarget(), file, "dev");
            var ordinary = await slot.CandidatesAsync(profile);
            var pin = Convert.ToHexString(ordinary.Candidates.Fingerprint.Span);
            Assert.Equal(State.Ok, await ordinary.ApproveAsync());
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => ordinary.ReadManifestAsync(new()));
            var existing = await slot.PinnedCandidatesAsync(profile, "", "", pin, true, true);
            Assert.Equal(State.Ok, await existing.ApproveAsync());
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => existing.ReadManifestAsync(new()));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                slot.PinnedManifestCandidatesAsync(profile, "", "", pin, false, true));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                slot.PinnedManifestCandidatesAsync(profile, "", "", "00", true, true));
            var reader = await slot.PinnedManifestCandidatesAsync(profile, "", "", pin, true);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => reader.ReadManifestAsync(new()));
            Assert.Equal(State.Ok, await reader.ApproveAsync());
            Assert.True(reader.Lease.ReadOnly && reader.CanReadManifest);
            Assert.False(reader.CanUpdateManifest);
            foreach (var op in new[] { Operation.ReadManifest, Operation.DryRunManifest, Operation.SaveManifest })
                Assert.Throws<ArgumentException>(() => { _ = reader.ReadAsync(new() { Operation = op }); });
            var doc = new ClusterManifest(reader, new(), new());
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => reader.SaveManifestAsync(doc, "draft"));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => reader.DryRunManifestAsync(doc, "draft"));
            var writer = await slot.PinnedManifestCandidatesAsync(profile, "", "", pin, true, true);
            Assert.Equal(State.Ok, await writer.ApproveAsync());
            Assert.True(writer.CanUpdateManifest);
            Assert.False(writer.Lease.ReadOnly);
            Assert.Throws<UnauthorizedAccessException>(() => { _ = writer.PreviewScaleAsync(new Reference(), 3); });
            Assert.Throws<UnauthorizedAccessException>(() => { _ = writer.ResolveAsync(new(), 80); });
            await Assert.ThrowsAsync<InvalidOperationException>(() => writer.SaveManifestAsync(doc, "draft"));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.ReadManifestAsync(new()));
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task RestrictedAndAdminManifests()
    {
        await using var api = await NativeApi.StartAsync();
        const string ns = "forehold";
        var tasks = new TaskRegistry();
        await using var slot = new DesktopSlot(tasks);
        var query = new Request { Operation = Operation.Lookup, Group = "apps", Version = "v1", Resource = "deployments",
            Scope = Scope.Namespace, Namespace = ns, Name = "web" };
        const string original = "example.invalid/web:v1", preview = "example.invalid/web:v2", saved = "example.invalid/web:v3";
        foreach (var admin in new[] { false, true })
        {
            var profile = admin ? api.Admin : api.Limited;
            var choices = await slot.CandidatesAsync(profile);
            var pin = Convert.ToHexString(choices.Candidates.Fingerprint.Span);
            var active = await slot.PinnedManifestCandidatesAsync(profile, "", "", pin, true, true);
            Assert.Equal(State.Ok, await active.ApproveAsync());
            var read = await active.ReadAsync(query);
            Assert.Empty(read.Yaml);
            var row = Assert.Single(read.Rows);
            var target = new ManifestTarget { Group = query.Group, Version = query.Version, Resource = query.Resource,
                Kind = "Deployment", Namespace = ns, Name = row.Name, Uid = row.Uid, Revision = row.Revision };
            var pending = active.ReadManifestAsync(target);
            target.Name = "other";
            var baseline = await pending;
            Assert.Equal(State.Ok, baseline.State);
            var doc = Assert.IsType<ClusterManifest>(baseline.Document);
            Assert.True(doc.CanUpdate);
            Assert.Contains(original, doc.Yaml);
            Assert.DoesNotContain("managedFields:", doc.Yaml);
            doc.Target.Revision = "other";
            Assert.Equal(row.Revision, doc.Target.Revision);
            var draft = doc.Yaml.Replace(original, preview);
            var check = await active.DryRunManifestAsync(doc, draft);
            if (!admin)
            {
                Assert.Equal(State.Denied, check.State);
                Assert.Equal(State.Denied, (await active.SaveManifestAsync(doc, draft)).State);
                continue;
            }
            Assert.Equal(State.Ok, check.State);
            Assert.Contains(preview, check.Yaml);
            Assert.Equal(row.Revision, Assert.Single((await active.ReadAsync(query)).Rows).Revision);
            var stale = (await active.ReadManifestAsync(doc.Target)).Document!;
            Assert.Equal(State.Invalid, (await active.SaveManifestAsync(doc, draft + "\nkind: Duplicate")).State);
            Assert.Equal(State.Invalid, (await active.DryRunManifestAsync(doc, draft.Replace("replicas: 1", "replicas: -1"))).State);
            var commit = await active.SaveManifestAsync(doc, doc.Yaml.Replace(original, saved));
            Assert.Equal(State.Submitted, commit.State);
            var next = Assert.IsType<ClusterManifest>(commit.Document);
            Assert.False(doc.CanUpdate);
            Assert.True(next.CanUpdate);
            Assert.NotEqual(row.Revision, next.Target.Revision);
            Assert.Contains(saved, next.Yaml);
            await Assert.ThrowsAsync<InvalidOperationException>(() => active.SaveManifestAsync(doc, draft));
            Assert.Equal(State.Conflict, (await active.SaveManifestAsync(stale, draft)).State);
            Assert.Equal(State.Conflict, (await active.ReadManifestAsync(doc.Target)).State);
            Assert.Contains(saved, (await active.ReadManifestAsync(next.Target)).Document!.Yaml);
            // Direct Save from the returned baseline, without a preview.
            Assert.Equal(State.Submitted, (await active.SaveManifestAsync(next, next.Yaml.Replace(saved, original))).State);
            await slot.DisconnectAsync(active.Lease);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => active.SaveManifestAsync(next, draft));
        }
        Assert.Contains(tasks.Snapshot(), t => t.Target.StartsWith("SaveManifest") && t.State == Outcome.Unconfirmed);
        Assert.DoesNotContain(tasks.Snapshot(), t => t.Target.Contains("example.invalid"));
    }
}
