using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Forehold.Runtime;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace Forehold.Desktop;

// An observation about one cached selection, never an input to a Compose binding.
internal static class ProjectCheck
{
    internal const int MaxBytes = 256 * 1024;
    internal static readonly UTF8Encoding Utf8 = new(false, true);
    internal enum Finding { SameText, Different, NotLocal, NotObserved, Unknown, Ambiguous, OneOff }
    internal sealed record Line(string? Service, string? Local, string? Observed, Finding Result,
        int Members, int UncertainRoles);
    internal sealed record Pin(string Digest, int Shared, int Local, int Differences, int Missing,
        int Unresolved, int OneOffs);
    internal sealed record Review(Pin Summary, Line[] Lines, bool Incomplete);

    internal static async Task<(string Text, Review Review)> Read(Stream input, ResourceRow project,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var bytes = new byte[MaxBytes + 1];
        int count = await input.ReadAtLeastAsync(bytes, bytes.Length, false, token);
        if (count > MaxBytes) throw new InvalidDataException();
        try
        {
            token.ThrowIfCancellationRequested();
            string text = Utf8.GetString(bytes, 0, count);
            if (text.StartsWith('\uFEFF')) text = text[1..];
            Validate(text);
            var digest = Convert.ToHexString(SHA256.HashData(bytes.AsSpan(0, count)));
            return (text, new Reader(text, token).Compare(project, digest));
        }
        catch (OperationCanceledException) { throw; }
        catch (TimeoutException) { throw; }
        // Parser errors may contain excerpts of unrelated fields.
        catch (Exception e) when (e is YamlException or ArgumentException or FormatException or OverflowException)
        {
            throw new InvalidDataException();
        }
    }

    static void Validate(string text)
    {
        int column = 0, lines = 1;
        foreach (char c in text)
        {
            if (c is '\r' or '\n' or '\u2028' or '\u2029')
            {
                column = 0;
                if (++lines > 16384) throw new InvalidDataException();
            }
            else if (++column > 4096 || char.IsControl(c) && c != '\t' ||
                     char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format)
                throw new InvalidDataException();
        }
    }

    static string? Service(string? value) =>
        ComposeLabels.Name(value);

