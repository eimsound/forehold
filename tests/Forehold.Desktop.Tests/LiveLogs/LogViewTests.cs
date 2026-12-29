using Fuju;
using Fuju.Terminal;
using Fuju.Testing;
using Xunit;

namespace Forehold.Desktop.Tests.LiveLogs;

[Collection(nameof(DesktopScreenshotCollection))]
public sealed class LogViewTests
{
    static UITest Mount(params string[] lines) =>
        UITest.Mount(() => new LogView(new LogSnapshot(lines.Length, i => lines[i], false)), new Size(180, 240));

    [Fact]
    public void FilterReadsTerminalTextAndClearsTheOldSelection()
    {
        using var ui = Mount("er\e[31mror\e[0m 1", "error\rready", "ERROR 2");
        var log = ui.Find<LogView>();
        log.Selection.SelectAll();
        log.Search("Error", onlyMatches: true);
        ui.RunAnimations();
        Assert.False(log.Selection.HasSelection);
        Assert.Equal(2, ui.Find<ListNode>().Count);
        log.Selection.SelectAll();
        Assert.Equal("error 1\nERROR 2", log.Selection.GetText());
    }

    [Fact]
    public void SearchMarksTheDisplayedCellsAndWrapsInBothDirections()
    {
        // A carriage return overwrites the first row at the search width and the last row here.
        using var ui = Mount(new string('x', 96) + "\rOK ok");
        var log = ui.Find<LogView>();
        log.Search("ok", onlyMatches: false);
        ui.RunAnimations();
        Assert.Equal(2, log.MatchCount);
        Assert.Null(log.CurrentMatch);
        IReadOnlyList<TerminalRow> Rows() => ui.Find<TerminalRowsNode>().Rows;
        Assert.True(Rows().Count > 1);
        Assert.Equal(TerminalTextStyle.None, Rows()[0].GetAttributes(0).Style);
        Assert.Equal(TerminalTextStyle.Inverse, Rows()[^1].GetAttributes(0).Style);
        Assert.Equal(TerminalTextStyle.Inverse, Rows()[^1].GetAttributes(4).Style);

        log.FindPrevious();
        ui.RunUntilIdle();
        Assert.False(log.IsFollowing);
        Assert.Equal(1, log.CurrentMatch);
        Assert.Equal(TerminalUnderline.Double, Rows()[^1].GetAttributes(3).Underline);
        log.FindNext();
        ui.RunUntilIdle();
        Assert.Equal(0, log.CurrentMatch);
        Assert.Equal(TerminalUnderline.Double, Rows()[^1].GetAttributes(0).Underline);
        Assert.Equal(TerminalUnderline.None, Rows()[^1].GetAttributes(3).Underline);
    }

    [Fact]
    public void DenseMatchesInvertEveryHitAndUnderlineOnlyTheLastAcrossAWrap()
    {
        var lines = new LiveLogRing();
        const int repeats = 4096;
        string prefix = string.Concat(Enumerable.Repeat("hit.hitHIT.", repeats));
        lines.Append(prefix);
        using var ui = UITest.Mount(() => new LogView(lines), new Size(900, 240));
        var log = ui.Find<LogView>();
        int columns = ui.Find<TerminalRowsNode>().Rows[0].Columns;
        // Put the last hit's first character in the final column, adjacent to another hit.
        string text = prefix.PadRight((prefix.Length / columns + 2) * columns - 4, '.') + "hithit";
        lines.Clear();
        lines.Append(text);
        log.Refresh();
        log.Search("hit", onlyMatches: false);
        ui.RunAnimations();
        Assert.Equal(repeats * 3 + 2, log.MatchCount);
        log.FindPrevious();
        ui.RunUntilIdle();
        Assert.Equal(log.MatchCount - 1, log.CurrentMatch);
        var rows = ui.Find<TerminalRowsNode>().Rows;
        Assert.True(rows[^1].IsContinuation);
        Assert.Equal("it", rows[^1].ToString());
        for (int i = 0; i < text.Length; i++)
        {
            var cell = rows[i / columns].GetAttributes(i % columns);
            Assert.Equal(text[i] == '.' ? TerminalTextStyle.None : TerminalTextStyle.Inverse, cell.Style);
            Assert.Equal(i >= text.Length - 3 ? TerminalUnderline.Double : TerminalUnderline.None, cell.Underline);
        }
    }

    [Fact]
    public void NavigationRevealsTheMatchedWrapWithinALongLine()
    {
        using var ui = Mount("hit" + new string('x', 1800) + "hithit");
        var log = ui.Find<LogView>();
        var list = ui.Find<ListNode>();
        log.Search("hit", onlyMatches: false);
        ui.RunAnimations();
        Assert.Equal(3, log.MatchCount);
        log.FindNext();
        ui.RunUntilIdle();
        Assert.Equal(0, list.ScrollOffset.Y);
        log.FindPrevious();
        ui.RunUntilIdle();
        Assert.True(list.ScrollOffset.Y > 0);
        Assert.Equal(list.MaxScrollOffset.Y, list.ScrollOffset.Y, 1);
    }

