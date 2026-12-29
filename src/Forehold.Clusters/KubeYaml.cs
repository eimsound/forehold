using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace Forehold.Clusters;

// Consume one bounded event stream. Avoid object deserialization, tag constructors and alias expansion.
internal static class KubeYaml
{
    internal static JsonNode Parse(string text, bool config = false)
    {
        if (text.AsSpan().TrimStart().StartsWith("{"))
        {
            try { return JsonNode.Parse(text, documentOptions: new() { AllowDuplicateProperties = false })!; }
            catch (JsonException) { /* flow-style YAML */ }
        }
        var parser = new Parser(new StringReader(text));
        parser.Consume<StreamStart>();
        parser.Consume<DocumentStart>();
        int budget = 200000;
        JsonNode? Read(int depth)
        {
            if (--budget < 0 || depth > 64) throw new KubeError(State.Limit, "YAML nesting or event limit exceeded");
            if (parser.TryConsume<MappingStart>(out _))
            {
                JsonObject map = [];
                while (!parser.TryConsume<MappingEnd>(out _))
                {
                    string key = parser.Consume<Scalar>().Value;
                    map.Add(key, Read(depth + 1));
                }
                return map;
            }
            if (parser.TryConsume<SequenceStart>(out _))
            {
                JsonArray list = [];
                while (!parser.TryConsume<SequenceEnd>(out _)) list.Add(Read(depth + 1));
                return list;
            }
            var scalar = parser.Consume<Scalar>();
            string value = scalar.Value;
            if (scalar.Style != ScalarStyle.Plain || scalar.Tag.ToString() == "tag:yaml.org,2002:str") return value;
            if (value is "" or "null" or "Null" or "NULL" or "~") return null;
            if (config) return value;
            if (bool.TryParse(value, out var flag)) return flag;
            // Keep JSON numbers in their original precision, including exponents
            // outside the decimal range. Fall back for YAML forms such as +1 or .5.
            if ((char.IsAsciiDigit(value[0]) || value[0] == '-') &&
                !value.AsSpan().ContainsAnyExcept("0123456789.eE+-"))
            {
                try { return JsonNode.Parse(value); }
                catch (JsonException) { }
            }
            if (decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)) return number;
            return value;
        }
        var root = Read(0);
        parser.Consume<DocumentEnd>();
        parser.Consume<StreamEnd>();
        return root as JsonObject ?? throw new InvalidDataException("Expected a YAML mapping");
    }

    internal static void StripServerFields(JsonNode obj)
    {
        obj.AsObject().Remove("status");
        (obj["metadata"] as JsonObject)?.Remove("managedFields");
    }

    // Only called on private HTTP response objects, never on projected detail data.
    internal static string Manifest(JsonNode obj)
    {
        StripServerFields(obj);
        using var writer = new StringWriter(CultureInfo.InvariantCulture);
        var emitter = new Emitter(writer, EmitterSettings.Default.WithNewLine("\n"));
        emitter.Emit(new StreamStart());
        emitter.Emit(new DocumentStart());
        Write(obj);
        emitter.Emit(new DocumentEnd(true));
        emitter.Emit(new StreamEnd());
        return writer.ToString();

        void Write(JsonNode? node)
        {
            switch (node)
            {
                case JsonObject map:
                    emitter.Emit(new MappingStart(null, null, true, MappingStyle.Block));
                    foreach (var (key, value) in map)
                    {
                        WriteString(key);
                        Write(value);
                    }
                    emitter.Emit(new MappingEnd());
                    break;
                case JsonArray list:
                    emitter.Emit(new SequenceStart(null, null, true, SequenceStyle.Block));
                    foreach (var item in list) Write(item);
                    emitter.Emit(new SequenceEnd());
                    break;
                case JsonValue scalar when scalar.GetValueKind() == JsonValueKind.String:
                    WriteString(scalar.GetValue<string>());
                    break;
                default:
                    emitter.Emit(new Scalar(node?.ToJsonString() ?? "null"));
                    break;
            }
        }

        void WriteString(string value)
        {
            // Restrict plain scalars to unambiguous words under both YAML 1.1 and 1.2.
            var style = ScalarStyle.DoubleQuoted;
            if (value.Contains('\n') && value.IndexOfAny(['\r', '\u0085', '\u2028', '\u2029']) < 0)
                style = ScalarStyle.Literal;
            else if (value.Length > 0 && char.IsAsciiLetter(value[0]) &&
                value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '/') &&
                value.ToLowerInvariant() is not ("null" or "true" or "false" or "y" or "n" or "yes" or "no" or "on" or "off"))
                style = ScalarStyle.Plain;
            emitter.Emit(new Scalar(null, null, value, style, true, true));
        }
    }
}
