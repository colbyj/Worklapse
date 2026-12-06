using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Worklapse.App.Controls;
using Worklapse.App.Theming;
using Worklapse.Core.History;
using Worklapse.Core.Projects;

namespace Worklapse.App.ViewModels;

/// <summary>A project to pick in Day review's lists and menus; <see cref="IsNone"/> for "None".</summary>
public sealed record ProjectOption(long? Id, string Name, IBrush Brush, string Category)
{
    public bool IsNone => Id is null;
    public override string ToString() => Name;
}

/// <summary>
/// An app or site with its two marks, On-task and Project, which Day review saves as soon as they change. Both mark the
/// row's own time on this day by hand (<see cref="Time"/>), as Mark Time as and Set Project do; the app's or site's
/// defaults on every day (its classification and its project link) are set from the row's menu.
/// </summary>
public abstract partial class ProgramMarksRow : ObservableObject
{
    private readonly Action<IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)>, bool>? _markTime;
    private readonly Action<IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)>, ProjectOption>? _setProject;
    private bool? _onTask;
    private ProjectOption? _project;
    private bool _isAtPlayhead;

    /// <param name="onTask">How the row's time counts now: on-task, off-task, or null when it's unclassified or mixed.</param>
    /// <param name="project">The project over all of the row's time; null when it can't be one choice (partly under one project).</param>
    protected ProgramMarksRow(ProgramKey? program, IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)> time, bool? onTask,
        ProjectOption? project, Action<IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)>, bool>? markTime,
        Action<IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)>, ProjectOption>? setProject)
    {
        Program = program;
        Time = time;
        _onTask = onTask;
        _project = project;
        _markTime = markTime;
        _setProject = setProject;
    }

    /// <summary>Null for idle or unrecorded time, which has neither mark.</summary>
    public ProgramKey? Program { get; }

    /// <summary>The row the playhead is in: marked with a red arrow.</summary>
    public bool IsAtPlayhead
    {
        get => _isAtPlayhead;
        set => SetProperty(ref _isAtPlayhead, value);
    }

    public bool HasProgram => Program is not null;

    /// <summary>The time both marks set: the row's own, on this day only.</summary>
    public IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)> Time { get; }

    /// <summary>
    /// The row's time on-task (true), off-task (false), or unclassified or mixed (null, shown as a dash). Checking or
    /// clearing it marks that time by hand; a click on a dash checks it (a check box left to itself would clear it).
    /// </summary>
    public bool? OnTask
    {
        get => _onTask;
        set
        {
            if (value is not { } chosen || Program is null)
                return;
            if (_onTask is null)
                chosen = true;
            _onTask = chosen;
            OnPropertyChanged();
            OnPropertyChanged(nameof(OnTaskTip));
            _markTime?.Invoke(Time, chosen);
        }
    }

    /// <summary>The check box's tooltip: what it marks, and how that time counts now.</summary>
    public string OnTaskTip => Program is not { } program ? ""
        : $"{OnTaskState}. Checked: on-task, clear: off-task, for this {(this is SegmentRow ? "stretch" : $"day's {program.Name}")} only. "
          + $"Right-click to set {program.Name}'s default for every day.";

    /// <summary>The project box's tooltip.</summary>
    public string ProjectTip => Program is not { } program ? ""
        : $"The project of this {(this is SegmentRow ? "stretch" : $"day's {program.Name}")} only, set by hand. "
          + $"Right-click to link {program.Name} to a project on every day.";

    private string OnTaskState => _onTask switch
    {
        true => "On-task",
        false => "Off-task",
        null => "Unclassified or mixed",
    };

    public ProjectOption? Project
    {
        get => _project;
        set
        {
            // A list that loses its selection hands back null: that isn't a choice.
            if (value is null || value == _project)
                return;
            _project = value;
            OnPropertyChanged();
            if (Program is not null)
                _setProject?.Invoke(Time, value);
        }
    }
}

