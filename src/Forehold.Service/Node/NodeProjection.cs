using Forehold.Connections;
using Forehold.Application;
using Forehold.Nodes;

namespace Forehold.Service;

internal sealed class NodeProjection(CancellationToken token)
{
    // Match desktop inventory limits and bound aggregate text before JSON encoding.
    int remaining = 32_000_000;

    bool Field(string? text)
    {
        if (text == null) return true;
        if (text.Length > 2048 || (remaining -= text.Length + 8) < 0) throw new Failure(413);
        return text.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or '+' or ':' or '/' or '[' or ']') &&
            !text.Contains("://", StringComparison.Ordinal);
    }

    bool Image(string text)
    {
        int at = text.IndexOf('@');
        if (at < 0) return Field(text);
        // Only digest references can contain '@'. Never pass registry userinfo.
        var digest = text.AsSpan(at + 1);
        int colon = digest.IndexOf(':');
        return colon > 0 && digest[..colon] is ("sha256" or "sha384" or "sha512") &&
            colon + 1 < digest.Length && digest[(colon + 1)..].IndexOfAnyExcept(
            "0123456789abcdefABCDEF") < 0 && Field(text[..at]) && Field(text[(at + 1)..]);
    }

    bool Id(string value) => value.Length != 0 && Field(value);

    Read<IReadOnlyList<T>> Rows<T>(Read<IReadOnlyList<T>> read, Func<T, bool> valid)
    {
        if (read.Value == null) return read;
        if (read.Value.Count > 100_000) throw new Failure(413);
        foreach (var item in read.Value)
        {
            token.ThrowIfCancellationRequested();
            if (!valid(item)) return new(ReadState.InvalidResponse);
        }
        return read;
    }

    Read<IReadOnlyList<Condition>> Conditions(Read<IReadOnlyList<Condition>> read)
    {
        var rows = Rows(read, c => Field(c.Type));
        if (rows.Value == null) return rows;
        foreach (var c in rows.Value)
            if ((remaining -= c.Reason.Length + c.Message.Length) < 0) throw new Failure(413);
        return rows;
    }

    public async Task<NodeSnapshot> Snapshot(Profile target, NodeSession node)
    {
        if (ServerProfiles.Kind(target) == "node")
        {
            var version = await node.VersionAsync(token);
            if (version.Value is { } v && !(Field(v.Name) && Field(v.Version) && Field(v.ApiVersion)))
                version = new(ReadState.InvalidResponse);
            return new(Cri: new(version, Conditions(await node.StatusAsync(token)),
                Rows(await node.SandboxesAsync(token), s => Id(s.Id) && Field(s.PodUid) && Field(s.Namespace) && Field(s.Name)),
                Rows(await node.ContainersAsync(token), c => Id(c.Id) && Field(c.SandboxId) && Field(c.Name) && Image(c.ImageRef)),
                Rows(await node.ImagesAsync(token), i => i.Tags.Length + i.Digests.Length <= 4096 &&
                    Image(i.Id) && i.Tags.All(Image) && i.Digests.All(Image)),
                Rows(await node.StatsAsync(token), u => Id(u.Id))));
        }
        if (string.IsNullOrEmpty(target.PreferredNamespace))
            return new(Namespaces: Rows(await node.NamespacesAsync(token), Id));

        var inventory = await node.InventoryAsync(target.PreferredNamespace, token);
        if (inventory.Namespace != target.PreferredNamespace) throw new Failure(403);
        return new(Inventory: new(target.PreferredNamespace,
            Rows(inventory.Containers, c => Id(c.Id) && Image(c.Image) && Field(c.Runtime)),
            Rows(inventory.Tasks, t => Id(t.ContainerId) && Field(t.Id)),
            Rows(inventory.Images, i => Image(i.Name) && Field(i.Digest))));
    }
}
