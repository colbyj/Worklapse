namespace Worklapse.Core.History;

/// <summary>
/// Day review's selection: a stretch of time on a <see cref="DayTimeline"/>, with the captures inside it, and the rules
/// for changing it by keyboard, by dragging on the timeline and by picking rows. A selection is a range of time, not of
/// captures: dragging snaps it to whole captures where something was recorded and to whole minutes where nothing was,
/// so time with no recording can be selected too. <see cref="Changed"/> is raised whenever the range is set.
/// </summary>
public sealed class DaySelection
{
    private DayTimeline _timeline = new(DateOnly.MinValue, [], TimeSpan.Zero);
    private int? _anchor;                                  // the capture Shift+arrow extends from
    private (DateTimeOffset From, DateTimeOffset To)? _pickAnchor; // the row Shift+click extends from

    public event Action? Changed;

    public (DateTimeOffset Start, DateTimeOffset End)? Range { get; private set; }

    /// <summary>The first and last captures starting inside the range; null when there are none.</summary>
    public (int First, int Last)? Captures { get; private set; }

    public int? First => Captures?.First;
    public int? Last => Captures?.Last;

    /// <summary>The range holds a stretch of time from <paramref name="from"/> to <paramref name="to"/>.</summary>
    public bool Contains(DateTimeOffset from, DateTimeOffset to) => Range is { } r && from >= r.Start && to <= r.End;

    /// <summary>A new day: nothing selected, nothing to extend from. Not <see cref="Changed"/>: the day's loading updates everything.</summary>
    public void Reset(DayTimeline timeline)
    {
        _timeline = timeline;
        _anchor = null;
        _pickAnchor = null;
        Range = null;
        Captures = null;
    }

    /// <summary>The same day reloaded: the range is kept and its captures found again in the new list.</summary>
    public void Reload(DayTimeline timeline)
    {
        _timeline = timeline;
        Set(Range);
    }

    /// <summary>Selects a stretch of time, or nothing.</summary>
    public void Set((DateTimeOffset Start, DateTimeOffset End)? range)
    {
        Range = range;
        Captures = range is { } r ? _timeline.Inside(r) : null;
        Changed?.Invoke();
    }

    /// <summary>Selects the time a run of captures covers, or nothing.</summary>
    public void SetCaptures(int? first, int? last) =>
        Set(first is int f && last is int l ? _timeline.Span(f, l) : null);

    /// <summary>Selects nothing, and forgets what Shift would extend from.</summary>
    public void Clear()
    {
        _anchor = null;
        _pickAnchor = null;
        Set(null);
    }

    /// <summary>The next Shift+arrow starts a new selection at the playhead.</summary>
    public void ForgetAnchor() => _anchor = null;

    /// <summary>
    /// Selects a range typed in or set otherwise, which a Shift+arrow then starts again from; false (and nothing
    /// changes) when it doesn't end after it starts.
    /// </summary>
    public bool Select(DateTimeOffset start, DateTimeOffset end)
    {
        if (end <= start)
            return false;
        _anchor = null;
        Set((start, end));
        return true;
    }

    /// <summary>
    /// Shift+arrow: selects from the anchor to <paramref name="next"/>. The first step picks the anchor: an existing
    /// selection extended from one of its ends keeps the other end fixed; otherwise it starts at the playhead.
    /// </summary>
    public void Extend(int current, int next)
    {
        if (_anchor is not { } anchor)
        {
            anchor = Captures switch
            {
                { } c when current == c.First => c.Last,
                { } c when current == c.Last => c.First,
                _ => current,
            };
            _anchor = anchor;
        }
        SetCaptures(Math.Min(anchor, next), Math.Max(anchor, next));
    }

    /// <summary>
    /// A drag on the timeline: selects the time between the two points, each end snapped to the capture it falls in, or
    /// to the minute where nothing was recorded. Returns whether it selected anything, and the capture the playhead
    /// follows the pointer to, if the selection has captures. When the drag is finished, a Shift+arrow extends it from
    /// the end the drag started at.
    /// </summary>
    public (bool Selected, int? Playhead) Drag(double anchorSeconds, double pointerSeconds, bool finished)
    {
        var (from, to) = anchorSeconds <= pointerSeconds ? (anchorSeconds, pointerSeconds) : (pointerSeconds, anchorSeconds);
        var start = _timeline.SnapStart(from);
        var end = _timeline.SnapEnd(to);
        if (end <= start)
            return (false, null);
        Set((start, end));
        if (Captures is not { } inside)
            return (true, null);
        var forward = pointerSeconds >= anchorSeconds;
        if (finished)
            _anchor = forward ? inside.First : inside.Last;
        return (true, forward ? inside.Last : inside.First);
    }

    /// <summary>A selection's edge dragged (0 its start, 1 its end), snapped as a drag is; the other edge stays put. False when nothing changed.</summary>
    public bool DragEdge(int edge, double seconds)
    {
        if (Range is not { } range)
            return false;
        var (start, end) = edge == 0 ? (_timeline.SnapStart(seconds), range.End) : (range.Start, _timeline.SnapEnd(seconds));
        if (end <= start)
            return false;
        Set((start, end));
        return true;
    }

    /// <summary>
    /// A row clicked: selects its time; with <paramref name="extend"/> (Shift or Ctrl), from the row picked before to this
    /// one, and everything in between; a picked row at either end of the selection is let go instead (so Shift held can
    /// take rows off again). Returns the range to select, or null when letting go of the row leaves nothing selected.
    /// Doesn't select it: the caller does, as it does a range typed in.
    /// </summary>
    /// <param name="rowAt">The row starting (or, with atStart false, ending) at a moment, as picked rows are kept; null if none does.</param>
    public (DateTimeOffset Start, DateTimeOffset End)? Pick(DateTimeOffset from, DateTimeOffset to, bool extend,
        Func<DateTimeOffset, bool, (DateTimeOffset From, DateTimeOffset To)?> rowAt)
    {
        if (!extend || _pickAnchor is not { } picked || Range is not { } range)
        {
            _pickAnchor = (from, to);
            return (from, to);
        }

        // The selection moved on since that row was picked (its ends typed or dragged): its far end anchors instead.
        (DateTimeOffset From, DateTimeOffset To) anchor = Contains(picked.From, picked.To) ? picked
            : to > range.End ? (range.Start, range.Start) : (range.End, range.End);
        if (Contains(from, to) && (from == range.Start || to == range.End))
        {
            if (from == range.Start && to == range.End)
                return null;
            var (start, end) = from == range.Start ? (to, range.End) : (range.Start, from);
            // Letting go of the row picked first: the row now at that end takes its place.
            if (anchor == (from, to))
                _pickAnchor = rowAt(from == range.Start ? start : end, from == range.Start);
            return (start, end);
        }
        return (anchor.From < from ? anchor.From : from, anchor.To > to ? anchor.To : to);
    }

    /// <summary>The range grown to take in a stretch of time, if there is a range.</summary>
    public (DateTimeOffset Start, DateTimeOffset End)? ExtendedTo(DateTimeOffset from, DateTimeOffset to) =>
        Range is { } r ? (from < r.Start ? from : r.Start, to > r.End ? to : r.End) : null;
}
