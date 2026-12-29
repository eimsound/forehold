using System.Text.Json.Nodes;

namespace Forehold.Service;

internal static class RequestFields
{
    public static string[]? Strings(this JsonObject request, string key)
    {
        if (!request.TryGetPropertyValue(key, out var node)) return null;
        if (node is not JsonArray values) throw new Failure(400);
        return values.Select(item => item is JsonValue v && v.TryGetValue<string>(out var text)
            ? text : throw new Failure(400)).ToArray();
    }
}
