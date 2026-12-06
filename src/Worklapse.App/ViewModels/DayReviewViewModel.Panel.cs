using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Worklapse.Core.History;
using Worklapse.Core.Projects;
using Worklapse.Core.Settings;
using Worklapse.Core.Suggestions;

namespace Worklapse.App.ViewModels;

/// <summary>Where the time shown on the timeline as reached comes from; a menu beats the pointer, which beats the keyboard.</summary>
public enum ReachSource
{
    Menu,
    Pointer,
    Keyboard,
}

/// <summary>
/// The side panel: its size, rows picked to select their time, what a row's menu acts on, and the time a control
/// would change, shown on the timeline.
/// </summary>
public sealed partial class DayReviewViewModel
{
    private readonly Dictionary<ReachSource, IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)>> _reach = [];
    private SegmentRow? _playheadSegment;

    // --- the panel ----------------------------------------------------------------------------

    /// <summary>The panel's width, dragged at its edge; remembered in the settings when the drag ends.</summary>
    [ObservableProperty] private double _panelWidth;

    public void ResizePanel(double width) =>
        PanelWidth = Math.Clamp(width, WorklapseSettings.MinReviewPanelWidth, WorklapseSettings.MaxReviewPanelWidth);

    public void SavePanelWidth() => _settings.Save(_settings.Current with { ReviewPanelWidth = PanelWidth });

    // --- the timeline --------------------------------------------------------------------------

    /// <summary>
    /// A click on the timeline: moves the playhead there, clearing a selection clicked outside of; with Shift, moves
    /// the selection's nearer edge there instead.
    /// </summary>
    public void Click(double seconds, bool shift)
    {
        if (SelectionSeconds is { } selected)
        {
            var (start, end) = selected;
            if (shift)
            {
                DragEdge(Math.Abs(seconds - start) <= Math.Abs(seconds - end) ? 0 : 1, seconds, finished: true);
                return;
            }
            if (seconds < start || seconds > end)
                ClearSelection();
        }
        Seek(seconds);
    }

    /// <summary>A selection's edge dragged (0 its start, 1 its end), snapped as a drag is; the other edge stays put.</summary>
    public void DragEdge(int edge, double seconds, bool finished)
    {
        if (!HasSelection)
            return;
        Stop();
        if (_selection.DragEdge(edge, seconds) && _timeline.CaptureAt(seconds) is { } at)
            MoveTo(at);
    }

    /// <summary>
    /// A double click: selects the project block there, or the unlabelled stretch there (see <see cref="UnlabelledAround"/>);
    /// on the activity lane, the segment there (or the gap).
    /// </summary>
    public void DoubleClick(double seconds, bool projectLane)
    {
        (DateTimeOffset Start, DateTimeOffset End)? range = null;
        if (projectLane)
        {
            var at = TimeAt(seconds);
            range = _projectTime.Blocks.FirstOrDefault(b => b.Start <= at && at < b.End) is { } block
                ? (block.Start, block.End)
                : UnlabelledAround(at);
        }
        else if (_timeline.CaptureAt(seconds) is { } index)
        {
            var (first, last) = _timeline.RunAround(index);
            range = _timeline.Span(first, last);
        }
        else
        {
            // Nothing recorded there: the gap between the captures around it.
            range = _timeline.GapAt(seconds);
        }
        if (range is not { } r || r.End <= r.Start)
            return;
        SelectRange(r.Start, r.End);
    }

    // --- the zoomed strip -----------------------------------------------------------------------

    /// <summary>How long a time the zoomed strip shows around the playhead, in seconds: half an hour, an hour or two.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StripIsHalfHour), nameof(StripIsHour), nameof(StripIsTwoHours))]
    private double _stripLength = 3600;

    public bool StripIsHalfHour { get => StripLength == 1800; set { if (value) StripLength = 1800; } }
    public bool StripIsHour { get => StripLength == 3600; set { if (value) StripLength = 3600; } }
    public bool StripIsTwoHours { get => StripLength == 7200; set { if (value) StripLength = 7200; } }

    /// <summary>Beside the selection's ends over the strip: its length, and how much of it has no project.</summary>
    [ObservableProperty] private string _selectionDetail = "";

    // --- filling the selection -----------------------------------------------------------------

    // The projects either side of the selection, and the open suggestions over it, for its fill buttons.
    private long? _projectBefore, _projectAfter;
    private List<StoredSuggestion> _suggestedInSelection = [];

    [ObservableProperty] private string _fillBeforeText = "";
    [ObservableProperty] private IBrush _fillBeforeBrush = Brushes.Transparent;
    [ObservableProperty] private string _fillAfterText = "";
    [ObservableProperty] private IBrush _fillAfterBrush = Brushes.Transparent;
    [ObservableProperty] private string _fillSuggestedText = "";
    [ObservableProperty] private IBrush _fillSuggestedBrush = Brushes.Transparent;

    public bool HasFillBefore => _projectBefore is not null;
    public bool HasFillAfter => _projectAfter is not null;
    public bool HasFillSuggested => _suggestedInSelection.Count > 0;

    /// <summary>
    /// The selection's length and what has no project in it, and what its fill buttons offer: the nearest project
    /// before it and after it (idle and unrecorded time between don't count), and the open suggestions over it.
    /// </summary>
    private void UpdateSelectionFills()
    {
        _projectBefore = _projectAfter = null;
        _suggestedInSelection = [];
        if (_selection.Range is { } range)
        {
            var length = range.End - range.Start;
            var unassigned = UnassignedIn([range]).Aggregate(TimeSpan.Zero, (sum, r) => sum + (r.End - r.Start));
            SelectionDetail = ProjectTimes.Hm(length) + (unassigned >= length ? ", no project"
                : unassigned > TimeSpan.Zero ? $", {ProjectTimes.Hm(unassigned)} without a project" : "");
            _projectBefore = _projectTime.Blocks.LastOrDefault(b => b.Start < range.Start)?.ProjectId;
            _projectAfter = _projectTime.Blocks.FirstOrDefault(b => b.End > range.End)?.ProjectId;
            _suggestedInSelection = _suggestions.Stretches.Where(s => s.IsOpen && s.Start < range.End && range.Start < s.End).ToList();
        }
        FillBeforeText = _projectBefore is { } before ? $"Like before: {NameOf(before)}" : "";
        FillBeforeBrush = _projectBefore is { } b1 ? BrushOf(b1) : Brushes.Transparent;
        FillAfterText = _projectAfter is { } after ? $"Like after: {NameOf(after)}" : "";
        FillAfterBrush = _projectAfter is { } a1 ? BrushOf(a1) : Brushes.Transparent;
        var suggested = _suggestedInSelection.Select(s => s.ProjectId).Distinct().ToList();
        FillSuggestedText = suggested.Count switch
        {
            0 => "",
            1 => $"Suggested: {NameOf(suggested[0])}" + (_suggestedInSelection.Any(s => s.State != SuggestionState.Chosen)
                ? $" {_suggestedInSelection.Where(s => s.State != SuggestionState.Chosen).Min(s => s.Confidence):P0}" : ""),
            _ => $"Accept {_suggestedInSelection.Count} Suggestions",
        };
        FillSuggestedBrush = suggested.Count == 1 ? BrushOf(suggested[0]) : Brushes.Transparent;
        OnPropertyChanged(nameof(HasFillBefore));
        OnPropertyChanged(nameof(HasFillAfter));
        OnPropertyChanged(nameof(HasFillSuggested));
    }

    /// <summary>Gives the selection the project before it: what has no project in it, or all of it when it all has one.</summary>
    [RelayCommand]
    private void FillLikeBefore()
    {
        if (_projectBefore is { } id)
            Fill(id);
    }

    /// <summary>Gives the selection the project after it, as <see cref="FillLikeBefore"/> does.</summary>
    [RelayCommand]
    private void FillLikeAfter()
    {
        if (_projectAfter is { } id)
            Fill(id);
    }

    private void Fill(long projectId)
    {
        if (_selection.Range is not { } range)
            return;
        if (HasUnassigned([range]))
            SetUnassigned([range], projectId);
        else
            SetProject(range, projectId);
    }

    /// <summary>Accepts the open suggestions over the selection.</summary>
    [RelayCommand]
    private void AcceptSelectedSuggestions()
    {
        var stretches = _suggestedInSelection;
        if (stretches.Count == 0)
            return;
        Edit(stretches.Select(s => s.ProjectId).Distinct().Count() == 1 ? SeveralText("Accept", stretches) : $"Accept {stretches.Count} Suggestions",
            () => AcceptSuggestions(stretches));
    }

    // --- the playhead's row in the lists -------------------------------------------------------

    /// <summary>The Segments row the playhead moved into, for the list to scroll to.</summary>
    public event Action<SegmentRow>? PlayheadSegmentChanged;

    /// <summary>Marks the row the playhead is in on each list: its segment, its app or site, and its suggested stretch.</summary>
    private void MarkPlayheadRows()
    {
        var capture = Current >= 0 && Current < Captures.Count ? Captures[Current] : null;
        var program = capture is null ? null : ProgramOf(capture);
        SegmentRow? segment = null;
        foreach (var row in DaySegments)
        {
            row.IsAtPlayhead = capture is not null && row.From <= capture.Time && capture.Time < row.To;
            if (row.IsAtPlayhead)
                segment = row;
        }
        foreach (var app in AppRows)
            app.IsAtPlayhead = program is not null && app.Program == program;
        foreach (var stretch in SuggestionRows.OfType<SuggestionRow>())
            stretch.IsAtPlayhead = capture is not null && stretch.Suggestion.Start <= capture.Time && capture.Time < stretch.Suggestion.End;
        if (segment is not null && segment != _playheadSegment)
            PlayheadSegmentChanged?.Invoke(segment);
        _playheadSegment = segment;
    }

    /// <summary>
    /// The time with no project around a moment: between the project blocks either side, trimmed to the active time
    /// in it, so idle time inside it stays in but idle at its ends (lunch before the next block) doesn't. Null when
    /// nothing active is there.
    /// </summary>
    private (DateTimeOffset Start, DateTimeOffset End)? UnlabelledAround(DateTimeOffset at)
    {
        var from = _projectTime.Blocks.LastOrDefault(b => b.End <= at)?.End ?? DateTimeOffset.MinValue;
        var to = _projectTime.Blocks.FirstOrDefault(b => b.Start > at)?.Start ?? DateTimeOffset.MaxValue;
        DateTimeOffset? start = null, end = null;
        for (var i = 0; i < Captures.Count; i++)
        {
            var c = Captures[i];
            if (!c.IsActive || c.PendingDelete || c.Time < from || c.Time >= to)
                continue;
            start ??= c.Time;
            var captureEnd = _timeline.End(i);
            end = captureEnd < to ? captureEnd : to;
        }
        return start is { } s && end is { } e && e > s ? (s, e) : null;
    }

    // --- rows picked in the day's lists --------------------------------------------------------

    /// <summary>
    /// A row clicked: selects its time; with Shift or Ctrl, from the row picked before to this one, and everything in
    /// between; a picked row at either end of the selection is let go instead (so Shift held can take rows off again).
    /// The panel stays on the day.
    /// </summary>
    public void Pick(DateTimeOffset from, DateTimeOffset to, bool extend)
    {
        if (_selection.Pick(from, to, extend, PickedRowAt) is { } range)
            SelectRange(range.Start, range.End);
        else
            ClearSelection();
    }

    /// <summary>The segment or marked range starting (or ending) at a moment, as picked rows are kept; null if none does.</summary>
    private (DateTimeOffset From, DateTimeOffset To)? PickedRowAt(DateTimeOffset at, bool atStart)
    {
        foreach (var row in DaySegments)
            if (atStart ? row.From == at : row.To == at)
                return (row.From, row.To);
        foreach (var marked in MarkedRanges)
            if (atStart ? marked.Start == at : marked.End == at)
                return (marked.Start, marked.End);
        return null;
    }

    /// <summary>What a row's menu acts on: the selection, when the row is inside it; otherwise the row's own time.</summary>
    public (DateTimeOffset Start, DateTimeOffset End) MenuTarget(SegmentRow row) =>
        _selection.Contains(row.From, row.To) ? _selection.Range!.Value : (row.From, row.To);

    public bool CanExtendSelectionTo(SegmentRow row) => HasSelection && !_selection.Contains(row.From, row.To);

    public void ExtendSelectionTo(SegmentRow row)
    {
        if (_selection.ExtendedTo(row.From, row.To) is { } range)
            SelectRange(range.Start, range.End);
    }

    public bool CanStartSelectionAt(SegmentRow row) => _selection.Range is { } range && row.From < range.End;

    public void StartSelectionAt(SegmentRow row)
    {
        if (CanStartSelectionAt(row))
            SelectRange(row.From, _selection.Range!.Value.End);
    }

    public bool CanEndSelectionAt(SegmentRow row) => _selection.Range is { } range && row.To > range.Start;

    public void EndSelectionAt(SegmentRow row)
    {
        if (CanEndSelectionAt(row))
            SelectRange(_selection.Range!.Value.Start, row.To);
    }

    /// <summary>Sets a stretch of time to a project by hand, or to no project (null).</summary>
    public void SetProject((DateTimeOffset Start, DateTimeOffset End) range, long? projectId) => SetProject([range], projectId);

    /// <summary>Sets stretches of time (an app's, say) to a project by hand, or to no project (null).</summary>
    public void SetProject(IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)> ranges, long? projectId)
    {
        if (ranges.Count == 0)
            return;
        Edit($"{(projectId is { } id ? $"Set Project: {NameOf(id)}" : "Clear Project")}, {RangeText(ranges.Min(r => r.Start), ranges.Max(r => r.End))}", () =>
        {
            foreach (var (start, end) in ranges)
                Projects.SetSpan(start, end, projectId);
            RebuildProjects();
        });
    }

    /// <summary>Sets what has no project in stretches of time to one, by hand: idle and unrecorded gaps too, so blocks join.</summary>
    public void SetUnassigned(IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)> ranges, long projectId) =>
        Edit($"Set Unassigned to {NameOf(projectId)}", () => SetProject(UnassignedIn(ranges), projectId));

    public bool HasUnassigned(IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)> ranges) => UnassignedIn(ranges).Count > 0;

    /// <summary>The projects with time in stretches of time (by hand, a link or a title rule), in the order they first show.</summary>
    public List<ProjectOption> ProjectsIn(IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)> ranges) =>
        _projectTime.Blocks.Where(b => ranges.Any(r => b.Start < r.End && r.Start < b.End))
            .Select(b => b.ProjectId).Distinct().Select(id => OptionOf(id)).Where(o => o.Id is not null).ToList();

    /// <summary>
    /// Gives the time one project has in stretches of time to another, by hand, however it got the first (by hand, a link
    /// or a title rule); the rest of that time, other projects' or none, stays as it is.
    /// </summary>
    public void ReplaceProject(IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)> ranges, long from, long to) =>
        Edit($"Replace {NameOf(from)} with {NameOf(to)}", () => SetProject(ranges.SelectMany(r => Clip(_projectTime.Blocks.Where(b => b.ProjectId == from).Select(b => (b.Start, b.End)), r)).ToList(), to));

    /// <summary>The parts of stretches of time with no project block over them.</summary>
    private List<(DateTimeOffset Start, DateTimeOffset End)> UnassignedIn(IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)> ranges)
    {
        var gaps = new List<(DateTimeOffset Start, DateTimeOffset End)>();
        foreach (var (start, end) in ranges)
        {
            var from = start;
            foreach (var block in _projectTime.Blocks)
            {
                if (block.End <= from || block.Start >= end)
                    continue;
                if (block.Start > from)
                    gaps.Add((from, block.Start));
                from = block.End;
            }
            if (from < end)
                gaps.Add((from, end));
        }
        return gaps;
    }

    /// <summary>
    /// What an Applications row's menu acts on: all of the app's (or site's) time on the day; on the selection's list,
    /// the part of it inside the selection.
    /// </summary>
    public IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)> AppTime(DayAppRow row) => row.Time;

    /// <summary>Moves the playhead to the first capture kept at or after a moment.</summary>
    public void GoTo(DateTimeOffset time)
    {
        Stop();
        var index = Enumerable.Range(0, Captures.Count).FirstOrDefault(i => Captures[i].Time >= time && !Captures[i].PendingDelete, -1);
        if (index >= 0)
            MoveTo(index);
    }

    // --- the time a control reaches ------------------------------------------------------------

    /// <summary>The time shown as reached on the timeline (seconds of the day), or null.</summary>
    public IReadOnlyList<(double Start, double End)>? ReachSeconds
    {
        get
        {
            foreach (var source in new[] { ReachSource.Menu, ReachSource.Pointer, ReachSource.Keyboard })
                if (_reach.TryGetValue(source, out var ranges))
                    return ranges.Select(r => (SecondsOf(r.Start), SecondsOf(r.End))).ToList();
            return null;
        }
    }

    /// <summary>Shows on the timeline what a row's control reaches (<paramref name="part"/>: "onTask", "project", or the whole row).</summary>
    public void ShowReach(ReachSource source, object? row, string? part)
    {
        if (row is not null && ReachOf(row, part) is { } ranges)
            _reach[source] = ranges;
        else
            _reach.Remove(source);
        TimelineChanged?.Invoke();
    }

    /// <summary>Shows a stretch of time as reached (what a row's menu acts on), or stops showing it (null).</summary>
    public void ShowReach(ReachSource source, (DateTimeOffset Start, DateTimeOffset End)? range) =>
        ShowReach(source, range is { } r ? [r] : (IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)>?)null);

    /// <summary>Shows stretches of time as reached, or stops showing them (null).</summary>
    public void ShowReach(ReachSource source, IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)>? ranges)
    {
        if (ranges is not null)
            _reach[source] = ranges;
        else
            _reach.Remove(source);
        TimelineChanged?.Invoke();
    }

    private IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)>? ReachOf(object row, string? part) => (row, part) switch
    {
        (ProgramMarksRow { Program: not null } marks, "onTask" or "project") => marks.Time,
        (DayAppRow app, _) => app.Time,
        (SegmentRow segment, _) => [(segment.From, segment.To)],
        (TimeLogRow log, _) => BlocksOf(log.ProjectId, null),
        (SuggestionGroupRow group, _) => group.Stretches.Select(s => (s.Start, s.End)).ToList(),
        (SuggestionRow stretch, _) => [(stretch.Suggestion.Start, stretch.Suggestion.End)],
        (BreakRow breakRow, _) => [(breakRow.Break.Start, breakRow.Break.End)],
        (MarkedRange marked, _) => [(marked.Start, marked.End)],
        _ => null,
    };

    private static List<(DateTimeOffset Start, DateTimeOffset End)> Clip(IEnumerable<(DateTimeOffset Start, DateTimeOffset End)> ranges,
        (DateTimeOffset Start, DateTimeOffset End) within) =>
        ranges.Select(r => (Start: r.Start > within.Start ? r.Start : within.Start, End: r.End < within.End ? r.End : within.End))
            .Where(r => r.End > r.Start)
            .ToList();

    /// <summary>A project's blocks (or, for null, the time with none), within a range if one is given.</summary>
    private List<(DateTimeOffset Start, DateTimeOffset End)> BlocksOf(long? projectId, (DateTimeOffset Start, DateTimeOffset End)? within)
    {
        var (start, end) = within ?? (_projectTime.Blocks.Count > 0 ? _projectTime.Blocks[0].Start : DateTimeOffset.MinValue,
            _projectTime.Blocks.Count > 0 ? _projectTime.Blocks[^1].End : DateTimeOffset.MinValue);
        var ranges = new List<(DateTimeOffset Start, DateTimeOffset End)>();
        if (projectId is { } id)
        {
            foreach (var block in _projectTime.Blocks.Where(b => b.ProjectId == id))
            {
                var (from, to) = within is null ? (block.Start, block.End)
                    : (block.Start > start ? block.Start : start, block.End < end ? block.End : end);
                if (to > from)
                    ranges.Add((from, to));
            }
            return ranges;
        }
        // No project: what's between the blocks.
        var cursor = start;
        foreach (var block in _projectTime.Blocks)
        {
            if (block.End <= cursor || block.Start >= end)
                continue;
            if (block.Start > cursor)
                ranges.Add((cursor, block.Start));
            cursor = block.End;
        }
        if (cursor < end)
            ranges.Add((cursor, end));
        return ranges;
    }
}
