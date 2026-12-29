using System.Text.Json.Nodes;
using Forehold.Diagnostics;
using Forehold.Hosting;
using Forehold.Runtime;
using Forehold.Service.Tests;
using Xunit;

namespace Forehold.Desktop;

public partial class WebEngineBrowserTests
{
    sealed class Guard(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }

    readonly SemaphoreSlim gate = new(1, 1);

    async Task<IDisposable> Enter(CancellationToken token)
    {
        await gate.WaitAsync(token);
        return new Guard(gate);
    }

    [Fact]
    public async Task LiveReviewValidatesServerAndRunningPinWithoutFollowing()
    {
        await using var slot = new DesktopSlot(tasks);
        var (engine, source) = await Select(slot);
        string identity = "docker/fixture";
        WebApi.Handler = (tab, route, body, ct) => route == "engine/identity"
            ? Task.FromResult(new JsonObject { ["identity"] = identity }) : Reply(tab, route, body, ct);
        Assert.True(engine.CanFollowAttempt(source));
        Assert.Equal(identity, await engine.FollowIdentityAsync(default));
        await engine.PinFollowAsync(source, default);
        identity = "docker/fixture\u202e";
        await Assert.ThrowsAsync<InvalidDataException>(() => engine.FollowIdentityAsync(default));
        var foreign = new Instance(source.Profile, Guid.NewGuid(), Container, attempt);
        int before = calls.Count;
        await Assert.ThrowsAsync<InvalidOperationException>(() => engine.PinFollowAsync(foreign, default));
        Assert.Equal(before, calls.Count);
        state = "exited";
        await Assert.ThrowsAsync<InvalidOperationException>(() => engine.PinFollowAsync(source, default));
        state = "running";
        attempt = Container + "/2026-02-02T12:00:00Z";
        await Assert.ThrowsAsync<InvalidOperationException>(() => engine.FollowEntriesAsync(source, Enter, default).ToArrayAsync().AsTask());
        Assert.Equal(1, gate.CurrentCount);
        Assert.DoesNotContain(calls, c => c.Route == "engine/follow");
    }

    [Fact]
    public async Task MissingScopeCannotReviewOrFollow()
    {
        scopes = """["exec"]""";
        await using var slot = new DesktopSlot(tasks);
        var (engine, source) = await Select(slot);
        Assert.False(engine.CanFollowAttempt(source));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => engine.FollowIdentityAsync(default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => engine.FollowEntriesAsync(source, Enter, default).ToArrayAsync().AsTask());
        Assert.Equal(3, calls.Count);
    }

    [Fact]
    public async Task CanceledQueueCannotDisplaceTheCurrentPin()
    {
        await using var slot = new DesktopSlot(tasks);
        var (engine, source) = await Select(slot);
        using var guard = await Enter(default);
        using var cancel = new CancellationTokenSource();
        var queued = engine.FollowEntriesAsync(source, Enter, cancel.Token).ToArrayAsync().AsTask();
        Assert.False(queued.IsCompleted);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        Assert.Equal(3, calls.Count);
    }

