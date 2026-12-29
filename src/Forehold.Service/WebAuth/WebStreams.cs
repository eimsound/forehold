using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Forehold.Service;

// Read returns zero at EOF, optionally with an exit code. One read and one input
// operation may overlap. Implementations must honor cancellation and own their lease.
internal readonly record struct WebStreamRead(int Count, int? ExitCode = null);

internal interface IWebStreamSource : IAsyncDisposable
{
    ValueTask<WebStreamRead> ReadAsync(Memory<byte> buffer, CancellationToken ct);
}

internal interface IWebDuplexStream : IWebStreamSource
{
    ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct);
    ValueTask ResizeAsync(ushort columns, ushort rows, CancellationToken ct);
}

internal interface IWebStreamIssuer
{
    // Last operation of an approved POST. Transfers exclusive ownership even on rejection.
    // Supply the permission/session lifetime separately from the current Handle token.
    ValueTask<JsonObject> IssueAsync(IWebStreamSource source, CancellationToken lease, CancellationToken request);
}

internal sealed partial class Workspaces
{
    static readonly TimeSpan PendingLifetime = TimeSpan.FromSeconds(15);
    int streamCount;

    sealed class Issuer(Workspaces host, Guid family, Guid id, Tab tab, string gateway) : IWebStreamIssuer, IForwardRegistry
    {
        public string Register(string handle, int port, CancellationToken lifetime, Func<bool> active)
        {
            lock (host.gate)
            {
                if (gateway != "kube" || tab.Current?.Owner != this || tab.Closing != null || port is < 1 or > 65535)
                    throw new Failure(409);
                tab.Forwards.Add(handle, new(port, lifetime, active));
            }
            lifetime.Register(() => { lock (host.gate) tab.Forwards.Remove(handle); });
            return $"/workspace/forward/{id:D}/{handle}/";
        }

        public async ValueTask<JsonObject> IssueAsync(IWebStreamSource source, CancellationToken lease, CancellationToken request)
        {
            try
            {
                lock (host.gate)
                {
                    request.ThrowIfCancellationRequested();
                    if (tab.Current != (this, request) || !lease.CanBeCanceled || lease == request ||
                        lease.IsCancellationRequested || tab.Closing != null || host.stopping ||
                        !host.IsActive(family)) throw new Failure(403);
                    if (tab.Streams.Count >= 4 || host.streamCount >= 64) throw new Failure(429);
                    var slot = new Slot(gateway, source, lease, host.Now);
                    var grant = new JsonObject
                    {
                        ["tab"] = id.ToString("D"), ["gateway"] = gateway, ["stream"] = slot.Id.ToString("D"),
                        ["ticket"] = Convert.ToHexString(slot.Secret), ["duplex"] = source is IWebDuplexStream
                    };
                    tab.Streams.Add(slot.Id, slot);
                    host.streamCount++;
                    tab.Current = null;
                    slot.Done = host.Serve(family, tab, slot);
                    return grant;
                }
            }
            catch
            {
                await source.DisposeAsync();
                throw;
            }
        }
    }

    long Now => clock.GetTimestamp();
    bool IsActive(Guid family) => tickets.Active(family);

    sealed class Slot(string gateway, IWebStreamSource source, CancellationToken lease, long started)
    {
        public readonly Guid Id = Guid.NewGuid();
        public readonly byte[] Secret = RandomNumberGenerator.GetBytes(32);
        public readonly byte Gateway = gateway == "engine" ? (byte)1 : (byte)2;
        public readonly IWebStreamSource Source = source;
        public readonly CancellationToken Lease = lease;
        public readonly long Started = started;
        public readonly TaskCompletionSource<(WebSocket Socket, CancellationToken Aborted)> Attached =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Done = null!;
    }

    // The slot stays charged until disposal finishes. Exactly one task owns its source,
    // whether the client attaches, disappears, or races cancellation or expiry.
    async Task Serve(Guid family, Tab tab, Slot slot)
    {
        await Task.Yield();
        try
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(slot.Lease, tab.Lifetime.Token);
            var (socket, aborted) = await slot.Attached.Task.WaitAsync(PendingLifetime, clock, lifetime.Token);
            using var session = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, aborted);
            session.CancelAfter(TimeSpan.FromHours(1));
            await WebStreamPump.Run(socket, slot.Source, Check, session.Token);
        }
        catch { /* Never surface stream, ticket or target details. */ }
        finally
        {
            slot.Attached.TrySetCanceled();
            try { await slot.Source.DisposeAsync(); } catch { }
            lock (gate)
            {
                tab.Streams.Remove(slot.Id);
                streamCount--;
            }
        }

        void Check(bool input)
        {
            lock (gate)
            {
                if (tab.Closing != null || stopping || IsIdle(tab) || !tickets.Active(family) ||
                    slot.Lease.IsCancellationRequested) throw new Failure(403);
                // Passive output must never keep a workspace alive.
                if (input) tab.Last = Now;
            }
        }
    }

    List<Task> ExpirePending()
    {
        List<Task> expired = [];
        if (streamCount != 0)
            foreach (var tab in tabs.Values)
                foreach (var slot in tab.Streams.Values)
                    if (clock.GetElapsedTime(slot.Started) >= PendingLifetime && slot.Attached.TrySetCanceled())
                        expired.Add(slot.Done);
        return expired;
    }

    internal bool CanAttach(Guid family)
    {
        lock (gate)
            return !stopping && streamCount > 0 && tabs.Any(pair => pair.Key.Family == family &&
                pair.Value.Closing == null && !IsIdle(pair.Value) && pair.Value.Streams.Values.Any(slot =>
                    !slot.Attached.Task.IsCompleted && !slot.Lease.IsCancellationRequested &&
                    clock.GetElapsedTime(slot.Started) < PendingLifetime));
    }

    internal Task Attach(Guid family, ReadOnlySpan<byte> hello, WebSocket socket, CancellationToken aborted)
    {
        if (hello.Length != 67 || hello[0] != 1) throw new Failure(403);
        var id = new Guid(hello.Slice(3, 16));
        var stream = new Guid(hello.Slice(19, 16));
        lock (gate)
        {
            if (stopping || !tickets.Active(family) || !tabs.TryGetValue((family, id), out var tab) ||
                tab.Closing != null || IsIdle(tab) || !tab.Streams.TryGetValue(stream, out var slot) ||
                slot.Lease.IsCancellationRequested || clock.GetElapsedTime(slot.Started) >= PendingLifetime ||
                hello[1] != slot.Gateway || hello[2] != (slot.Source is IWebDuplexStream ? 1 : 0) ||
                !CryptographicOperations.FixedTimeEquals(hello[35..], slot.Secret) ||
                !slot.Attached.TrySetResult((socket, aborted))) throw new Failure(403);
            CryptographicOperations.ZeroMemory(slot.Secret);
            return slot.Done;
        }
    }
}
