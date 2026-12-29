using Forehold.Nodes;
using Forehold.Connections;

namespace Forehold.Application;

public sealed class NodeSession
{
    readonly Connection connection;
    readonly NodeReader reader;
    internal NodeSession(Connection connection, NodeReader reader) => (this.connection, this.reader) = (connection, reader);
    public SessionLease Lease => connection.Lease;
    public Task<Read<Engine>> VersionAsync(CancellationToken token = default) => connection.ReadNode("version", reader.VersionAsync, token);
    public Task<Read<IReadOnlyList<Condition>>> StatusAsync(CancellationToken token = default) => connection.ReadNode("status", reader.StatusAsync, token);
    public Task<Read<IReadOnlyList<Sandbox>>> SandboxesAsync(CancellationToken token = default) => connection.ReadNode("sandboxes", reader.SandboxesAsync, token);
    public Task<Read<IReadOnlyList<Instance>>> ContainersAsync(CancellationToken token = default) => connection.ReadNode("containers", reader.ContainersAsync, token);
    public Task<Read<Detail>> ContainerAsync(string id, CancellationToken token = default) => connection.ReadNode("container " + id, ct => reader.ContainerStatusAsync(id, ct), token);
    public Task<Read<IReadOnlyList<Usage>>> StatsAsync(CancellationToken token = default) => connection.ReadNode("stats", reader.ContainerStatsAsync, token);
    public Task<Read<IReadOnlyList<NodeImage>>> ImagesAsync(CancellationToken token = default) => connection.ReadNode("images", reader.ImagesAsync, token);
    public Task<Read<IReadOnlyList<string>>> NamespacesAsync(CancellationToken token = default) => connection.ReadNode("namespaces", reader.NamespacesAsync, token);
    public Task<Inventory> InventoryAsync(string ns, CancellationToken token = default) => connection.Run("inventory " + ns, ct => reader.InventoryAsync(ns, ct), token);
}

public sealed class CliSession
{
    readonly Connection connection;
    readonly Projects.Projects projects;
    internal CliSession(Connection connection, Projects.Cli? fixture)
    {
        this.connection = connection;
        projects = new(Lease.Generation, Lease.Lifetime, cli: fixture);
    }
    public SessionLease Lease => connection.Lease;
    public Task<Projects.Result<Projects.Snapshot>> AppleAsync(CancellationToken token = default) => Lease.Profile.Target != null ? throw new ArgumentException("Apple executable required") :
        connection.Run("apple", ct => projects.AppleAsync(Lease.Endpoint, ct), token);
    public Task<Projects.Result<Projects.Snapshot>> NerdctlAsync(string executable, string ns, CancellationToken token = default) =>
        connection.Run("nerdctl", ct => projects.NerdctlAsync(executable, Lease.Endpoint,
            Lease.Profile.Context is null || Lease.Profile.Context == ns ? ns : throw new ArgumentException("Namespace mismatch"), ct), token);
}