/// <summary>An app or site used on the day, on the Apps tab.</summary>
public sealed class DayAppRow(ProgramKey program, TimeSpan active, IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)> time,
    bool? onTask, ProjectOption? project, Action<IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)>, bool> markTime,
    Action<IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)>, ProjectOption> setProject)
    : ProgramMarksRow(program, time, onTask, project, markTime, setProject)
{
    private TimeSpan? _inSelection;

    public string Name => Program!.Value.Name;
    public string ActiveText => DurationText.Of(active);

    /// <summary>Its active time inside the selection; null when it has none there (or nothing is selected).</summary>
    public TimeSpan? InSelection
    {
        get => _inSelection;
        set
        {
            if (SetProperty(ref _inSelection, value))
            {
                OnPropertyChanged(nameof(IsPicked));
                OnPropertyChanged(nameof(SelectionText));
            }
        }
    }

    /// <summary>Used in the selection: its row is tinted, as the segments inside it are.</summary>
    public bool IsPicked => _inSelection is not null;

    public string SelectionText => _inSelection is { } t ? DurationText.Of(t) : "";
}

/// <summary>
/// A recorded segment on the Segments tab: one app or site in a row, or idle, or not recorded. Its Project and On-task
/// mark that stretch of time only (by hand).
/// </summary>
public sealed class SegmentRow(DateTimeOffset from, DateTimeOffset to, string range, string name, ProgramKey? program, bool? onTask,
    ProjectOption? project, Action<IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)>, bool>? markTime,
    Action<IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)>, ProjectOption>? setProject)
    : ProgramMarksRow(program, [(from, to)], onTask, project, markTime, setProject)
{
    private bool _isPicked;

    public DateTimeOffset From => from;
    public DateTimeOffset To => to;
    public string RangeText => range;
    public string Name => name;

    /// <summary>Inside the selection (on the day's list).</summary>
    public bool IsPicked
    {
        get => _isPicked;
        set => SetProperty(ref _isPicked, value);
    }

    /// <summary>Idle or not recorded time marked with a project (by hand): shown without a list to change it in.</summary>
    public bool ShowsProjectName => !HasProgram && Project is not { IsNone: true };
    public string ProjectName => Project?.Name ?? "Mixed";
    public IBrush ProjectBrush => Project?.Brush ?? Brushes.Transparent;

    /// <summary>h:mm, as on the Projects tab; seconds for a segment under a minute.</summary>
    public string LengthText => to - from < TimeSpan.FromMinutes(1) ? DurationText.Of(to - from) : ProjectTimes.Hm(to - from);
    public FontStyle NameStyle => HasProgram ? FontStyle.Normal : FontStyle.Italic;
}

/// <summary>
/// A project's time on the day, on the Time Log tab, with its note for the day. Logged is typed (h:mm); both are saved
/// to the timesheet.
/// </summary>
public sealed partial class TimeLogRow : ObservableObject
{
    private readonly Func<TimeLogRow, string, string> _saveNote;
    private readonly Func<TimeLogRow, string, string> _saveLogged;
    private string _noteText;
    private string _loggedText;

    public TimeLogRow(long projectId, string name, IBrush brush, TimeSpan assigned, string note, TimeSpan? logged,
        Func<TimeLogRow, string, string> saveNote, Func<TimeLogRow, string, string> saveLogged)
    {
        ProjectId = projectId;
        Name = name;
        Brush = brush;
        AssignedText = ProjectTimes.Hm(assigned);
        _noteText = note;
        _loggedText = logged is { } l ? ProjectTimes.Hm(l) : "";
        _saveNote = saveNote;
        _saveLogged = saveLogged;
    }

    public long ProjectId { get; }
    public string Name { get; }
    public IBrush Brush { get; }
    public string AssignedText { get; }

    public string NoteText
    {
        get => _noteText;
        set
        {
            value ??= "";
            if (value == _noteText)
                return;
            _noteText = _saveNote(this, value);
            Dispatcher.UIThread.Post(() => OnPropertyChanged(nameof(NoteText)));
        }
    }

    public string LoggedText
    {
        get => _loggedText;
        set
        {
            value ??= "";
            if (value == _loggedText)
                return;
            // Saved as typed when it reads as a time; shown back the way it's stored (or as it was, if it doesn't read).
            _loggedText = _saveLogged(this, value);
            Dispatcher.UIThread.Post(() => OnPropertyChanged(nameof(LoggedText)));
        }
    }
}