    [Fact]
    public void LargeSearchYieldsAndCanBeReplacedBeforeItFinishes()
    {
        var lines = new LogSnapshot(5000, i => i == 4999 ? "end" : "busy", false);
        using var ui = UITest.Mount(() => new LogView(lines));
        var log = ui.Find<LogView>();
        log.Search("busy", onlyMatches: false);
        Assert.True(log.IsSearching);
        log.Search("end", onlyMatches: false);
        ui.RunAnimations();
        Assert.False(log.IsSearching);
        Assert.Equal(1, log.MatchCount);
        log.FindNext();
        Assert.Equal(lines.KeyAt(4999), log.ActiveMatch!.Value.Key);
    }

    [Fact]
    public void PausingCountsEvenFilteredArrivalsUntilReturningToTheTail()
    {
        var lines = new LiveLogRing();
        for (int i = 0; i < 50; i++) lines.Append($"row {i}");
        using var ui = UITest.Mount(() => new LogView(lines), new Size(240, 120));
        var log = ui.Find<LogView>();
        var list = ui.Find<ListNode>();
        log.Search("row", onlyMatches: true);
        ui.RunAnimations();
        Assert.True(log.IsFollowing);
        Assert.Equal(49, list.LastVisibleIndex);
        log.Pause();
        lines.Append("hidden");
        lines.Append("row 50");
        log.Refresh();
        ui.RunAnimations();
        Assert.Equal(2, log.UnreadCount);
        Assert.Equal(49, list.LastVisibleIndex);
        log.GoToLatest();
        ui.RunAnimations();
        Assert.True(log.IsFollowing);
        Assert.Equal(0, log.UnreadCount);
        Assert.Equal(50, list.LastVisibleIndex);
        lines.Append("row 51");
        log.Refresh();
        ui.RunAnimations();
        Assert.Equal(51, list.LastVisibleIndex);
        ui.Scroll(list, 0, -80);
        ui.RunAnimations();
        Assert.False(log.IsFollowing);
        Assert.True(list.LastVisibleIndex < 51);
        ui.Focus(log);
        ui.Press(Key.End);
        ui.RunAnimations();
        Assert.True(log.IsFollowing);
        Assert.Equal(51, list.LastVisibleIndex);
    }

    [Fact]
    public void EvictionTrimsTheSelectionUntilTheUserReselects()
    {
        var lines = new LiveLogRing();
        lines.Append("keep A");
        lines.Append("hidden");
        lines.Append("keep B");
        lines.Append("keep C");
        while (lines.Count < DockTail.MaxLines) lines.Append("hidden");
        using var ui = UITest.Mount(() => new LogView(lines));
        var log = ui.Find<LogView>();
        log.Search("keep", onlyMatches: true);
        ui.RunAnimations();
        log.FindPrevious();
        ui.RunUntilIdle();
        var hit = log.ActiveMatch;
        Assert.Equal(2, log.CurrentMatch);
        var rows = ui.FindAll<TerminalRowsNode>();
        var first = rows[0].BoundsInWindow;
        ui.Drag(rows[2], new Point(first.X + 1, first.Y + first.Height / 2));
        Assert.True(log.Selection.Selection?.IsReversed);
        Assert.Equal("keep A\nkeep B\nkeep C", log.Selection.GetText());
        Assert.False(log.SelectionTrimmed);
        lines.Append("keep D");
        log.Refresh();
        ui.RunAnimations();
        Assert.Equal(1, log.CurrentMatch);
        Assert.Equal(hit, log.ActiveMatch);
        Assert.True(log.SelectionTrimmed);
        Assert.Equal("keep B\nkeep C", log.Selection.GetText());
        log.Selection.SelectAll();
        Assert.False(log.SelectionTrimmed);
        Assert.Equal("keep B\nkeep C\nkeep D", log.Selection.GetText());
    }

    [Fact]
    public void CopyJoinsSoftWrapsButSeparatesLogLinesAfterResize()
    {
        string first = "中文" + new string('x', 72);
        using var ui = Mount(first, "", "\e[8mhidden\e[0m end   ");
        var log = ui.Find<LogView>();
        var views = ui.FindAll<TerminalRowsNode>();
        Assert.Equal(3, views.Count);
        int wraps = views[0].Rows.Count;
        Assert.True(wraps > 1);
        log.Selection.SelectAll();
        ui.Window.Resize(new Size(360, 240), 1);
        ui.RunUntilIdle();
        Assert.True(ui.FindAll<TerminalRowsNode>()[0].Rows.Count < wraps);
        Assert.Equal(SelectionCopyResult.Copied, ui.Await(log.Selection.CopyAsync().AsTask()));
        Assert.Equal(first + "\n\nhidden end", ui.Platform.TestClipboard.Text);
    }

    [Fact]
    public void RowsKeepTerminalColorsAndStylesLocalToEachLine()
    {
        using var ui = Mount("\e[1;3;38;2;10;20;30;44mstyled", "plain");
        var views = ui.FindAll<TerminalRowsNode>();
        var style = views[0].Rows[0].GetAttributes(0);
        Assert.Equal(TerminalColor.Rgb(10, 20, 30), style.Foreground);
        Assert.Equal(TerminalColor.Palette(4), style.Background);
        Assert.Equal(TerminalTextStyle.Bold | TerminalTextStyle.Italic, style.Style);
        Assert.Equal(default, views[1].Rows[0].GetAttributes(0));
    }
}
