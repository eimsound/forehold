using Fuju.Accessibility;
using Fuju.Animation;
using Fuju.Terminal;
using static Fuju.Terminal.TerminalUI;

namespace Forehold.Desktop;

// The UI thread appends immutable lines with increasing keys and may evict a prefix.
internal interface ILogSource
{
    int Count { get; }
    long KeyAt(int index);
    string GetText(long key);
}

internal sealed partial class LogView : Component, IAnimator
{
    sealed class Line(long key, string output)
    {
        internal long Key => key;
        internal string Output => output;
        internal string Plain => field ??= TerminalRow.Join(TerminalRow.FromOutput(Output, 256));
    }

    // Changing a query or navigating rebuilds only items whose presentation changed.
    // The key stays the same across highlights, resizes and soft wraps.
    readonly record struct Row(Line Line, string Query, int? Active);
    readonly ILogSource source;
    readonly StateList<Line> lines = [], filtered = [];
    ListNode<Row, long>? list;
    long? selectionStart;
    Size viewport;
    float matchPosition;
    bool tail, reveal, top;

    [State] internal partial bool IsFollowing { get; private set; } = true;
    [State] internal partial int UnreadCount { get; private set; }
    [State] internal partial bool SelectionTrimmed { get; private set; }

    internal LogView(ILogSource source)
    {
        this.source = source;
        this.SelectionArea().TabStop(true).Role(SemanticRole.Group)
            .FocusVisible(style => style.FocusVisual()).OnControlKeyDown(HandleKey);
        Selection.SelectionChanged += SelectionChanged;
    }

    internal SelectionArea Selection => SelectionArea.Of(this)!;

    void SelectionChanged()
    {
        long? start = Selection.Selection is { } range
            ? (range.IsReversed ? range.Focus : range.Anchor).ItemKey as long? : null;
        // A user moving the start to the first item cannot have started before it.
        SelectionTrimmed = selectionStart < start && list is { Count: > 0 } && list[0].Line.Key == start;
        selectionStart = start;
    }

    protected override Node Build()
    {
        list = List(Items, row => row.Line.Key,
            row => Rows(columns => Mark(TerminalRow.FromOutput(row.Line.Output, columns), row.Query, row.Active)))
            .OnScroll(e => { if (e.DeltaY < 0 && list!.ScrollOffset.Y > 0) Pause(); }, first: true);
        Binding<bool>.Start(this, () => list.MaxScrollOffset.Y - list.ScrollOffset.Y >= 1,
            static (node, away) => { if (away) ((LogView)node).Pause(); });
        Refresh();
        return list;
    }

    IEnumerable<Row> Items()
    {
        var active = ActiveMatch;
        var query = Query;
        return (Filter.Length == 0 ? lines : filtered).Select(line =>
            new Row(line, query, active?.Key == line.Key ? active.Value.Ordinal : null));
    }

    protected override void OnUnmount()
    {
        WindowHost?.Clock.Remove(this);
        IsSearching = false;
        Selection.Clear();
        list = null;
        base.OnUnmount();
    }

    internal void Pause() => IsFollowing = false;

    internal void GoToLatest()
    {
        IsFollowing = true;
        UnreadCount = 0;
        reveal = false;
        FollowTail();
    }

    void FollowTail()
    {
        if (!IsFollowing) return;
        tail = true;
        InvalidateLayout();
    }

    protected override Size MeasureContent(LayoutPass pass, in Constraints constraints, in Edges padding)
    {
        // Wait for the list to reconcile the whole refresh before scrolling by key or index.
        var size = new Size(constraints.MaxWidth, constraints.MaxHeight);
        var target = reveal ? ActiveMatch : null;
        if (list is { Count: > 0 })
        {
            if (IsFollowing && (tail || top || size != viewport))
                list.ScrollToIndex(list.Count - 1, ScrollAlignment.End);
            else if (target is { } hit)
                list.ScrollToItem(hit.Key, ScrollAlignment.Center);
            else if (top)
                list.ScrollToIndex(0);
            top = reveal = tail = false;
        }
        viewport = size;
        var measured = base.MeasureContent(pass, constraints, padding);
        // Materialising the item tells us which soft wrap contains the hit.
        if (target is { } match && list is { Count: > 0 } && matchPosition != 0.5f)
            list.ScrollToItem(match.Key, ScrollAlignment.Center, matchPosition);
        return measured;
    }

    void HandleKey(KeyEventArgs e)
    {
        if (list == null) return;
        if (e.Key == NamedKey.F3 && e.Modifiers is KeyModifiers.None or KeyModifiers.Shift)
        {
            if (e.Modifiers == KeyModifiers.Shift) FindPrevious();
            else FindNext();
        }
        else if (e.Modifiers != KeyModifiers.None) return;
        else switch (e.Key.Named)
        {
            case NamedKey.End:
                GoToLatest();
                break;
            case NamedKey.Home:
                Pause();
                list.ScrollToIndex(0);
                break;
            case NamedKey.PageUp or NamedKey.PageDown or NamedKey.ArrowUp or NamedKey.ArrowDown:
                bool up = e.Key.Named is NamedKey.PageUp or NamedKey.ArrowUp;
                if (up) Pause();
                var code = EffectiveTheme.Get(ThemeTextStyles.Code);
                float step = e.Key.Named is NamedKey.PageUp or NamedKey.PageDown
                    ? list.ViewportSize.Height : float.IsNaN(code.LineHeight) ? code.Size : code.LineHeight;
                list.ScrollBy(0, up ? -step : step);
                break;
            default:
                return;
        }
        e.Handled = true;
    }
}
