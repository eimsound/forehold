using Forehold.Connections;

namespace Forehold.Hosting;

public sealed class SharedReads<TKey, T> where TKey : notnull where T : class, IDisposable
{
    private readonly Lock gate = new();
    private readonly Dictionary<(SessionLease, TKey), Entry> entries = [];

    private sealed class Entry(T value)
    {
        public readonly T Value = value;
        public int Readers;
        public CancellationTokenRegistration Registration;
    }

    public sealed class Subscription(T value, Action release) : IDisposable
    {
        private Action? remaining = release;
        public T Value => value;
        public void Dispose() => Interlocked.Exchange(ref remaining, null)?.Invoke();
    }

    public Subscription Acquire(SessionLease lease, TKey key, Func<CancellationToken, T> create)
    {
        var id = (lease, key);
        lock (gate)
        {
            lease.ThrowIfExpired();
            if (!entries.TryGetValue(id, out var entry))
            {
                entry = new(create(lease.Lifetime));
                entries.Add(id, entry);
                entry.Registration = lease.Lifetime.Register(() => Release(true));
                lease.ThrowIfExpired();
            }
            entry.Readers++;
            return new(entry.Value, () => Release(false));

            void Release(bool expired)
            {
                lock (gate)
                {
                    if (entries.GetValueOrDefault(id) != entry || (!expired && --entry.Readers > 0)) return;
                    entries.Remove(id);
                }
                entry.Registration.Unregister();
                entry.Value.Dispose();
            }
        }
    }
}