internal static class ProjectTimes
{
    /// <summary>"4:45": hours and minutes, as on a timesheet.</summary>
    public static string Hm(TimeSpan time)
    {
        var minutes = (int)Math.Round(time.TotalMinutes);
        return $"{minutes / 60}:{minutes % 60:00}";
    }

    /// <summary>Reads "4:45", "4.75", "4,75", "4h45", "45m" or "4" (hours); null when it doesn't read.</summary>
    public static TimeSpan? ParseDuration(string text)
    {
        text = text.Trim().ToLowerInvariant().Replace(" ", "");
        if (text.Length == 0)
            return null;
        if (text.Split(':') is [var h, var m] && int.TryParse(h, out var hours) && int.TryParse(m, out var mins) && mins is >= 0 and < 60 && hours >= 0)
            return new TimeSpan(hours, mins, 0);
        if (text.EndsWith('m') && !text.Contains('h') && int.TryParse(text[..^1], out var onlyMinutes) && onlyMinutes >= 0)
            return TimeSpan.FromMinutes(onlyMinutes);
        if (text.Split('h') is [var hh, var mm] && int.TryParse(hh, out var h2) && h2 >= 0)
        {
            mm = mm.TrimEnd('m');
            if (mm.Length == 0)
                return TimeSpan.FromHours(h2);
            if (int.TryParse(mm, out var m2) && m2 is >= 0 and < 60)
                return new TimeSpan(h2, m2, 0);
        }
        if (double.TryParse(text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var decimalHours) && decimalHours >= 0 && decimalHours < 100)
            return TimeSpan.FromMinutes(Math.Round(decimalHours * 60));
        return null;
    }

    /// <summary>Reads a time of day: "15:10", "1510", "3:10 pm", "3pm"; null when it doesn't read.</summary>
    public static TimeOnly? ParseClock(string text)
    {
        text = text.Trim();
        // "%H", not "H": a one-letter format is read as a standard one, and "H" isn't one (TryParseExact throws).
        string[] formats = ["H:mm", "HH:mm", "Hmm", "HHmm", "%H", "h:mm tt", "h:mmtt", "h tt", "htt", "H.mm", "H:mm:ss"];
        if (TimeOnly.TryParseExact(text, formats, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var exact))
            return exact;
        if (TimeOnly.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var loose))
            return loose;
        return null;
    }
}

public sealed partial class DayReviewViewModel
{
    private ProjectStore? _projectStore;
    private ProjectTime _projectTime = ProjectTime.Empty;
    private List<ProjectSpan> _handSpans = [];
    private Dictionary<long, Project> _projectsById = [];
    private Dictionary<long, Category> _categoriesById = [];
    private bool _loadingDayNote;

    private ProjectStore Projects => _projectStore ??= new ProjectStore(_history.Database);

    /// <summary>The projects lane above the activity.</summary>
    public IReadOnlyList<ProjectLaneBlock> ProjectLane { get; private set; } = [];

    /// <summary>"None", then every project not archived (plus archived ones still linked), for the lists.</summary>
    [ObservableProperty] private IReadOnlyList<ProjectOption> _projectOptions = [];

    /// <summary>The projects to set a selection to (not archived), for menus.</summary>
    public IReadOnlyList<ProjectOption> AssignableProjects => ProjectOptions.Where(o => !o.IsNone && !IsArchived(o.Id)).ToList();

    [ObservableProperty] private bool _isSidePanelOpen = true;

    /// <summary>The labelling tab: 0 Suggestions, 1 Apps, 2 Segments.</summary>
    [ObservableProperty] private int _panelTab;

    private const int SuggestionsTab = 0;

    /// <summary>Review, under the labelling: Time Log and Marked, open or folded to a bar with their totals.</summary>
    [ObservableProperty] private bool _isReviewOpen;

    /// <summary>Review's tab: 0 Time Log, 1 Marked.</summary>
    [ObservableProperty] private int _reviewTab;

    [RelayCommand]
    private void ToggleReview() => IsReviewOpen = !IsReviewOpen;

