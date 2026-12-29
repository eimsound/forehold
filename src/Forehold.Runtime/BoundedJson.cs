using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Forehold.Runtime;

public sealed class EngineDataLimitException() : IOException("Engine response exceeds data limits");

internal static class BoundedJson
{
    // A byte cap alone still permits millions of empty objects. Check structure
    // as chunks arrive, before asking the generated contract to allocate arrays,
    // dictionaries and strings. Only Docker's volume list has an envelope.
    public static async Task<T?> ReadAsync<T>(HttpContent content, JsonTypeInfo<T> type, CancellationToken ct)
    {
        bool inventory = typeof(T).IsArray || typeof(T) == typeof(VolumeListResponse);
        int limit = inventory ? 64 << 20 : 8 << 20;
        if (content.Headers.ContentLength > limit) throw new EngineDataLimitException();
        await using var stream = await content.ReadAsStreamAsync(ct);
        var buffer = new ArrayBufferWriter<byte>(16384);
        var budget = new Budget(inventory, typeof(T) == typeof(VolumeListResponse) ? 1 : 0,
            typeof(T) == typeof(ImageSummary[]) || typeof(T) == typeof(LibpodImageSummary[]) ? 4096 : 1024);
        var state = new JsonReaderState();
        int start = 0, consumed = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            const int size = 16384;
            int read = await stream.ReadAtLeastAsync(buffer.GetMemory(size)[..size], size, false, ct);
            buffer.Advance(read);
            if (buffer.WrittenCount == read && buffer.WrittenSpan.StartsWith(Encoding.UTF8.Preamble))
                start = consumed = Encoding.UTF8.Preamble.Length;
            bool final = read < size || buffer.WrittenCount == limit;
            if (buffer.WrittenCount == limit && await stream.ReadAsync(new byte[1], ct) != 0)
                throw new EngineDataLimitException();
            // Inspect may contain long opaque strings. Scan those only once.
            if (!inventory && !final) continue;
            var reader = new Utf8JsonReader(buffer.WrittenSpan[consumed..], final, state);
            while (reader.Read()) budget.Check(ref reader);
            consumed += (int)reader.BytesConsumed;
            state = reader.CurrentState;
            if (final) break;
            if (buffer.WrittenCount - consumed > 8192 * 6 + 2) throw new EngineDataLimitException();
        }
        ct.ThrowIfCancellationRequested();
        return JsonSerializer.Deserialize(buffer.WrittenSpan[start..], type);
    }

    sealed class Budget(bool inventory, int rowArrayDepth, int nestedLimit)
    {
        readonly int[] remaining = new int[65];
        int tokens = inventory ? 8_000_000 : 512_000;
        int characters = 32_000_000;

        public void Check(ref Utf8JsonReader reader)
        {
            if (--tokens < 0) throw new EngineDataLimitException();
            if (!inventory) return;
            int depth = reader.CurrentDepth;
            var kind = reader.TokenType;
            if (kind is JsonTokenType.EndObject or JsonTokenType.EndArray) return;
            if (depth > 0 && --remaining[depth] < 0) throw new EngineDataLimitException();
            if (kind == JsonTokenType.StartArray)
                remaining[depth + 1] = depth == rowArrayDepth ? 100_000 : nestedLimit;
            else if (kind == JsonTokenType.StartObject)
                remaining[depth + 1] = 2 * 1024; // property names and values
            else if (kind is JsonTokenType.String or JsonTokenType.PropertyName)
            {
                int length = reader.ValueIsEscaped ? UnescapedLength(ref reader)
                    : Encoding.UTF8.GetCharCount(reader.ValueSpan);
                if (length > 8192 || kind == JsonTokenType.String && (characters -= length) < 0)
                    throw new EngineDataLimitException();
            }
        }

        static int UnescapedLength(ref Utf8JsonReader reader)
        {
            Span<char> value = stackalloc char[8192];
            try { return reader.CopyString(value); }
            catch (ArgumentException) { throw new EngineDataLimitException(); }
        }
    }
}
