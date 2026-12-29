using System.Text;
using Forehold.Application;
using Forehold.Diagnostics;
using Forehold.Runtime;

namespace Forehold.Service;

internal sealed partial class EngineGateway
{
    sealed class StreamPermit : IDisposable
    {
        readonly EngineGateway gateway;
        readonly Selection selection;
        readonly CancellationTokenSource lifetime;
        readonly Timer monitor;
        public readonly CancellationToken Token;
        public readonly Instance Attempt;
        public readonly EnginePin Pin;
        public readonly bool Exec;

        public StreamPermit(EngineGateway gateway, Selection selection, Instance attempt, EnginePin pin, bool exec)
        {
            (this.gateway, this.selection, Attempt, Pin, Exec) = (gateway, selection, attempt, pin, exec);
            lifetime = CancellationTokenSource.CreateLinkedTokenSource(selection.Reader.Lease.Lifetime);
            Token = lifetime.Token;
            selection.Streams.TryAdd(this, 0);
            monitor = new Timer(_ =>
            {
                try { Check(); gateway.CheckSocket(selection); }
                catch { Revoke(); }
            }, null, 1000, 1000);
        }

        public void Check()
        {
            if (!ReferenceEquals(gateway.selected, selection)) throw new Failure(403);
            selection.Reader.Lease.ThrowIfExpired();
            if (Token.IsCancellationRequested) throw new Failure(409);
        }

        public void Revoke()
        {
            try { lifetime.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        public void Dispose()
        {
            monitor.Dispose();
            selection.Streams.TryRemove(this, out _);
            Revoke();
            lifetime.Dispose();
        }
    }

    sealed class TerminalSource(StreamPermit permit, EngineSession writer, TerminalReview plan)
        : IWebDuplexStream
    {
        readonly CancellationTokenSource reviewEnd = CancellationTokenSource.CreateLinkedTokenSource(permit.Token);
        readonly Lock gate = new();
        Task<RuntimeClient.ContainerTerminal>? started;
        public EngineSession Writer => writer;
        public TerminalReview Plan => plan;
        public StreamPermit Permit => permit;
        public CancellationToken ReviewEnd => reviewEnd.Token;
        public void EndReview() => reviewEnd.Cancel();

        Task<RuntimeClient.ContainerTerminal> GetTerminal(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            permit.Check();
            lock (gate) return started ??= Start(ct);
        }

        async Task<RuntimeClient.ContainerTerminal> Start(CancellationToken ct)
        {
            using var cancel = ct.Register(permit.Revoke);
            return await writer.ConfirmTerminalAsync(plan, permit.Token);
        }

        public async ValueTask<WebStreamRead> ReadAsync(Memory<byte> buffer, CancellationToken ct)
        {
            var terminal = await GetTerminal(ct);
            var count = await terminal.ReadAsync(buffer, ct);
            permit.Check();
            return new(count, count == 0 ? terminal.ExitCode : null);
        }

        public async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            var terminal = await GetTerminal(ct);
            permit.Check();
            await terminal.WriteAsync(data, ct);
        }

        public async ValueTask ResizeAsync(ushort columns, ushort rows, CancellationToken ct)
        {
            var terminal = await GetTerminal(ct);
            permit.Check();
            await terminal.ResizeAsync(columns, rows, ct);
        }

        public async ValueTask DisposeAsync()
        {
            EndReview();
            reviewEnd.Dispose();
            permit.Dispose();
            if (started != null)
            {
                try { (await started).Dispose(); }
                catch { /* Failed terminal startup has no handle. */ }
            }
        }
    }

    sealed class LogSource(StreamPermit permit, EngineSession reader) : IWebStreamSource
    {
        IAsyncEnumerator<LogEntry>? logs;
        ReadOnlyMemory<byte> remaining;

        public async ValueTask<WebStreamRead> ReadAsync(Memory<byte> buffer, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            permit.Check();
            using var cancel = ct.Register(permit.Revoke);
            logs ??= reader.FollowLogsAsync(permit.Attempt, permit.Pin, permit.Token).GetAsyncEnumerator();
            while (remaining.IsEmpty)
            {
                if (!await logs.MoveNextAsync()) return new(0);
                var entry = logs.Current;
                if (entry.Gap != null || entry.Source != permit.Attempt) throw new InvalidDataException();
                remaining = Encoding.UTF8.GetBytes(entry.Text ?? "");
            }
            permit.Check();
            int count = Math.Min(buffer.Length, remaining.Length);
            remaining[..count].CopyTo(buffer);
            remaining = remaining[count..];
            return new(count);
        }

        public async ValueTask DisposeAsync()
        {
            permit.Dispose();
            if (logs != null) await logs.DisposeAsync();
        }
    }
}
