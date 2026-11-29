using Worklapse.Core.History;
using Worklapse.Core.Storage;

namespace Worklapse.Tests;

public class DaySelectionTests
{
    private static readonly DateOnly Day = new(2026, 10, 15);
    private static readonly TimeSpan Max = TimeSpan.FromSeconds(10);

    private static DateTimeOffset At(int hour, int minute, int second = 0)
    {
        var local = Day.ToDateTime(new TimeOnly(hour, minute, second));
        return new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
    }

    private static double Seconds(int hour, int minute, int second = 0) => hour * 3600 + minute * 60 + second;

    private static CaptureRecord Capture(long id, DateTimeOffset time, string app, bool pendingDelete = false) =>
        new(id, time, CaptureKind.Active, app, null, null, null, false, null, pendingDelete, [], []);

    /// <summary>
    /// 0–2: Code from 09:00:00, every 10 s; 3: a browser at 09:00:30; nothing until 4: Code at 09:05:00, and 5 after it.
    /// </summary>
    private static DayTimeline Timeline(bool deleteSecond = false) => new(Day,
    [
        Capture(1, At(9, 0, 0), "Code"),
        Capture(2, At(9, 0, 10), "Code", pendingDelete: deleteSecond),
        Capture(3, At(9, 0, 20), "Code"),
        Capture(4, At(9, 0, 30), "firefox"),
        Capture(5, At(9, 5, 0), "Code"),
        Capture(6, At(9, 5, 10), "Code"),
    ], Max);

    private static DaySelection Selection(DayTimeline timeline)
    {
        var selection = new DaySelection();
        selection.Reset(timeline);
        return selection;
    }

    // --- the timeline ---------------------------------------------------------------------------

    [Fact]
    public void ACaptureLastsUntilTheNextAtMostTheMaximum()
    {
        var timeline = Timeline();
        Assert.Equal(TimeSpan.FromSeconds(10), timeline.Length(0));
        Assert.Equal(Max, timeline.Length(3));   // the next is minutes later
        Assert.Equal(Max, timeline.Length(5));   // the last one
        Assert.Equal(At(9, 0, 40), timeline.End(3));
    }

    [Fact]
    public void PositionsAreSecondsAfterTheDatesMidnight()
    {
        var timeline = Timeline();
        Assert.Equal(Seconds(9, 0, 10), timeline.SecondsOf(At(9, 0, 10)));
        Assert.Equal(At(9, 0, 10), timeline.TimeAt(Seconds(9, 0, 10)));
        // A late night runs past 24 h.
        var next = Day.AddDays(1).ToDateTime(new TimeOnly(1, 0));
        Assert.Equal(25 * 3600, timeline.SecondsOf(new DateTimeOffset(next, TimeZoneInfo.Local.GetUtcOffset(next))));
    }

    [Fact]
    public void SnappingFollowsCapturesAndMinutesWhereNothingWasRecorded()
    {
        var timeline = Timeline();
        Assert.Equal(At(9, 0, 10), timeline.SnapStart(Seconds(9, 0, 15)));
        Assert.Equal(At(9, 0, 20), timeline.SnapEnd(Seconds(9, 0, 15)));
        Assert.Equal(At(9, 2), timeline.SnapStart(Seconds(9, 2, 30)));
        Assert.Equal(At(9, 3), timeline.SnapEnd(Seconds(9, 2, 30)));
    }

    [Fact]
    public void TheCaptureAtAPositionIsTheOneCoveringIt()
    {
        var timeline = Timeline();
        Assert.Equal(1, timeline.CaptureAt(Seconds(9, 0, 15)));
        Assert.Null(timeline.CaptureAt(Seconds(9, 2)));
        Assert.Equal(3, timeline.IndexAt(Seconds(9, 2)));  // the last started by then
        Assert.Equal(0, timeline.IndexAt(Seconds(8, 0)));  // before the first: the first
    }

    [Fact]
    public void NextVisibleSkipsCapturesMarkedForDeletion()
    {
        var timeline = Timeline(deleteSecond: true);
        Assert.Equal(2, timeline.NextVisible(1, 1));
        Assert.Equal(0, timeline.NextVisible(1, -1));
        Assert.Equal(-1, timeline.NextVisible(6, 1));
    }

    [Fact]
    public void ARunIsTheSameAppWithoutAGap()
    {
        var timeline = Timeline();
        Assert.Equal((0, 2), timeline.RunAround(1));
        Assert.Equal((3, 3), timeline.RunAround(3));
        Assert.Equal((4, 5), timeline.RunAround(4));   // Code again, but after a gap
        // Marked for deletion splits a run.
        Assert.Equal((1, 1), Timeline(deleteSecond: true).RunAround(1));
    }

