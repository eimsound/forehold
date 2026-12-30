using Forehold.Nodes;
using CliState = Forehold.Projects.State;
using Member = Forehold.Projects.Instance;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    internal enum Sheet { Version, Conditions, Sandboxes, Containers, Exited, Images, Metrics, Namespaces, Tasks, Projects }

    // Reference identity distinguishes duplicate display values. No row key is reused after a refresh.
    internal sealed class Observation(object source, string name, string? subtitle = null, string? id = null,
        string? state = null, string? metric = null)
    {
        internal readonly object Source = source;
        internal readonly string Name = name;
        internal readonly string? Subtitle = subtitle, Id = id, State = state, Metric = metric;

        internal bool Matches(string query)
        {
            bool Has(string? value) => value?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;
            return Has(Name) || Has(Subtitle) || Has(Id) || Has(State) || Has(Metric) ||
                State != null && Has(NativeState(State)) || Source switch
            {
                Sandbox s => Has(s.PodUid),
                Instance c => Has(c.ImageRef) || Has(c.SandboxId),
                NodeImage i => i.Tags.Any(Has) || i.Digests.Any(Has),
                Member m => Has(m.Project) || Has(m.Service) || Has(m.Number),
                _ => false
            };
        }
    }

    internal enum NativeField { Name, State, Metric, Id }

    internal sealed record NativeTable(Sheet Kind, ReadState State, Observation[] Rows, CliState? CliFailure = null)
    {
        // Sort the complete filtered snapshot before paging. Never reorder the observations
        // behind palette results, which address the original snapshot by position.
        internal Observation[] Ordered(string query, NativeField[] fields, TableViewSort order, CancellationToken token)
        {
            var rows = Filter(query, token);
            if (order.Count == 0) return rows;
            static ulong? Number(Observation row) => row.Source switch
            {
                Usage u => u.WorkingSetBytes,
                NodeImage image => image.Bytes,
                TaskInfo task => task.Pid,
                Member[] group => (ulong)group.Length,
                _ => null
            };
            var text = StringComparer.OrdinalIgnoreCase;
            return rows.Order(Comparer<Observation>.Create((a, b) =>
            {
                for (int i = 0; i < order.Count; i++)
                {
                    var key = order[i];
                    int result = fields[key.Column] switch
                    {
                        NativeField.Id => text.Compare(a.Id, b.Id),
                        NativeField.State => text.Compare(NativeState(a.State), NativeState(b.State)),
                        NativeField.Metric when Kind == Sheet.Containers => text.Compare(a.Metric, b.Metric),
                        NativeField.Metric => Nullable.Compare(Number(a), Number(b)),
                        _ => text.Compare(a.Name, b.Name)
                    };
                    if (result != 0) return key.Descending ? -result : result;
                }
                return 0;
            })).ToArray();
        }

        internal Observation[] Filter(string query, CancellationToken token)
        {
            if (query == "") return Rows;
            List<Observation> result = [];
            foreach (var row in Rows)
            {
                token.ThrowIfCancellationRequested();
                if (row.Matches(query)) result.Add(row);
            }
            return [.. result];
        }
    }

    internal sealed partial class NativeSnapshot(params NativeTable[] tables)
    {
        internal readonly NativeTable[] Tables = tables;
        internal readonly DateTime At = DateTime.Now;
        internal bool Available => Tables.Any(t => t.State == ReadState.Available);

        static IReadOnlyList<T> Values<T>(Read<IReadOnlyList<T>> read)
        {
            if (read.State != ReadState.Available) return [];
            var values = read.Value ?? throw new InvalidDataException();
            return values.Count <= Inventory.Limit ? values : throw new InventoryTooLargeException();
        }

        static NativeTable Table<T>(Sheet kind, Read<IReadOnlyList<T>> read, Func<T, Observation> map) =>
            new(kind, read.State, Values(read).Select(map).ToArray());

        // Only associate unambiguous, full identifiers within this response set.
        static Dictionary<string, T?> Index<T>(Read<IReadOnlyList<T>> read, Func<T, string> key) where T : class
        {
            Dictionary<string, T?> index = new(StringComparer.Ordinal);
            foreach (var row in Values(read))
            {
                var id = key(row);
                if (!string.IsNullOrWhiteSpace(id) && !index.TryAdd(id, row)) index[id] = null;
            }
            return index;
        }

        internal static NativeSnapshot Cri(Read<Nodes.Engine> version, Read<IReadOnlyList<Condition>> status,
            Read<IReadOnlyList<Sandbox>> sandboxes, Read<IReadOnlyList<Instance>> containers,
            Read<IReadOnlyList<NodeImage>> images, Read<IReadOnlyList<Usage>> stats)
        {
            var pods = Index(sandboxes, p => p.Id);
            var members = Table(Sheet.Containers, containers, c => new(c, c.Name ?? c.Id,
                pods.GetValueOrDefault(c.SandboxId)?.Name ?? c.SandboxId, c.Id, c.State));
            return new(
                new(Sheet.Version, version.State, version.Value is { } v && version.State == ReadState.Available
                    ? [new(v, v.Name, v.Version, v.ApiVersion)] : []),
                Table(Sheet.Conditions, status, c => new(c, c.Type, state: c.Ready ? "Ready" : "NotReady")),
                Table(Sheet.Sandboxes, sandboxes, p => new(p, p.Name ?? p.Id, p.Namespace, p.Id, p.State)),
                members,
                new(Sheet.Exited, members.State, members.Rows.Where(c => c.State == "ContainerExited").ToArray()),
                Table(Sheet.Images, images, i => new(i, i.Tags.FirstOrDefault() ?? i.Id,
                    i.Digests.FirstOrDefault(), i.Id, metric: Inventory.Size(i.Bytes))),
                Table(Sheet.Metrics, stats, u => new(u, u.Id, id: u.Id, metric: Inventory.Size(u.WorkingSetBytes))));
        }

        internal static NativeSnapshot Names(Read<IReadOnlyList<string>> read) =>
            new(Table(Sheet.Namespaces, read, n => new(n, n)));

        internal static NativeSnapshot Containerd(Nodes.Inventory inventory, string scope)
        {
            if (scope != inventory.Namespace) throw new InvalidDataException();
            var tasks = Index(inventory.Tasks, t => t.ContainerId);
            return new(
                Table(Sheet.Containers, inventory.Containers, c => new(c, c.Id, c.Image, c.Id,
                    tasks.GetValueOrDefault(c.Id)?.State)),
                Table(Sheet.Tasks, inventory.Tasks, t => new(t, t.Id, t.ContainerId, t.Id, t.State, t.Pid.ToString())),
                Table(Sheet.Images, inventory.Images, i => new(i, i.Name, id: i.Digest)));
        }
    }
}