    public ObservableCollection<DayAppRow> AppRows { get; } = [];

    /// <summary>The day's recorded segments, first capture to last, for the Recorded Segments tab.</summary>
    public ObservableCollection<SegmentRow> DaySegments { get; } = [];
    public ObservableCollection<TimeLogRow> TimeLogRows { get; } = [];
    [ObservableProperty] private string _appsTotalText = "";
    [ObservableProperty] private string _assignedTotalText = "";
    [ObservableProperty] private string _loggedTotalText = "";

    /// <summary>Over the labelling: how much of the day's active time has no project yet.</summary>
    [ObservableProperty] private string _unlabelledText = "";

    /// <summary>How much of the day's active time has a project, out of 100.</summary>
    [ObservableProperty] private double _labelledPercent;

    /// <summary>The day's note, saved when the box loses the focus.</summary>
    [ObservableProperty] private string _dayNote = "";

    // --- the selection panel ---------------------------------------------------------------------

    [ObservableProperty] private string _selectionStartText = "";
    [ObservableProperty] private string _selectionEndText = "";
    [ObservableProperty] private string _selectionLengthText = "";

    // The ends of the selection, typed: applied when the box loses the focus; shown back as they are when they don't read.
    partial void OnSelectionStartTextChanged(string value) => ApplyTypedSelection(value, start: true);

    partial void OnSelectionEndTextChanged(string value) => ApplyTypedSelection(value, start: false);

    private bool _showingSelection;

    private void ApplyTypedSelection(string text, bool start)
    {
        if (_showingSelection || _selection.Range is not { } range)
            return;
        if (ProjectTimes.ParseClock(text) is { } clock)
        {
            // A time before the day starts is in the early hours after its date.
            var at = TimeAt(clock.ToTimeSpan().TotalSeconds + (clock < _history.DayStart ? 24 * 3600 : 0));
            var (s, e) = start ? (at, range.End) : (range.Start, at);
            // An end typed earlier than the start means the next day's early hours rarely; treat it as a mistake.
            if (e > s)
            {
                SelectRange(s, e);
                return;
            }
        }
        Dispatcher.UIThread.Post(ShowSelection);
    }

    /// <summary>Sets the selection to a project by hand (a phone call while away counts too).</summary>
    [RelayCommand]
    private void SetSelectionProject(long projectId)
    {
        if (_selection.Range is { } range)
            SetProject(range, projectId);
    }

    /// <summary>The selection ends up with no project, whatever its apps are linked to.</summary>
    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void ClearSelectionProject()
    {
        if (_selection.Range is { } range)
            SetProject(range, null);
    }

    partial void OnDayNoteChanged(string value)
    {
        if (!_loadingDayNote)
            Edit("Day Note", () => Projects.SetDayNote(Day.Day, value));
    }

    // --- building -------------------------------------------------------------------------------

