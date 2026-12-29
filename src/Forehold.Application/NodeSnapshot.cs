using System.Text.Json.Serialization;
using Forehold.Nodes;

namespace Forehold.Application;

// Exactly one branch is populated. Preserve per-call failure states, null samples
// and full 64-bit counters through the managed browser serializer.
public sealed record NodeSnapshot(CriSnapshot? Cri = null, Read<IReadOnlyList<string>>? Namespaces = null,
    Inventory? Inventory = null);

public sealed record CriSnapshot(Read<Engine> Version, Read<IReadOnlyList<Condition>> Conditions,
    Read<IReadOnlyList<Sandbox>> Sandboxes, Read<IReadOnlyList<Instance>> Containers,
    Read<IReadOnlyList<NodeImage>> Images, Read<IReadOnlyList<Usage>> Stats);

[JsonSourceGenerationOptions(UseStringEnumConverter = true)]
[JsonSerializable(typeof(NodeSnapshot))]
[JsonSerializable(typeof(Read<Detail>), TypeInfoPropertyName = "ReadDetail")]
public partial class NodeJson : JsonSerializerContext;
