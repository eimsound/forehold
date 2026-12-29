using Forehold.Application;
using Forehold.Nodes;
using CliState = Forehold.Projects.State;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    internal sealed partial class NativeSnapshot
    {
        internal static async Task<NativeSnapshot> CriAsync(NodeSession node, CancellationToken token)
        {
            var version = await node.VersionAsync(token);
            var status = await node.StatusAsync(token);
            var sandboxes = await node.SandboxesAsync(token);
            var containers = await node.ContainersAsync(token);
            var images = await node.ImagesAsync(token);
            var stats = await node.StatsAsync(token);
            return Cri(version, status, sandboxes, containers, images, stats);
        }

        internal static NativeSnapshot Cli(Projects.Result<Projects.Snapshot> result, Guid generation, bool nerdctl)
        {
            if (generation != result.Generation) throw new OperationCanceledException();
            if (result.State != CliState.Ready || result.Value == null)
                return new(new NativeTable(Sheet.Containers, result.State switch
                {
                    CliState.Unsupported => ReadState.Unsupported,
                    CliState.Unavailable => ReadState.Unavailable,
                    CliState.Cancelled => ReadState.TimedOut,
                    CliState.TrustRequired => ReadState.Denied,
                    _ => ReadState.InvalidResponse
                }, [], result.State));
            var members = result.Value.Instances;
            if (members.Length > Inventory.Limit) throw new InventoryTooLargeException();
            var containers = new NativeTable(Sheet.Containers, ReadState.Available,
                members.Select(m => new Observation(m, m.Id, m.Service, m.Id, m.Status, m.Health)).ToArray());
            if (!nerdctl) return new(containers);
            var groups = members.Where(m => !string.IsNullOrWhiteSpace(m.Project))
                .GroupBy(m => (m.Project, m.Service))
                .OrderBy(g => g.Key.Project, StringComparer.Ordinal).ThenBy(g => g.Key.Service, StringComparer.Ordinal)
                .Select(g => new Observation(g.ToArray(), g.Key.Project!, g.Key.Service, metric: g.Count().ToString()));
            return new(containers, new(Sheet.Projects, ReadState.Available, groups.ToArray()));
        }
    }
}