    /// <summary>
    /// Works out the day's projects again: after the day is (re)loaded, or a range is set, or a note or logged time
    /// changes. Links and on-task marks need the day reloaded first (they come with the captures). After an edit
    /// (<paramref name="edited"/>), suggestions worked out again wait to be shown.
    /// </summary>
    private void RebuildProjects(bool edited = true)
    {
        if (edited)
            _holdSuggestions = true;
        var (dayStart, dayEnd) = _history.DayRange(Day.Day);
        _categoriesById = Projects.GetCategories().ToDictionary(c => c.Id);
        _projectsById = Projects.GetProjects().ToDictionary(p => p.Id);
        _handSpans = Projects.GetSpans(dayStart, dayEnd);
        _projectTime = ProjectTimeline.Build(Captures, _handSpans, dayStart, dayEnd, _maxCaptureLength);
        var unlabelled = _projectTime.Unassigned.Active;
        UnlabelledText = _projectTime.Active == TimeSpan.Zero ? "Nothing active to label"
            : unlabelled == TimeSpan.Zero ? "All active time has a project" : $"{ProjectTimes.Hm(unlabelled)} active without a project";
        LabelledPercent = _projectTime.Active == TimeSpan.Zero ? 100 : 100 * (1 - unlabelled / _projectTime.Active);

        // Lists: every project not archived, and archived ones something on this day is linked to or marked with.
        var linked = Captures.SelectMany(c => new[] { c.AppProjectId, c.SiteProjectId, c.RuleProjectId }).Where(id => id is not null).Select(id => id!.Value).ToHashSet();
        linked.UnionWith(_projectTime.Blocks.Select(b => b.ProjectId));
        var options = new List<ProjectOption> { new(null, "None", Avalonia.Media.Brushes.Transparent, "") };
        options.AddRange(_projectsById.Values
            .Where(p => !p.Archived || linked.Contains(p.Id))
            .OrderBy(p => p.CategoryId is { } c && _categoriesById.TryGetValue(c, out var cat) ? cat.Name : "￿", StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(p => new ProjectOption(p.Id, p.Archived ? $"{p.Name} (archived)" : p.Name, BrushOf(p.Id),
                p.CategoryId is { } c && _categoriesById.TryGetValue(c, out var cat) ? cat.Name : "")));
        ProjectOptions = options;
        OnPropertyChanged(nameof(AssignableProjects));

        BuildProjectLane();
        WidenViewForHandSpans();

        BuildAppRows(AppRows, dayStart, dayEnd);
        AppsTotalText = DurationText.Of(SpanSummary.For(Captures, dayStart, dayEnd, _maxCaptureLength).Active);
        BuildDaySegments();
        BuildTimeLog();
        _loadingDayNote = true;
        DayNote = Projects.GetDayNote(Day.Day);
        _loadingDayNote = false;

        // The rows pointed at are new ones now; what they reached may have changed.
        _reach.Clear();
        MarkPlayheadRows();
        SelectionChanged();
        // What has a project changed, so the suggestions may have too.
        RefreshSuggestions();
    }

    /// <summary>Time set by hand outside the recording (an evening call) widens the timeline to show it.</summary>
    private void WidenViewForHandSpans()
    {
        var (start, end) = View;
        var (dayStart, dayEnd) = _history.DayRange(Day.Day);
        foreach (var span in _handSpans.Where(s => s.ProjectId is not null))
        {
            start = Math.Min(start, Math.Floor(Math.Max(SecondsOf(dayStart), SecondsOf(span.Start)) / 1800) * 1800);
            end = Math.Max(end, Math.Ceiling(Math.Min(SecondsOf(dayEnd), SecondsOf(span.End)) / 1800) * 1800);
        }
        View = (start, end);
    }

    /// <summary>The apps and sites used from start to end, longest first.</summary>
    private void BuildAppRows(ICollection<DayAppRow> rows, DateTimeOffset start, DateTimeOffset end)
    {
        rows.Clear();
        foreach (var (program, time) in SpanSummary.ByProgram(Captures, start, end, _maxCaptureLength))
        {
            var ranges = Clip(MarkReach.TimeOf(Captures, program, _maxCaptureLength), (start, end));
            rows.Add(new DayAppRow(program, time, ranges, TaskOf(ranges), ProjectOf(ranges), MarkTimeSoon, SetProjectSoon));
        }
    }

    /// <summary>
    /// The whole day's segments, from the first capture to the end of the last, or further for time set to a project
    /// while nothing was recorded (an evening call).
    /// </summary>
    private void BuildDaySegments()
    {
        DaySegments.Clear();
        DateTimeOffset? start = Captures.Count > 0 ? Captures[0].Time : null;
        DateTimeOffset? end = Captures.Count > 0 ? _timeline.End(Captures.Count - 1) : null;
        var (dayStart, dayEnd) = _history.DayRange(Day.Day);
        foreach (var span in _handSpans.Where(s => s.ProjectId is not null))
        {
            var (from, to) = (span.Start > dayStart ? span.Start : dayStart, span.End < dayEnd ? span.End : dayEnd);
            if (start is null || from < start) start = from;
            if (end is null || to > end) end = to;
        }
        if (start is { } s && end is { } e && e > s)
            BuildSegments((s, e), DaySegments);
    }

    /// <summary>The day's projects as the Timesheet lists them: by their first block, then those with only a note or logged time.</summary>
    private void BuildTimeLog()
    {
        TimeLogRows.Clear();
        var notes = Projects.GetNotes(Day.Day, Day.Day.AddDays(1)).ToDictionary(n => n.ProjectId, n => n.Text);
        var logged = Projects.GetLogged(Day.Day, Day.Day.AddDays(1)).ToDictionary(l => l.ProjectId, l => l.Logged);
        var order = _projectTime.Blocks.Select(b => b.ProjectId).Concat(notes.Keys.Order()).Concat(logged.Keys.Order()).Distinct();
        foreach (var id in order)
        {
            var assigned = _projectTime.Totals.TryGetValue(id, out var totals) ? totals.Assigned : TimeSpan.Zero;
            TimeLogRows.Add(new TimeLogRow(id, NameOf(id), BrushOf(id), assigned, notes.GetValueOrDefault(id, ""),
                logged.TryGetValue(id, out var l) ? l : null, SaveNote, SaveLogged));
        }
        UpdateTimeLogTotals(logged.Values);
    }

    private void UpdateTimeLogTotals(IEnumerable<TimeSpan> logged)
    {
        AssignedTotalText = ProjectTimes.Hm(_projectTime.Totals.Values.Aggregate(TimeSpan.Zero, (sum, t) => sum + t.Assigned));
        LoggedTotalText = ProjectTimes.Hm(logged.Aggregate(TimeSpan.Zero, (sum, t) => sum + t));
    }

    /// <summary>Saves a project's note for the day as typed (empty clears it); returns the text to show.</summary>
    private string SaveNote(TimeLogRow row, string typed)
    {
        if (!StillThere(row))
            return row.NoteText;
        var note = typed.Trim();
        Edit($"Note: {row.Name}", () => Projects.SetNote(Day.Day, row.ProjectId, note));
        return note;
    }

    /// <summary>Saves a project's logged time from what was typed; returns the text to show.</summary>
    private string SaveLogged(TimeLogRow row, string typed)
    {
        if (!StillThere(row))
            return row.LoggedText;
        var current = Projects.GetLogged(Day.Day, Day.Day.AddDays(1)).FirstOrDefault(l => l.ProjectId == row.ProjectId)?.Logged;
        if (string.IsNullOrWhiteSpace(typed))
        {
            Edit($"Logged: {row.Name}", () => Projects.SetLogged(Day.Day, row.ProjectId, null));
            current = null;
        }
        else if (ProjectTimes.ParseDuration(typed) is { } value)
        {
            Edit($"Logged: {row.Name}", () => Projects.SetLogged(Day.Day, row.ProjectId, value));
            current = value;
        }
        UpdateTimeLogTotals(Projects.GetLogged(Day.Day, Day.Day.AddDays(1)).Select(l => l.Logged));
        return current is { } shown ? ProjectTimes.Hm(shown) : "";
    }

    /// <summary>Whether a row's project still exists; one deleted in Settings meanwhile takes its row away instead.</summary>
    private bool StillThere(TimeLogRow row)
    {
        if (Projects.ProjectExists(row.ProjectId))
            return true;
        Dispatcher.UIThread.Post(() => RebuildProjects());
        return false;
    }

    /// <summary>Marks the day's rows inside the selection, and shows its ends.</summary>
    private void SelectionChanged()
    {
        ClearSelectionProjectCommand.NotifyCanExecuteChanged();
        foreach (var row in DaySegments)
            row.IsPicked = _selection.Contains(row.From, row.To);
        foreach (var marked in MarkedRanges)
            marked.IsPicked = _selection.Contains(marked.Start, marked.End);
        var inSelection = _selection.Range is { } selected
            ? SpanSummary.ByProgram(Captures, selected.Start, selected.End, _maxCaptureLength).ToDictionary(p => p.Program, p => p.Time)
            : [];
        foreach (var app in AppRows)
            app.InSelection = inSelection.TryGetValue(app.Program!.Value, out var time) ? time : null;
        MarkSelectedSuggestions();
        UpdateSelectionFills();
        if (_selection.Range is not { } range)
            return;

        ShowSelection();
        SelectionLengthText = ProjectTimes.Hm(range.End - range.Start);
    }

    /// <summary>Shows the selection's ends in the boxes, without that counting as typing.</summary>
    private void ShowSelection()
    {
        if (_selection.Range is not { } range)
            return;
        _showingSelection = true;
        SelectionStartText = ClockShort(range.Start);
        SelectionEndText = ClockShort(range.End);
        _showingSelection = false;
    }

    /// <summary>
    /// A range as segments: each app or site in a row (repeated when switching back), idle stretches, and time
    /// nothing was recorded.
    /// </summary>
    private void BuildSegments((DateTimeOffset Start, DateTimeOffset End) range, ICollection<SegmentRow> segments)
    {
        var cursor = range.Start;
        (DateTimeOffset From, DateTimeOffset To, CaptureRecord Capture)? run = null;

        // Time not recorded: a row for each stretch of it set to a project (a call while away), and for what's between.
        void Gap(DateTimeOffset to)
        {
            var from = cursor;
            foreach (var span in _handSpans.Where(s => s.ProjectId is not null && s.End > from && s.Start < to))
            {
                if (span.Start - from >= TimeSpan.FromSeconds(1))
                    segments.Add(Segment(from, span.Start, null));
                var (start, end) = (span.Start > from ? span.Start : from, span.End < to ? span.End : to);
                segments.Add(Segment(start, end, null));
                from = end;
            }
            if (to - from >= TimeSpan.FromSeconds(1))
                segments.Add(Segment(from, to, null));
        }

        void Flush()
        {
            if (run is not { } r)
                return;
            segments.Add(Segment(r.From, r.To, r.Capture));
            cursor = r.To;
            run = null;
        }

        for (var i = 0; i < Captures.Count; i++)
        {
            var c = Captures[i];
            var from = c.Time;
            var to = _timeline.End(i);
            if (to <= range.Start || from >= range.End)
                continue;
            if (from < range.Start) from = range.Start;
            if (to > range.End) to = range.End;

            if (run is { } r && r.To == from && DayTimeline.SameRun(r.Capture, c))
            {
                run = (r.From, to, r.Capture);
                continue;
            }
            Flush();
            Gap(from);
            cursor = from;
            run = (from, to, c);
        }
        Flush();
        Gap(range.End);
    }

    /// <summary>The site, else the app, a capture shows; null for idle or marked for deletion.</summary>
    private static ProgramKey? ProgramOf(CaptureRecord c) => !c.IsActive || c.PendingDelete ? null
        : c.Site is { } site ? new ProgramKey(ProgramKind.Site, site)
        : c.AppName is { } app ? new ProgramKey(ProgramKind.App, app) : null;

    /// <summary>A segment from..to of what a capture shows, or of time not recorded (no capture).</summary>
    private SegmentRow Segment(DateTimeOffset from, DateTimeOffset to, CaptureRecord? capture)
    {
        if (capture is not { } c)
            return new SegmentRow(from, to, RangeText(from, to), "Not recorded", null, null, ProjectOf([(from, to)]), null, null);
        var program = ProgramOf(c);
        var name = c.PendingDelete ? "Marked for deletion" : !c.IsActive ? "Idle" : program?.Name ?? "Unknown";
        var onTask = program is null ? null : TaskOf([(from, to)]);
        return new SegmentRow(from, to, RangeText(from, to), name, program, onTask, ProjectOf([(from, to)]), MarkTimeSoon, SetProjectSoon);
    }

    /// <summary>An app's or site's default classification (every day), as the day's captures carry it; null: unclassified.</summary>
    public bool? DefaultOf(ProgramKey program)
    {
        foreach (var c in Captures)
        {
            if (program.Kind == ProgramKind.Site && c.Site == program.Name)
                return c.SiteOnTask;
            if (program.Kind == ProgramKind.App && string.Equals(c.AppName, program.Name, StringComparison.OrdinalIgnoreCase))
                return c.AppOnTask;
        }
        return null;
    }

    /// <summary>A program's own project link (every day), as the day's captures carry it.</summary>
    public long? LinkOf(ProgramKey program)
    {
        foreach (var c in Captures)
        {
            if (program.Kind == ProgramKind.Site && c.Site == program.Name)
                return c.SiteProjectId;
            if (program.Kind == ProgramKind.App && string.Equals(c.AppName, program.Name, StringComparison.OrdinalIgnoreCase))
                return c.AppProjectId;
        }
        return null;
    }

    /// <summary>
    /// How the active captures starting in stretches of time count (<see cref="CaptureRecord.Task"/>): on-task or off-task
    /// when all of them are, otherwise null (unclassified, mixed, or none).
    /// </summary>
    private bool? TaskOf(IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)> ranges)
    {
        bool? seen = null;
        foreach (var c in Captures)
        {
            if (!c.IsActive || c.PendingDelete || !ranges.Any(r => c.Time >= r.Start && c.Time < r.End))
                continue;
            if (c.Task is not { } task || (seen is { } before && before != task))
                return null;
            seen = task;
        }
        return seen;
    }

