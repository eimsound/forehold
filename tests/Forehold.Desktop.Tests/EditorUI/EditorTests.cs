using Fuju;
using Fuju.Editor;
using Fuju.Testing;
using Xunit;

namespace Forehold.Desktop.Tests;

public sealed class EditorTests
{
    [Fact]
    public void LargeDocument()
    {
        var source = new CodeDocument(string.Concat(Enumerable.Repeat("# comment\n", 100_000)));
        using var ui = UITest.Mount(() => Fuju.Editor.EditorUI.CodeEditor(source).Language(SyntaxLanguage.Yaml).TabSize(2).Grow().TestId("code"));
        ui.Type("code", "ABC");
        Assert.Equal(100_001, source.LineCount);
        Assert.True(source.CanUndo);
        ui.PressShortcut('z');
        Assert.False(source.CanUndo);
    }

    [Fact]
    public void EqualLengthEditsAndUndoAcrossRopeBlocks()
    {
        var saved = string.Concat(Enumerable.Repeat("# 开发\n", 40_000));
        var source = new CodeDocument(saved);
        Assert.False(LocalYaml.Different(source, saved));
        source.Replace(source.Length - 2, source.Length - 1, "者");
        Assert.True(LocalYaml.Different(source, saved));
        source.Undo();
        Assert.False(LocalYaml.Different(source, saved));
    }

    [Theory]
    [InlineData("a: 🙂\nkey: @bad", 11, 12)]
    [InlineData("x: \t@bad", 4, 5)]
    [InlineData("詩: [🙂, }", 8, 9)]
    [InlineData("a: [\n", 5, 5)]
    public void SyntaxRangesUseUtf16Offsets(string source, int start, int end)
    {
        var issue = LocalYaml.Inspect(source, default)!.Value;
        Assert.Equal((start, end), (issue.Start, issue.End));
        Assert.Equal(Fuju.Accessibility.TextAnnotationKind.Error, issue.Kind);
        var document = new CodeDocument(source);
        Assert.True(document.TrySetDiagnostics(LocalYaml.DiagnosticsSource, document.Version, [issue]));
        Assert.DoesNotContain("@bad", issue.Note);
    }

    [Fact]
    public void DiffCharacterLimit()
    {
        Assert.True(LocalYaml.Fits(new string('x', LocalYaml.MaxChars)));
        Assert.False(LocalYaml.Fits(new string('x', LocalYaml.MaxChars + 1)));
    }
}
