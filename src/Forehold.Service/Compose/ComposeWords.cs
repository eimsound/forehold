using System.Text.Json;
using System.Text.Json.Serialization;
using Forehold.Desktop.Manifests;

namespace Forehold.Service;

[JsonSerializable(typeof(ComposeReviewLabels))]
[JsonSourceGenerationOptions(RespectNullableAnnotations = true)]
internal partial class ComposeLabelsJson : JsonSerializerContext;

internal static class ComposeWords
{
    internal static ComposeReviewLabels For(bool chinese) => chinese ? Chinese : English;

    static readonly ComposeReviewLabels English = Read("en"), Chinese = Read("zh-Hans");

    static ComposeReviewLabels Read(string language)
    {
        using var stream = typeof(ComposeWords).Assembly.GetManifestResourceStream($"Compose.{language}.json")!;
        return JsonSerializer.Deserialize(stream, ComposeLabelsJson.Default.ComposeReviewLabels)!;
    }
}
