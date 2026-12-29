using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Forehold.Clusters;
using Forehold.Connections;
using Forehold.Diagnostics;
using Forehold.Runtime;

namespace Forehold.Application;

[JsonSerializable(typeof(Profile))]
[JsonSerializable(typeof(Profile[]))]
[JsonSerializable(typeof(ContainerItem[]))]
[JsonSerializable(typeof(ImageInfo[]))]
[JsonSerializable(typeof(NetworkInfo[]))]
[JsonSerializable(typeof(VolumeInfo[]))]
[JsonSerializable(typeof(PodInfo[]))]
[JsonSerializable(typeof(Overview))]
[JsonSerializable(typeof(Runtime.Metrics))]
[JsonSerializable(typeof(LogEntry[]))]
public partial class WorkspaceJson : JsonSerializerContext;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(CreateOptions))]
public partial class OptionsJson : JsonSerializerContext;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(Projects.Binding))]
[JsonSerializable(typeof(Projects.DeploymentPreview))]
[JsonSerializable(typeof(Projects.DeploymentOutcome))]
public partial class ComposeJson : JsonSerializerContext;

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(Row[]))]
[JsonSerializable(typeof(WatchBatch))]
internal partial class KubeWireJson : JsonSerializerContext;

public static class KubeWire
{
    public static JsonTypeInfo<Row> Row { get; }
    public static JsonTypeInfo<Row[]> Rows { get; }
    public static JsonTypeInfo<WatchBatch> Batch { get; }

    static KubeWire()
    {
        // Populate collections throughout the resource graph.
        var options = new JsonSerializerOptions
        {
            PreferredObjectCreationHandling = JsonObjectCreationHandling.Populate,
            TypeInfoResolver = KubeWireJson.Default.WithAddedModifier(PreservePresence)
        };
        options.MakeReadOnly();
        Row = (JsonTypeInfo<Row>)options.GetTypeInfo(typeof(Row));
        Rows = (JsonTypeInfo<Row[]>)options.GetTypeInfo(typeof(Row[]));
        Batch = (JsonTypeInfo<WatchBatch>)options.GetTypeInfo(typeof(WatchBatch));
    }

    // Setting an absent optional field to its default would change HasX on receipt.
    static void PreservePresence(JsonTypeInfo type)
    {
        foreach (var flag in type.Properties.Where(p => p.Name.StartsWith("Has", StringComparison.Ordinal)))
        {
            var field = type.Properties.SingleOrDefault(p => p.Name == flag.Name[3..]);
            if (field == null) continue;
            field.ShouldSerialize = (obj, _) => (bool)flag.Get!(obj)!;
            flag.ShouldSerialize = (_, _) => false;
        }
    }
}
