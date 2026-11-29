namespace Worklapse.Core.History;

/// <summary>
/// A day's captures laid out on its timeline: the time each one stands for, timeline positions (seconds after the
/// date's local midnight, so a late night runs past 24 h) and back, and the snapping a selection follows. It keeps
/// nothing but the day; a day reloaded after an edit is a new one.
/// </summary>
public sealed class DayTimeline(DateOnly day, IReadOnlyList<CaptureRecord> captures, TimeSpan maxCaptureLength)
{
    public DateOnly Day { get; } = day;
    public IReadOnlyList<CaptureRecord> Captures { get; } = captures;
    public TimeSpan MaxCaptureLength { get; } = maxCaptureLength;
    public int Count => Captures.Count;

    /// <summary>
    /// The time a capture stands for: until the next one, at most the maximum, which the last one lasts too. The same
    /// rule as the totals (<see cref="Projects.SpanSummary"/>) and the projects (<see cref="Projects.ProjectTimeline"/>).
    /// </summary>
    public TimeSpan Length(int index)
    {
        if (index + 1 < Captures.Count)
        {
            var gap = Captures[index + 1].Time - Captures[index].Time;
            return gap < MaxCaptureLength ? gap : MaxCaptureLength;
        }
        return MaxCaptureLength;
    }

    /// <summary>When the time a capture stands for ends.</summary>
    public DateTimeOffset End(int index) => Captures[index].Time + Length(index);

    /// <summary>The time from a capture's start to another's end.</summary>
    public (DateTimeOffset Start, DateTimeOffset End) Span(int first, int last) => (Captures[first].Time, End(last));

    /// <summary>Seconds after the day's local midnight.</summary>
    public double SecondsOf(DateTimeOffset time) => (time.ToLocalTime().DateTime - Day.ToDateTime(TimeOnly.MinValue)).TotalSeconds;

    public double Seconds(CaptureRecord capture) => SecondsOf(capture.Time);

    /// <summary>The moment at a timeline position.</summary>
    public DateTimeOffset TimeAt(double seconds)
    {
        var local = Day.ToDateTime(TimeOnly.MinValue).AddSeconds(seconds);
        return new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
    }

    /// <summary>The capture whose time covers a timeline position, if one does.</summary>
    public int? CaptureAt(double seconds)
    {
        for (var i = 0; i < Captures.Count; i++)
        {
            var start = Seconds(Captures[i]);
            if (start > seconds)
                break;
            if (seconds < start + Length(i).TotalSeconds)
                return i;
        }
        return null;
    }

    /// <summary>The capture showing at a timeline position: the last one started by then, else the first; -1 with none.</summary>
    public int IndexAt(double seconds)
    {
        var best = -1;
        for (var i = 0; i < Captures.Count; i++)
        {
            if (Seconds(Captures[i]) > seconds)
                break;
            best = i;
        }
        return best >= 0 ? best : (Captures.Count > 0 ? 0 : -1);
    }

    /// <summary>The nearest capture at or past <paramref name="index"/> in a direction that isn't marked for deletion; -1 if none.</summary>
    public int NextVisible(int index, int direction)
    {
        for (; index >= 0 && index < Captures.Count; index += direction)
            if (!Captures[index].PendingDelete)
                return index;
        return -1;
    }

    /// <summary>A selection's start at a timeline position: the start of the capture there, else that minute.</summary>
    public DateTimeOffset SnapStart(double seconds) =>
        CaptureAt(seconds) is { } i ? Captures[i].Time : TimeAt(Math.Floor(seconds / 60) * 60);

    /// <summary>A selection's end at a timeline position: the end of the capture there, else the next minute.</summary>
    public DateTimeOffset SnapEnd(double seconds) =>
        CaptureAt(seconds) is { } i ? End(i) : TimeAt(Math.Ceiling(seconds / 60) * 60);

    /// <summary>The first and last captures starting inside a stretch of time, if any do.</summary>
    public (int First, int Last)? Inside((DateTimeOffset Start, DateTimeOffset End) range)
    {
        int? first = null, last = null;
        for (var i = 0; i < Captures.Count; i++)
        {
            if (Captures[i].Time < range.Start || Captures[i].Time >= range.End)
                continue;
            first ??= i;
            last = i;
        }
        return first is { } f && last is { } l ? (f, l) : null;
    }

    /// <summary>The captures in the same segment as one: the same app or site (or idle), each starting where the last ends.</summary>
    public (int First, int Last) RunAround(int index)
    {
        var (first, last) = (index, index);
        while (first > 0 && Joined(first - 1, first))
            first--;
        while (last + 1 < Captures.Count && Joined(last, last + 1))
            last++;
        return (first, last);

        bool Joined(int a, int b) => Captures[b].Time - Captures[a].Time <= MaxCaptureLength && SameRun(Captures[a], Captures[b]);
    }

    /// <summary>The time nothing was recorded around a timeline position, between the captures either side; null when it isn't between two.</summary>
    public (DateTimeOffset Start, DateTimeOffset End)? GapAt(double seconds)
    {
        var at = TimeAt(seconds);
        var before = Enumerable.Range(0, Captures.Count).LastOrDefault(i => Captures[i].Time < at, -1);
        var after = before + 1;
        return before >= 0 && after < Captures.Count ? (End(before), Captures[after].Time) : null;
    }

    /// <summary>Two captures in the same segment: the same app or site, or both idle, or both marked for deletion.</summary>
    public static bool SameRun(CaptureRecord a, CaptureRecord b) =>
        a.IsActive == b.IsActive && a.PendingDelete == b.PendingDelete
        && (!a.IsActive || (string.Equals(a.AppName, b.AppName, StringComparison.OrdinalIgnoreCase) && a.Site == b.Site));
}
