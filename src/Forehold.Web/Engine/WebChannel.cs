using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Forehold.Hosting;

namespace Forehold.Desktop;

// One registry per mounted Shell, shared across its reader, writers and lease changes.
// Keep the canceled entry until the registry dies so late callbacks cannot reopen it.
internal sealed class WebChannel
{
    static readonly ConditionalWeakTable<TaskRegistry, WebChannel> Channels = new();
    internal static WebChannel For(TaskRegistry tasks) => Channels.GetValue(tasks, static _ => new());

    readonly Lock gate = new();
    readonly CancellationTokenSource stop = new();
    bool registered;
    Task? closing;

    WebChannel() => Lifetime = stop.Token;
    internal Guid Tab { get; } = Guid.NewGuid();
    internal CancellationToken Lifetime { get; }

    internal async Task<JsonObject> Post(string route, JsonObject request, CancellationToken token = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, Lifetime, WebApi.PageLifetime);
        Task<JsonObject> pending;
        lock (gate)
        {
            Lifetime.ThrowIfCancellationRequested();
            linked.Token.ThrowIfCancellationRequested();
            if (!registered)
            {
                WebApi.Open(Tab.ToString("D"));
                registered = true;
            }
            pending = WebApi.Post(Tab, route, request, linked.Token);
        }
        var result = await pending;
        Lifetime.ThrowIfCancellationRequested();
        return result;
    }

    internal Task CloseAsync()
    {
        lock (gate) return closing ??= Retire();
    }

    async Task Retire()
    {
        await stop.CancelAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing |
            ConfigureAwaitOptions.ContinueOnCapturedContext);
        stop.Dispose();
        if (!registered || WebApi.PageLifetime.IsCancellationRequested) return;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(WebApi.PageLifetime);
        timeout.CancelAfter(TimeSpan.FromSeconds(6));
        try
        {
            await WebApi.Post(Tab, "close", new(), timeout.Token);
            WebApi.Forget(Tab.ToString("D"));
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
        {
            // Keep the id for pagehide. The server also expires idle workspaces.
        }
    }
}

internal static partial class WebApi
{
    // Final Shell retirement only. Disconnecting a lease must leave the channel usable.
    internal static Task CloseWorkspaceAsync(TaskRegistry tasks) => WebChannel.For(tasks).CloseAsync();
}