    [Fact]
    public async Task InterruptedLiveAttachReleasesSelectionAndNeverReplays()
    {
        await using var slot = new DesktopSlot(tasks);
        var (engine, source) = await Select(slot);
        grant = (tab, duplex) => Task.FromResult(ValidGrant(tab, duplex));
        int opens = 0, availableDuringAttach = -1;
        WebStream.OpenAsync = (_, _, _) =>
        {
            opens++;
            availableDuringAttach = gate.CurrentCount;
            throw new IOException("private");
        };
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            engine.FollowEntriesAsync(source, Enter, default).ToArrayAsync().AsTask());
        Assert.DoesNotContain("private", error.ToString());
        Assert.Equal(1, gate.CurrentCount);
        Assert.Single(calls, c => c.Route == "engine/follow");
        Assert.Equal(1, opens);
        Assert.Equal(0, availableDuringAttach);
        Assert.Equal(Outcome.Unknown, tasks.Snapshot().Last().State);
    }

    [Fact]
    public async Task InventoryChangeWhileWaitingForGrantCannotAttachOrRetry()
    {
        await using var slot = new DesktopSlot(tasks);
        var (engine, source) = await Select(slot);
        int opens = 0;
        WebStream.OpenAsync = (_, _, _) => { opens++; throw new IOException(); };
        var pending = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        grant = (_, _) => pending.Task;
        var read = engine.FollowEntriesAsync(source, Enter, default).ToArrayAsync().AsTask();
        Assert.Single(calls, c => c.Route == "engine/follow");
        Assert.Equal(0, gate.CurrentCount);
        await engine.ListAsync(default);
        pending.SetResult(ValidGrant(engine.Channel.Tab, false));
        await Assert.ThrowsAsync<InvalidOperationException>(() => read);
        Assert.Equal(1, gate.CurrentCount);
        Assert.Equal(0, opens);
        Assert.Single(calls, c => c.Route == "engine/follow");
    }

    [Fact]
    public async Task RawAndEmptyLinesKeepTheirBoundaries()
    {
        await using var fixture = new WebAuthTests();
        grant = await fixture.BrowserGrants();
        await using var slot = new DesktopSlot(tasks);
        var (engine, source) = await Select(slot);
        var read = engine.FollowEntriesAsync(source, Enter, default).ToArrayAsync().AsTask();
        await fixture.Output("你\n\ntoken=raw\nAuthorization: bearer raw\npass"u8.ToArray(), "word=hidden\n"u8.ToArray(), []);
        var entries = await read.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(["你\n", "\n", "token=raw\n", "Authorization: bearer raw\n", "password=hidden\n"],
            entries.Select(e => e.Text));
        Assert.All(entries, e =>
        {
            Assert.Equal(source, e.Source);
            Assert.Equal(Channel.Combined, e.Channel);
            Assert.Null(e.Gap);
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FourIdleMembersReleaseSelectionForDetailsAndCancelTogether(bool revoke)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        await using var fixture = new WebAuthTests();
        grant = await fixture.BrowserGrants();
        await using var slot = new DesktopSlot(tasks);
        var ids = Enumerable.Range(1, 4).Select(i => i.ToString("x64")).ToArray();
        var follows = new List<string>();
        string? pinned = null;
        WebApi.Handler = (tab, route, body, ct) =>
        {
            switch (route)
            {
                case "engine/containers":
                    return Task.FromResult(new JsonObject { ["data"] = new JsonArray(ids.Select(id => new JsonObject
                    {
                        ["Id"] = id, ["Names"] = new JsonArray(), ["Ports"] = new JsonArray(),
                        ["State"] = "running", ["Project"] = "store", ["Service"] = "api"
                    }).ToArray()) });
                case "engine/overview":
                    Assert.Equal(0, gate.CurrentCount);
                    var id = (string)body["id"]!;
                    pinned = id + "/2026-01-01T00:00:00Z";
                    return Task.FromResult(JsonNode.Parse($$$"""
                        {"data":{"Evidence":{"Source":{"Profile":"remote","Generation":"{{{session}}}",
                        "WorkloadId":"{{{id}}}","ContainerInstanceId":"{{{pinned}}}" } },"State":"running" } }
                        """)!.AsObject());
                case "engine/follow":
                    Assert.Equal(pinned, (string?)body["attempt"]);
                    follows.Add(pinned!);
                    return grant(tab, false);
                case "engine/metrics":
                    Assert.Equal(pinned, (string?)body["attempt"]);
                    return Task.FromResult(new JsonObject { ["data"] = new JsonObject { ["Id"] = ids[0] } });
                case "engine/logs":
                    Assert.Equal(pinned, (string?)body["attempt"]);
                    return Task.FromResult(new JsonObject { ["data"] = new JsonArray() });
                default: return Reply(tab, route, body, ct);
            }
        };
        var engine = await slot.SocketAsync(profile, EngineKind.Docker, timeout.Token, null);
        var rows = await engine.ListAsync(timeout.Token);
        var pins = new List<Instance>();
        using (await Enter(timeout.Token))
            foreach (var row in rows) pins.Add((await engine.OverviewAsync(row.Source, timeout.Token)).Evidence.Source);
        Assert.Empty(follows);
        var reads = pins.Select(a => engine.FollowEntriesAsync(a, Enter, stop.Token).ToArrayAsync().AsTask()).ToArray();
        // Queue behind all four attaches. No log source has produced even one byte.
        using (await Enter(timeout.Token))
        {
            Assert.Equal(pins.Select(p => p.ContainerInstanceId).Order(), follows.Order());
            Assert.Equal(4, tasks.Snapshot().Count(t => t.State == Outcome.Running));
            await engine.OverviewAsync(rows[0].Source, timeout.Token);
            Assert.Equal(ids[0], (await engine.MetricsAsync(pins[0], timeout.Token)).Id);
            await engine.OverviewAsync(rows[1].Source, timeout.Token);
            Assert.Empty(await engine.LogsAsync(pins[1], timeout.Token));
        }
        Assert.All(reads, read => Assert.False(read.IsCompleted));
        if (revoke) await slot.DisconnectAsync(engine.Lease);
        else stop.Cancel();
        foreach (var read in reads)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(TimeSpan.FromSeconds(5)));
        for (int i = 0; i < 4; i++) await fixture.Closed(i);
        Assert.Equal(4, follows.Count);
        Assert.DoesNotContain(tasks.Snapshot(), t => t.State == Outcome.Running);
    }
}