    /// <summary>
    /// The project stretches of time are marked with: the one project over all of them, None over none of them, null
    /// (mixed) when they're partly one project and partly another or none.
    /// </summary>
    private ProjectOption? ProjectOf(IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)> ranges)
    {
        var (covered, length) = (TimeSpan.Zero, TimeSpan.Zero);
        long? project = null;
        var several = false;
        foreach (var (from, to) in ranges)
        {
            length += to - from;
            foreach (var block in _projectTime.Blocks)
            {
                var overlap = (block.End < to ? block.End : to) - (block.Start > from ? block.Start : from);
                if (overlap <= TimeSpan.Zero)
                    continue;
                covered += overlap;
                several |= project is { } seen && seen != block.ProjectId;
                project = block.ProjectId;
            }
        }
        if (covered == TimeSpan.Zero)
            return OptionOf(null);
        return several || covered < length ? null : OptionOf(project);
    }

    /// <summary>Sets a row's time to a project by hand, or to no project (this day only), not the app's link.</summary>
    private void SetProjectSoon(IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)> ranges, ProjectOption project) =>
        Dispatcher.UIThread.Post(() => SetProject(ranges, project.Id));

    /// <summary>Marks a row's time on-task or off-task by hand (this day only), as Mark Time as does.</summary>
    private void MarkTimeSoon(IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)> ranges, bool onTask) =>
        Dispatcher.UIThread.Post(() => SetTaskMark(ranges, onTask));

    /// <summary>
    /// Links an app or site to a project, or unlinks it (null): every day, its time not set to a project by hand or by a
    /// window title rule. The day is reloaded to show it.
    /// </summary>
    public void LinkProgram(ProgramKey program, long? projectId)
    {
        Edit(projectId is { } id ? $"Link {program.Name} on Every Day to {NameOf(id)}" : $"Unlink {program.Name}", () => _history.SetProject(program, projectId));
        Reload(Current >= 0 && Current < Captures.Count ? Captures[Current].Id : null);
    }

    private ProjectOption OptionOf(long? projectId) =>
        ProjectOptions.FirstOrDefault(o => o.Id == projectId) ?? ProjectOptions[0];

    private bool IsArchived(long? id) => id is { } value && _projectsById.TryGetValue(value, out var p) && p.Archived;

    private string NameOf(long projectId) => _projectsById.TryGetValue(projectId, out var p) ? p.Name : "Deleted project";

    private IBrush BrushOf(long? projectId) => projectId is { } id && _projectsById.TryGetValue(id, out var p)
        ? ProjectColors.Brush(ProjectStore.ColorOf(p, _categoriesById))
        : AppBrushes.NotRecorded;

    /// <summary>A project's colour, faint, as a suggested stretch is filled.</summary>
    private IBrush TintOf(long projectId) =>
        BrushOf(projectId) is ISolidColorBrush solid ? new SolidColorBrush(solid.Color, TimelineControl.SuggestedTint) : Brushes.Transparent;

    /// <summary>"09:08 – 09:10".</summary>
    internal static string RangeText(DateTimeOffset from, DateTimeOffset to) => $"{ClockShort(from)} – {ClockShort(to)}";

    private static string ClockShort(DateTimeOffset time) => time.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);
}
