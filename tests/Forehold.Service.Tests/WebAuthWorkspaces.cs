using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Forehold.Service.Tests;

public sealed partial class WebAuthTests
{
    const string CallRoute = "/workspace/fixture/a/b";

    sealed class Owner(int id) : IAsyncDisposable
    {
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int DisposeCount;
        public readonly List<string> Calls = [];

        public async Task<JsonObject> Handle(string action, JsonObject body, CancellationToken ct)
        {
            Calls.Add(action);
            switch (action)
            {
                case "hold":
                    Entered.TrySetResult();
                    await Resume.Task.WaitAsync(ct);
                    break;
                case "denied": throw new Failure(403);
                case "error": throw new InvalidOperationException("private");
            }
            return new() { ["owner"] = id, ["action"] = action, ["value"] = body["value"]?.DeepClone() };
        }

        public ValueTask DisposeAsync()
        {
            DisposeCount++;
            Disposed.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    void Register(Func<Owner> create) => app.Services.GetRequiredService<WebGateways>()
        .Add("fixture", create, (owner, action, request, ct) => owner.Handle(action, request, ct));

    [Fact]
    public async Task IsolateTabsAndFamiliesAcrossRotation()
    {
        await Start();
        var owners = new List<Owner>();
        Register(() =>
        {
            var owner = new Owner(owners.Count);
            owners.Add(owner);
            return owner;
        });
        var first = await SignIn();
        var second = await SignIn();
        NoCookie(await Post(Session, 200, first));
        Assert.Empty(owners);
        var page = Guid.NewGuid();
        async Task<HttpResponseMessage> Check(string cookie, int expected, Guid? id = null)
        {
            var res = await Post(CallRoute, 200, cookie, """{"value":42}""", page: id);
            var json = JsonNode.Parse(await res.Content.ReadAsStringAsync())!;
            Assert.Equal(expected, json["owner"]!.GetValue<int>());
            Assert.Equal("a/b", json["action"]!.ToString());
            Assert.Equal(42, json["value"]!.GetValue<int>());
            return res;
        }
        clock.Advance(TimeSpan.FromMinutes(15) - TimeSpan.FromSeconds(1));
        NoCookie(await Check(first, 0));
        clock.Advance(TimeSpan.FromSeconds(1));
        var rotated = Cookie(await Check(first, 0));
        Assert.NotEqual(first, rotated);
        first = rotated;
        NoCookie(await Check(first, 1, page));
        second = Cookie(await Check(second, 2));
        await Post(CallRoute, 429, second, page: page);
        await Post("/workspace/fixture/error", 502, first);
        await Post("/workspace/fixture/denied", 403, first);
        Assert.Equal(["a/b", "a/b", "error", "denied"], owners[0].Calls);
        await Post("/workspace/close", 200, first);
        Assert.Equal(1, owners[0].DisposeCount);
        Assert.Equal(0, owners[1].DisposeCount);
        await Post(Logout, 200, first);
        Assert.Equal(1, owners[1].DisposeCount);
        Assert.Equal(0, owners[2].DisposeCount);
        clock.Advance(TimeSpan.FromSeconds(30));
        await Host.Sweep();
        Assert.All(owners, o => Assert.Equal(1, o.DisposeCount));
        await Check(second, 3);
    }

    [Fact]
    public async Task SlowResponseDoesNotRestorePreviousCookie()
    {
        await Start();
        var owner = new Owner(0);
        Register(() => owner);
        var first = await SignIn();
        clock.Advance(TimeSpan.FromMinutes(15));
        var pending = Post("/workspace/fixture/hold", 200, first);
        await owner.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromSeconds(10));
        var next = Cookie(await Post(Session, 200, first));
        owner.Resume.SetResult();
        Assert.False((await pending).Headers.Contains("Set-Cookie"));
        clock.Advance(TimeSpan.FromSeconds(5));
        await Post(Session, 401, first);
        await Post(Logout, 200, next);
        Assert.Equal(1, owner.DisposeCount);
    }

    [Fact]
    public async Task LogoutCancelsActiveOwnerAndDrainsInOrder()
    {
        await Start();
        var owner = new Owner(0);
        Register(() => owner);
        var token = await SignIn();
        var pending = Post("/workspace/fixture/hold", 408, token);
        await owner.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Post(Logout, 200, token);
        Assert.False((await pending).Headers.Contains("Set-Cookie"));
        Assert.Equal(1, owner.DisposeCount);
        await Post(CallRoute, 401, token);
    }

    [Fact]
    public async Task OrderedAdmissionAndPendingLimit()
    {
        await Start();
        var owner = new Owner(0);
        Register(() => owner);
        var http = new DefaultHttpContext();
        http.Request.Headers.Cookie = await SignIn();
        var family = app.Services.GetRequiredService<WebTickets>().Authenticate(http, false);
        Task<MemoryStream> Run(string action, CancellationToken ct = default) =>
            Host.Handle(family, tab, "fixture/" + action, new(), ct);
        var pending = Run("hold");
        await owner.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var cancellation = new CancellationTokenSource();
        var skipped = Run("canceled", cancellation.Token);
        var queue = Enumerable.Range(0, 6).Select(i => Run(i.ToString())).ToArray();
        Assert.Equal(429, (await Assert.ThrowsAsync<Failure>(() => Run("overflow"))).Status);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => skipped);
        Assert.Equal(["hold"], owner.Calls);
        owner.Resume.SetResult();
        await pending;
        await Task.WhenAll(queue);
        Assert.Equal(["hold", "0", "1", "2", "3", "4", "5"], owner.Calls);
        await app.StopAsync();
        Assert.Equal(1, owner.DisposeCount);
    }

    [Fact]
    public async Task TimerSweepsWithoutAnotherRequest()
    {
        await Start(config: Fixture() with { IdleSeconds = 1 });
        var owner = new Owner(0);
        Register(() => owner);
        await Post(CallRoute, 200, await SignIn());
        clock.Advance(TimeSpan.FromSeconds(1));
        await owner.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, owner.DisposeCount);
    }

    [Fact]
    public async Task RejectOversizedResponseBeforeWritingHeaders()
    {
        var chunk = new string('a', 1024 * 1024);
        var rows = new JsonArray();
        for (int i = 0; i < 48; i++) rows.Add(chunk);
        var error = await Assert.ThrowsAsync<Failure>(() =>
            Workspaces.Encode(new() { ["rows"] = rows }, CancellationToken.None));
        Assert.Equal(413, error.Status);
    }
}
