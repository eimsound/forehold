using Forehold.Desktop.Manifests;
using Fuju.Accessibility;
using Fuju.Editor;
using YamlDotNet.Core;

namespace Forehold.Desktop;

internal static class LocalYaml
{
    // Equality on undo (including undo across a save), without materializing the rope on each edit.
    internal static bool Different(CodeDocument draft, string saved, int editStart = 0)
    {
        if (draft.Length != saved.Length) return true;
        // An equal-length replacement near the end usually differs right at the edit.
        if (editStart < saved.Length && draft[editStart] != saved[editStart]) return true;
        Span<char> buffer = stackalloc char[1024];
        for (int i = 0; i < saved.Length; i += buffer.Length)
        {
            var part = buffer[..Math.Min(buffer.Length, saved.Length - i)];
            draft.CopyTo(i, part);
            if (!part.SequenceEqual(saved.AsSpan(i, part.Length))) return true;
        }
        return false;
    }

    internal const string DiagnosticsSource = "YamlDotNet";

    // Parse syntax events only. Never construct objects, resolve aliases or interpolate external inputs.
    internal static TextAnnotation? Inspect(string source, CancellationToken token)
    {
        if (source.Length > ComposeDocument.MaxBytes) throw new InvalidDataException();
        using var input = new StringReader(source);
        var parser = new Parser(input);
        try
        {
            while (parser.MoveNext()) token.ThrowIfCancellationRequested();
            return null;
        }
        catch (YamlException e)
        {
            // Parser marks index the same LF-normalized UTF-16 snapshot as CodeDocument.
            // Mark the offending scalar for point errors and leave EOF as an empty range.
            int start = (int)Math.Clamp(e.Start.Index, 0, source.Length);
            if (start > 0 && start < source.Length && char.IsSurrogatePair(source, start - 1)) start--;
            int end = (int)Math.Clamp(e.End.Index, start, source.Length);
            if (end == start && end < source.Length) end++;
            if (end > 0 && end < source.Length && char.IsSurrogatePair(source, end - 1)) end++;
            return new(start, end, TextAnnotationKind.Error, Words.SyntaxError(e.Start.Line, e.Start.Column));
        }
    }

    internal const int MaxChars = 120_000, MaxLines = 2_000;
    internal static bool Fits(string text) => text.Length <= MaxChars && text.AsSpan().Count('\n') < MaxLines;
}
