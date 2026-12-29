using System.Collections.Immutable;
using System.Text.Json;
using Forehold.Application;
using Forehold.Clusters;

namespace Forehold.Desktop.Cluster;

public sealed partial class ResourcePage
{
    internal readonly object Series = new();
    internal string Cursor = "";
    readonly Dictionary<(string, string), int>? positions;
    readonly long bytes;

    internal bool Contains(ResourceItem item) => positions == null ? item.Stamp == Stamp :
        Find(item.Namespace, item.Name) == item;

    internal ResourceItem? Find(string ns, string name) =>
        positions?.TryGetValue((ns, name), out int i) == true ? Items[i] : null;

    // Only called on a published delta, which always has an index.
    internal int Position(ResourceItem item) => positions![(item.Namespace, item.Name)];

    // Keep unchanged row references, the list order and the original authority
    // window. Build an index only on the first mutation, then share it across
    // batches until the collection's membership changes.
    internal ResourcePage(ResourcePage previous, ResourceView view, WatchBatch batch, CancellationToken ct)
    {
        if (batch.State != State.Ok || batch.WatchId != previous.WatchId ||
            batch.Cursor.Length is 0 or > 64 || batch.Changes.Count > 256 || !batch.Reset && batch.Changes.Count == 0) throw new InvalidDataException();
        // Count the actual JSON, including raw fields, without retaining a second copy.
        using var writer = new Utf8JsonWriter(Stream.Null);
        long WireSize(Row row)
        {
            writer.Reset();
            JsonSerializer.Serialize(writer, row, KubeWire.Row);
            return writer.BytesCommitted + writer.BytesPending + 1; // array separator
        }

        Series = previous.Series;
        WatchId = previous.WatchId;
        Cursor = batch.Cursor;
        // Only the first chunk carries Reset. Later chunks extend this new index.
        Issues = batch.Reset ? 0 : previous.Issues;
        bytes = batch.Reset ? 0 : previous.bytes;
        var rows = batch.Reset ? ImmutableArray.CreateBuilder<ResourceItem>(batch.Changes.Count) : previous.Items.ToBuilder();
        positions = batch.Reset ? new() : previous.positions;
        if (positions == null)
        {
            positions = new(rows.Count);
            for (int i = 0; i < rows.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var r = rows[i];
                if (!positions.TryAdd((r.Namespace, r.Name), i)) throw new InvalidDataException();
                bytes += WireSize(r.Data);
            }
        }

        bool compact = false;
        foreach (var change in batch.Changes)
        {
            ct.ThrowIfCancellationRequested();
            if (change.Row is not { Name.Length: > 0, Uid.Length: > 0, Revision.Length: > 0 } r ||
                (view.Namespace != ResourceView.All && r.Namespace != view.Namespace) ||
                (view.Type.Namespaced && !ClusterBrowser.IsRelatedScope(r.Namespace)))
                throw new InvalidDataException();
            var key = (r.Namespace, r.Name);
            bool found = positions.TryGetValue(key, out int slot);
            if (found)
            {
                var old = rows[slot];
                if (change.Deleted && old.Uid != r.Uid) continue;
                if (!change.Deleted && old.Uid == r.Uid && old.Revision == r.Revision) continue;
                bytes -= WireSize(old.Data);
                if (old.HasIssue) Issues--;
            }
            else if (change.Deleted) continue;

            if ((!found || change.Deleted) && positions == previous.positions) positions = new(positions);
            if (change.Deleted)
            {
                positions.Remove(key);
                rows[slot] = null!;
                compact = true;
                continue;
            }
            bytes += WireSize(r);
            if (bytes > 32 * 1024 * 1024 || !found && positions.Count >= 32768)
                throw new InvalidDataException();
            var item = new ResourceItem(view.Type, r, Stamp);
            if (item.HasIssue) Issues++;
            if (found) rows[slot] = item;
            else
            {
                positions.Add(key, rows.Count);
                rows.Add(item);
            }
        }
        if (compact)
        {
            rows.RemoveAll(row => row == null);
            for (int i = 0; i < rows.Count; ++i) positions[(rows[i].Namespace, rows[i].Name)] = i;
        }
        Items = rows.DrainToImmutable();
    }
}
