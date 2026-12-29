using Forehold.Connections;

namespace Forehold.Hosting;

public enum Outcome { Running, CancelRequested, Canceled, Unconfirmed, Confirmed, Rejected, Unknown, Partial }

public sealed record TaskSnapshot(Guid Id, Guid ProfileId, Guid Generation, string Target, Outcome State);

public sealed class TaskRegistry
{
    private readonly Lock gate = new();
    private readonly Dictionary<Guid, Operation> active = [];
    private readonly Queue<TaskSnapshot> history = [];
    private readonly int capacity;

    public TaskRegistry(int historyLimit = 100)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(historyLimit);
        capacity = historyLimit;
    }

    // Notifications may originate on an I/O thread. Consumers take a fresh
    // snapshot after dispatching to their own thread, outside the registry lock.
    public event Action? ActiveChanged;

    public TaskSnapshot[] Snapshot()
    {
        lock (gate) return [.. active.Values.Select(o => o.Snapshot), .. history];
    }

    public Operation Start(SessionLease lease, string target)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        Operation operation;
        lock (gate)
        {
            lease.ThrowIfExpired();
            operation = new Operation(this, lease, target);
            active.Add(operation.Id, operation);
        }
        ActiveChanged?.Invoke();
        return operation;
    }

    public bool Cancel(Guid id)
    {
        lock (gate)
        {
            if (!active.TryGetValue(id, out var op)) return false;
            if (op.Token.IsCancellationRequested) return true;
            op.RequestCancel();
        }
        ActiveChanged?.Invoke();
        return true;
    }

    public sealed class Operation : IDisposable
    {
        private readonly TaskRegistry owner;
        private readonly CancellationTokenSource source;
        private readonly TaskSnapshot initial;
        public CancellationToken Token { get; }
        public Guid Id => initial.Id;
        internal TaskSnapshot Snapshot => Token.IsCancellationRequested
            ? initial with { State = Outcome.CancelRequested } : initial;

        internal Operation(TaskRegistry owner, SessionLease lease, string target)
        {
            this.owner = owner;
            source = CancellationTokenSource.CreateLinkedTokenSource(lease.Lifetime);
            Token = source.Token;
            initial = new(Guid.NewGuid(), lease.ProfileId, lease.Generation, target, Outcome.Running);
        }

        internal void RequestCancel() => _ = source.CancelAsync();

        public void Complete(Outcome outcome)
        {
            if (!Enum.IsDefined(outcome) || outcome is Outcome.Running or Outcome.CancelRequested)
                throw new ArgumentOutOfRangeException(nameof(outcome));
            lock (owner.gate)
            {
                if (!owner.active.Remove(Id)) return;
                if (owner.capacity > 0)
                {
                    owner.history.Enqueue(initial with { State = outcome });
                    if (owner.history.Count > owner.capacity) owner.history.Dequeue();
                }
            }
            source.Dispose();
            owner.ActiveChanged?.Invoke();
        }

        public void Dispose() => Complete(Outcome.Unknown);
    }
}