    [Fact]
    public void AGapIsTheTimeBetweenTheCapturesAroundIt()
    {
        var timeline = Timeline();
        Assert.Equal((At(9, 0, 40), At(9, 5)), timeline.GapAt(Seconds(9, 2)));
        Assert.Null(timeline.GapAt(Seconds(8, 0)));
        Assert.Null(timeline.GapAt(Seconds(10, 0)));
    }

    // --- the selection --------------------------------------------------------------------------

    [Fact]
    public void ARangeHoldsTheCapturesStartingInIt()
    {
        var selection = Selection(Timeline());
        var changes = 0;
        selection.Changed += () => changes++;

        selection.Set((At(9, 0, 5), At(9, 0, 30)));
        Assert.Equal((1, 2), selection.Captures);
        Assert.Equal(1, changes);

        // Time with nothing recorded can be selected too.
        selection.Set((At(9, 1), At(9, 4)));
        Assert.NotNull(selection.Range);
        Assert.Null(selection.Captures);
    }

    [Fact]
    public void ADragSnapsAndThePlayheadFollowsThePointer()
    {
        var selection = Selection(Timeline());

        var (selected, playhead) = selection.Drag(Seconds(9, 0, 5), Seconds(9, 0, 25), finished: true);
        Assert.True(selected);
        Assert.Equal(2, playhead);
        Assert.Equal((At(9, 0), At(9, 0, 30)), selection.Range);

        // Backwards, the playhead goes to the start.
        (_, playhead) = selection.Drag(Seconds(9, 0, 25), Seconds(9, 0, 5), finished: false);
        Assert.Equal(0, playhead);
    }

    [Fact]
    public void AFinishedDragIsExtendedFromWhereItStarted()
    {
        var selection = Selection(Timeline());
        selection.Drag(Seconds(9, 0, 5), Seconds(9, 0, 15), finished: true);   // captures 0..1
        selection.Extend(current: 1, next: 2);
        Assert.Equal((0, 2), selection.Captures);
        selection.Extend(current: 2, next: 1);
        Assert.Equal((0, 1), selection.Captures);
    }

    [Fact]
    public void ExtendingASelectionFromOneEndKeepsTheOther()
    {
        var selection = Selection(Timeline());
        selection.SetCaptures(1, 2);

        selection.Extend(current: 1, next: 0);
        Assert.Equal((0, 2), selection.Captures);

        // With nothing selected, the playhead is the anchor.
        selection.Clear();
        selection.Extend(current: 3, next: 4);
        Assert.Equal((3, 4), selection.Captures);
    }

    [Fact]
    public void AnEdgeDraggedPastTheOtherChangesNothing()
    {
        var selection = Selection(Timeline());
        selection.Set((At(9, 0, 10), At(9, 0, 30)));

        Assert.True(selection.DragEdge(1, Seconds(9, 0, 35)));
        Assert.Equal((At(9, 0, 10), At(9, 0, 40)), selection.Range);
        Assert.False(selection.DragEdge(0, Seconds(9, 3)));
        Assert.Equal((At(9, 0, 10), At(9, 0, 40)), selection.Range);
    }

    [Fact]
    public void ShiftPickingRowsExtendsAndLetsGoAgain()
    {
        var selection = Selection(Timeline());
        (DateTimeOffset, DateTimeOffset)? NoRow(DateTimeOffset at, bool atStart) => null;
        var (a, b, c) = ((At(9, 0, 0), At(9, 0, 10)), (At(9, 0, 10), At(9, 0, 20)), (At(9, 0, 20), At(9, 0, 30)));

        Assert.Equal(a, selection.Pick(a.Item1, a.Item2, extend: false, NoRow));
        selection.Set(a);
        Assert.Equal((a.Item1, c.Item2), selection.Pick(c.Item1, c.Item2, extend: true, NoRow));
        selection.Set((a.Item1, c.Item2));

        // The row at the end is let go of.
        Assert.Equal((a.Item1, b.Item2), selection.Pick(c.Item1, c.Item2, extend: true, NoRow));
        selection.Set((a.Item1, b.Item2));

        // A row that is the whole selection leaves nothing.
        selection.Set(b);
        selection.Pick(b.Item1, b.Item2, extend: false, NoRow);
        Assert.Null(selection.Pick(b.Item1, b.Item2, extend: true, NoRow));
    }

    [Fact]
    public void AReloadFindsTheSelectionsCapturesAgain()
    {
        var selection = Selection(Timeline());
        selection.Set((At(9, 0, 20), At(9, 5, 20)));
        Assert.Equal((2, 5), selection.Captures);

        // The first two deleted for good: the same time is captures 0..3 now.
        var after = new DayTimeline(Day, Timeline().Captures.Skip(2).ToList(), Max);
        selection.Reload(after);
        Assert.Equal((0, 3), selection.Captures);
    }
}