    static string? Image(string? value)
    {
        if (value is not { Length: > 0 and <= 512 } || !char.IsAsciiLetterOrDigit(value[0]) ||
            !value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or '/' or ':' or '@') ||
            value.Contains("//", StringComparison.Ordinal)) return null;
        var at = value.IndexOf('@');
        if (at >= 0 && (!value.AsSpan(at).StartsWith("@sha256:") || value.Length != at + 72 ||
            !value[(at + 8)..].All(char.IsAsciiHexDigit))) return null;
        return value;
    }

    sealed class Definition
    {
        internal bool Duplicate, Indirect;
        internal string? Image;
    }

    sealed class Observations
    {
        internal int Count, Uncertain;
        internal string? First, Second;
        internal bool MissingImage, More;
        internal void Add(string? image, bool uncertain)
        {
            Count++;
            if (uncertain) Uncertain++;
            if (image == null) MissingImage = true;
            else if (First == null) First = image;
            else if (image != First)
            {
                if (Second == null) Second = image;
                else if (Second != image) More = true;
            }
        }
        internal string? Display => Second == null ? First : $"{First} · {Second}{(More ? " …" : "")}";
    }

    // Walk the three relevant mapping levels only. Consume skipped subtrees without
    // constructing a representation graph, resolving references or loading includes.
    sealed class Reader(string text, CancellationToken token)
    {
        readonly Parser parser = new(new StringReader(text));
        readonly Stopwatch clock = Stopwatch.StartNew();
        readonly Dictionary<string, Definition> local = new(StringComparer.Ordinal);
        int events, depth;
        bool incomplete, duplicateRoot;

        void Check()
        {
            token.ThrowIfCancellationRequested();
            if (clock.ElapsedMilliseconds > 1500) throw new TimeoutException();
        }

        ParsingEvent Next()
        {
            Check();
            if (++events > 65536 || !parser.MoveNext()) throw new InvalidDataException();
            var item = parser.Current!;
            if (item is MappingStart or SequenceStart)
            {
                if (++depth > 32) throw new InvalidDataException();
            }
            else if (item is MappingEnd or SequenceEnd) depth--;
            return item;
        }

        void Skip(ParsingEvent item)
        {
            if (item is not (MappingStart or SequenceStart)) return;
            int level = depth;
            while (depth >= level) Next();
        }

        static string? Literal(ParsingEvent item) =>
            item is Scalar { Tag.IsEmpty: true, Anchor.IsEmpty: true } scalar ? scalar.Value : null;

        static string? ImageField(ParsingEvent value)
        {
            if (value is Scalar { Style: ScalarStyle.Plain } plain &&
                (plain.Value.Equals("null", StringComparison.OrdinalIgnoreCase) ||
                 bool.TryParse(plain.Value, out _) || plain.Value.All(char.IsAsciiDigit))) return null;
            return Image(Literal(value));
        }

        void Fields(Action<string?, ParsingEvent> visit)
        {
            while (Next() is not MappingEnd and var key)
            {
                Skip(key);
                visit(Literal(key), Next());
            }
        }

        void ReadService(string? key, ParsingEvent value)
        {
            if (Service(key) is not { } name || name.StartsWith("x-", StringComparison.Ordinal))
            {
                incomplete = true;
                Skip(value);
                return;
            }
            var entry = new Definition();
            if (!local.TryAdd(name, entry))
            {
                local[name].Duplicate = true;
                Skip(value);
                return;
            }
            if (value is not MappingStart { Tag.IsEmpty: true, Anchor.IsEmpty: true })
            {
                Skip(value);
                return;
            }
            bool image = false;
            Fields((field, node) =>
            {
                if (field is null or "<<" or "extends" || field.StartsWith("x-", StringComparison.Ordinal))
                    entry.Indirect = true;
                if (field == "image")
                {
                    if (image) entry.Duplicate = true;
                    image = true;
                    entry.Image = ImageField(node);
                }
                Skip(node);
            });
        }

        void Parse()
        {
            if (Next() is not StreamStart || Next() is not DocumentStart || Next() is not MappingStart root)
                throw new InvalidDataException();
            incomplete = !root.Tag.IsEmpty || !root.Anchor.IsEmpty;
            bool services = false;
            Fields((key, value) =>
            {
                if (key == "services")
                {
                    if (services) duplicateRoot = true;
                    services = true;
                    if (value is MappingStart map)
                    {
                        incomplete |= !map.Tag.IsEmpty || !map.Anchor.IsEmpty;
                        Fields(ReadService);
                        return;
                    }
                    if (value is not AnchorAlias) throw new InvalidDataException();
                    incomplete = true;
                }
                else if (key is null or "include" or "<<") incomplete = true;
                Skip(value);
            });
            if ((!services && !incomplete) || Next() is not DocumentEnd || Next() is not StreamEnd)
                throw new InvalidDataException();
        }

        internal Review Compare(ResourceRow project, string digest)
        {
            Parse();
            var groups = new Dictionary<(string? Name, bool Once), Observations>();
            foreach (var member in project.Members ?? [])
            {
                Check();
                var row = member.Container;
                var key = (row?.Project == project.Id ? Service(row?.Service) : null, row?.OneOff == true);
                if (!groups.TryGetValue(key, out var seen)) groups.Add(key, seen = new());
                seen.Add(Image(row?.Image), row?.OneOff == null);
            }
            int shared = 0, different = 0, missing = 0, unresolved = 0, once = 0;
            var lines = new List<Line>();
            foreach (var name in local.Keys)
            {
                Check();
                if (!groups.ContainsKey((name, false))) groups.Add((name, false), new());
            }
            foreach (var ((name, oneOff), seen) in groups)
            {
                Check();
                var entry = name == null || oneOff ? null : local.GetValueOrDefault(name);
                var image = incomplete || duplicateRoot || entry is not { Duplicate: false, Indirect: false }
                    ? null : entry.Image;
                var result = (name, entry, seen) switch
                {
                    _ when oneOff => Finding.OneOff,
                    (null, _, _) => Finding.Unknown,
                    _ when duplicateRoot || entry?.Duplicate == true || seen.Second != null => Finding.Ambiguous,
                    _ when incomplete => Finding.Unknown,
                    (_, null, _) => Finding.NotLocal,
                    (_, _, { Count: 0 }) => Finding.NotObserved,
                    _ when image == null || seen.MissingImage => Finding.Unknown,
                    _ when image != seen.First => Finding.Different,
                    _ when seen.Uncertain > 0 => Finding.Unknown,
                    _ => Finding.SameText
                };
                if (oneOff) once += seen.Count;
                else
                {
                    if (entry != null && seen.Count > 0) shared++;
                    if (result == Finding.Different) different++;
                    if (result is Finding.NotLocal or Finding.NotObserved) missing++;
                    if (result is Finding.Unknown or Finding.Ambiguous || seen.Uncertain > 0) unresolved++;
                }
                lines.Add(new(name, image, seen.Display, result, seen.Count, seen.Uncertain));
            }
            Check();
            return new(new(digest, shared, local.Count, different, missing, unresolved, once),
                lines.ToArray(), incomplete || duplicateRoot);
        }
    }
}
