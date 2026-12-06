using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Worklapse.App.Controls;
using Worklapse.App.Theming;
using Worklapse.Core.Diagnostics;
using Worklapse.Core.History;
using Worklapse.Core.Projects;
using Worklapse.Core.Settings;
using Worklapse.Core.Storage;
using Worklapse.Core.Suggestions;

namespace Worklapse.App.ViewModels;

/// <summary>
/// A day of the week: its timeline (on the axis the week shares, in seconds since midnight), totals, and how many
/// suggestions wait for a decision. Clicking it opens the day in Day review.
/// </summary>
public sealed record OverviewDayRow(
    DateOnly Day,
    string DayText,
    string SpanText,
    double AxisStart,
    double AxisEnd,
    IReadOnlyList<ProjectLaneBlock> Blocks,
    IReadOnlyList<TimelineSpan> Activity,
    double? Now,
    string RecordedText,
    string AssignedText,
    string LoggedText,
    IRelayCommand Open,
    int Suggestions = 0)
{
    public bool HasSuggestions => Suggestions > 0;
    public string SuggestionsText => Suggestions == 1 ? "1 suggestion" : $"{Suggestions} suggestions";
}

/// <summary>A day of the month grid; days of the neighbouring months only show their number.</summary>
public sealed record OverviewMonthCell(
    DateOnly Day,
    string NumberText,
    bool InMonth,
    bool IsToday,
    string RecordedText,
    string AssignedText,
    string LoggedText,
    IReadOnlyList<BarSegment> Bar,
    IRelayCommand Open,
    int Suggestions = 0)
{
    public bool HasSuggestions => Suggestions > 0;
    public string SuggestionsTip => Suggestions == 1 ? "1 suggestion to decide" : $"{Suggestions} suggestions to decide";
}

/// <summary>A value in the totals tree; zero shows as a dash.</summary>
public sealed record OverviewCell(string Text, bool IsZero);

/// <summary>
/// A line of the totals tree: a category (or "No category", or "No project") that expands and collapses, or a project
/// (or On-task / Off-task under "No project"). <see cref="Brush"/> is null for time without a project, drawn as an
/// empty square as in Day review.
/// </summary>
public sealed record OverviewTreeRow(
    string Name,
    IBrush? Brush,
    bool IsGroup,
    bool IsExpanded,
    IRelayCommand? Toggle,
    IReadOnlyList<OverviewCell> Cells,
    string AssignedText,
    string LoggedText)
{
    public bool HasBrush => Brush is not null;
    public Thickness Indent => IsGroup ? new Thickness(4, 0, 0, 0) : new Thickness(30, 0, 0, 0);
}

/// <summary>A project's note under a day in the notes list.</summary>
public sealed record OverviewNoteEntry(IBrush Brush, string Project, string Text);

/// <summary>A day with notes: its day note, and its projects' notes when expanded.</summary>
public sealed partial class OverviewNoteRow(DateOnly day, string dayNote, IReadOnlyList<OverviewNoteEntry> entries, bool expanded,
    Action<DateOnly, bool> expandedChanged) : ObservableObject
{
    public string DayText { get; } = day.ToString("ddd d", CultureInfo.CurrentCulture);
    public bool HasDayNote => dayNote.Length > 0;
    public string Text => HasDayNote ? dayNote : "No day note";
    public FontStyle TextStyle => HasDayNote ? FontStyle.Normal : FontStyle.Italic;
    public IReadOnlyList<OverviewNoteEntry> Entries => entries;
    public bool HasEntries => entries.Count > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsEntries))]
    private bool _isExpanded = expanded;

    public bool ShowsEntries => IsExpanded && HasEntries;

    [RelayCommand]
    private void Toggle() => IsExpanded = !IsExpanded;

    partial void OnIsExpandedChanged(bool value) => expandedChanged(day, value);
}

/// <summary>
/// The Overview, Worklapse's start view: a week of day timelines (or a month grid) over a tree of totals by category
/// and project, with the days' notes beside it.
/// </summary>
/// <param name="suggestionEngine">The app's one suggestion engine, shared with Day review.</param>
public sealed partial class OverviewViewModel(SettingsStore settings, SuggestionEngine suggestionEngine, Action<DateOnly> openDay)
    : PeriodViewModel<OverviewData>(settings, openDay)
{
    private const string NoCategoryKey = "category:none";
    private const string NoProjectKey = "noproject";

    private readonly HashSet<string> _collapsed = [];
    private readonly HashSet<DateOnly> _expandedNotes = [];

    // Counts the periods shown, so working out the suggestions of one shown before stops.
    private int _shown;

    /// <summary>What the Overview's three kinds of time mean, for their tooltips.</summary>
    public static string RecordedTip { get; } =
        "Recorded: time Worklapse captured your screen, active or idle, with a project or without one";
    public static string AssignedTip { get; } =
        "Assigned: time marked with a project, by its links or by ranges set by hand, idle or unrecorded time inside them included";
    public static string LoggedTip { get; } =
        "Logged: time entered in the Timesheet, what you bill or report";

    /// <summary>The weekdays' short names, Monday first, over the month grid.</summary>
    public static IReadOnlyList<string> WeekdayNames { get; } =
        Enumerable.Range(1, 7).Select(i => CultureInfo.CurrentCulture.DateTimeFormat.AbbreviatedDayNames[i % 7]).ToList();

    /// <summary>Week mode: the seven days.</summary>
    public ObservableCollection<OverviewDayRow> Days { get; } = [];

    /// <summary>Month mode: whole weeks, Monday first, covering the month.</summary>
    public ObservableCollection<OverviewMonthCell> MonthCells { get; } = [];

    /// <summary>The time axis the week's timelines share, in seconds since midnight (for the hours over them).</summary>
    [ObservableProperty] private double _axisStart = 8 * 3600;
    [ObservableProperty] private double _axisEnd = 18 * 3600;

    /// <summary>The tree's columns between the names and the totals: days in week mode, weeks in month mode.</summary>
    [ObservableProperty] private IReadOnlyList<string> _columns = [];
    public ObservableCollection<OverviewTreeRow> Tree { get; } = [];
    [ObservableProperty] private IReadOnlyList<OverviewCell> _assignedFooter = [];
    [ObservableProperty] private IReadOnlyList<OverviewCell> _recordedFooter = [];
    [ObservableProperty] private string _assignedTotalText = "";
    [ObservableProperty] private string _loggedTotalText = "";
    [ObservableProperty] private string _recordedTotalText = "";
    [ObservableProperty] private string _noProjectTotalText = "";

    public ObservableCollection<OverviewNoteRow> Notes { get; } = [];
    [ObservableProperty] private bool _hasNoNotes = true;

    /// <summary>Why the history couldn't be read; empty when it could.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    private string _errorText = "";

    public bool HasError => ErrorText.Length > 0;

    protected override OverviewData Load(string dataFolder, Period period, TimeSpan maxCaptureLength, TimeOnly dayStart) =>
        OverviewData.Load(dataFolder, period, maxCaptureLength, dayStart, Settings.Current);

    /// <summary>Shows why the period can't be read, and nothing of the one shown before (it isn't this one).</summary>
    protected override void ShowError(string message)
    {
        ErrorText = message;
        Days.Clear();
        MonthCells.Clear();
        Tree.Clear();
        Notes.Clear();
        HasNoNotes = true;
        AssignedFooter = RecordedFooter = [];
        AssignedTotalText = LoggedTotalText = RecordedTotalText = NoProjectTotalText = "";
    }

    protected override void Show(OverviewData data)
    {
        ErrorText = "";
        ShowDays(data);
        ShowMonth(data);
        ShowTree(data);
        ShowNotes(data);
        WorkOutSuggestions(data);
    }

    /// <summary>
    /// The counts shown first are those stored, which can be out of date (new captures, other labels learned since). So
    /// each shown day that has time without a project, or open suggestions from before, is worked out again in the
    /// background, newest first, and its count updated as it's done. A day nothing has changed in costs next to nothing.
    /// </summary>
    private async void WorkOutSuggestions(OverviewData data)
    {
        var shown = Interlocked.Increment(ref _shown);
        var settings = Settings.Current;
        if (!settings.SuggestProjects)
            return;
        var days = data.Days
            .Where(d => d.Extent is not null
                && (d.Time.Unassigned.Active > TimeSpan.Zero || data.Suggestions.GetValueOrDefault(d.Day) > 0))
            .Select(d => d.Day)
            .OrderByDescending(d => d)
            .ToList();
        foreach (var day in days)
        {
            StoredDay? worked;
            try
            {
                worked = await suggestionEngine.RefreshAsync(settings.DataFolder, data.DayStart, day, settings,
                    () => Volatile.Read(ref _shown) == shown && !IsDisposed);
            }
            catch (Exception ex)
            {
                Log.Error("Working out the Overview's suggestions failed.", ex);
                return;
            }
            if (worked is null || shown != _shown || IsDisposed)
                return;
            ShowSuggestionCount(data, day, worked.OpenCount);
        }
        // Working the days out (and training the classifier, the first time) allocated far more than it keeps.
        if (days.Count > 0)
            MemoryRelease.Soon();
    }

    private void ShowSuggestionCount(OverviewData data, DateOnly day, int count)
    {
        data.Suggestions[day] = count;
        for (var i = 0; i < Days.Count; i++)
            if (Days[i].Day == day && Days[i].Suggestions != count)
                Days[i] = Days[i] with { Suggestions = count };
        for (var i = 0; i < MonthCells.Count; i++)
            if (MonthCells[i].Day == day && MonthCells[i].Suggestions != count)
                MonthCells[i] = MonthCells[i] with { Suggestions = count };
    }

    private void ShowDays(OverviewData data)
    {
        Days.Clear();
        if (data.Period.Kind != PeriodKind.Week)
            return;

        // One axis for the week: the earliest start to the latest end, in whole hours (the latest end up to 25 hours
        // after midnight on the day the clocks go back, more on days that start after midnight). An empty week shows
        // the working day, or from the day's start if that's later.
        var midnights = data.Days.ToDictionary(d => d.Day, d => LocalDay.Midnight(d.Day));
        var extents = data.Days.Where(d => d.Extent is not null)
            .Select(d => (Start: Seconds(midnights[d.Day], d.Extent!.Value.First), End: Seconds(midnights[d.Day], d.Extent.Value.Last)))
            .ToList();
        var latestDayEnd = data.Days.Max(d => Seconds(midnights[d.Day], LocalDay.Range(d.Day, data.DayStart).End));
        var morning = Math.Max(8 * 3600.0, data.DayStart.ToTimeSpan().TotalSeconds);
        (AxisStart, AxisEnd) = extents.Count == 0 ? (morning, morning + 10 * 3600)
            : (Math.Floor(extents.Min(e => e.Start) / 3600) * 3600,
               Math.Min(latestDayEnd, Math.Ceiling(extents.Max(e => e.End) / 3600) * 3600));
        if (AxisEnd - AxisStart < 3600)
            AxisEnd = AxisStart + 3600;

        var today = LocalDay.Today(data.DayStart);
        foreach (var summary in data.Days)
        {
            var day = summary.Day;
            var midnight = midnights[day];
            var blocks = summary.Time.Blocks
                .Select(b => new ProjectLaneBlock(Seconds(midnight, b.Start), Seconds(midnight, b.End), data.Catalog.BrushOf(b.ProjectId), data.Catalog.NameOf(b.ProjectId)))
                .ToList();
            var activity = summary.Activity
                .Select(r => new TimelineSpan(Seconds(midnight, r.Start), Seconds(midnight, r.End), r.Kind switch
                {
                    ActivityKind.OnTask => TimelineKind.OnTask,
                    ActivityKind.OffTask => TimelineKind.OffTask,
                    ActivityKind.Unclassified => TimelineKind.Unclassified,
                    _ => TimelineKind.Idle,
                }, Marked: false))
                .ToList();
            var span = summary.Extent is { } extent ? $"{Clock(extent.First)} – {Clock(extent.Last)}" : "";
            double? now = day == today ? Seconds(midnight, DateTimeOffset.Now) : null;
            Days.Add(new OverviewDayRow(day, day.ToString("ddd d", CultureInfo.CurrentCulture), span, AxisStart, AxisEnd, blocks, activity, now,
                HmOrDash(summary.Time.Recorded), HmOrDash(summary.Time.Assigned), HmOrDash(data.LoggedByDay.GetValueOrDefault(day)),
                new RelayCommand(() => OpenDay(day)),
                data.Suggestions.GetValueOrDefault(day)));
        }
    }

    private void ShowMonth(OverviewData data)
    {
        MonthCells.Clear();
        if (data.Period.Kind != PeriodKind.Month)
            return;
        var today = LocalDay.Today(data.DayStart);
        var byDay = data.Days.ToDictionary(d => d.Day);
        for (var cursor = data.Period.GridStart; cursor < data.Period.GridEnd; cursor = cursor.AddDays(1))
        {
            var day = cursor; // each cell's command keeps its own day
            var number = day.Day.ToString(CultureInfo.CurrentCulture);
            if (!byDay.TryGetValue(day, out var summary))
            {
                MonthCells.Add(new OverviewMonthCell(day, number, data.Period.Contains(day), day == today, "", "", "", [], new RelayCommand(() => OpenDay(day))));
                continue;
            }
            var time = summary.Time;
            var bar = data.Catalog.ByCategory(time.Totals.Keys)
                .Select(g => new BarSegment(g.Projects.Sum(p => time.Totals[p].Assigned.TotalSeconds), ProjectCatalog.BrushOf(g.Category)))
                .Append(new BarSegment(time.Unassigned.Active.TotalSeconds, AppBrushes.NotRecorded, Hatched: true))
                .Where(s => s.Value > 0)
                .ToList();
            var logged = data.LoggedByDay.GetValueOrDefault(day);
            var empty = time.Recorded == TimeSpan.Zero && time.Assigned == TimeSpan.Zero && logged == TimeSpan.Zero;
            MonthCells.Add(new OverviewMonthCell(day, number, true, day == today,
                empty ? "" : HmOrDash(time.Recorded), empty ? "" : HmOrDash(time.Assigned), empty ? "" : HmOrDash(logged), bar,
                new RelayCommand(() => OpenDay(day)),
                data.Suggestions.GetValueOrDefault(day)));
        }
    }

    /// <summary>Category → project, a column per day (week) or week (month), then Assigned and Logged; then time without a project.</summary>
    private void ShowTree(OverviewData data)
    {
        var period = data.Period;
        var totals = data.Totals;
        var culture = CultureInfo.CurrentCulture;
        Columns = Enumerable.Range(0, period.ColumnCount)
            .Select(i => period.ColumnStart(i) is var start && period.Kind == PeriodKind.Week
                ? start.ToString("ddd d", culture)
                : $"Wk {Period.WeekNumber(start)}")
            .ToList();

        Tree.Clear();
        foreach (var (category, projects) in data.Catalog.ByCategory(totals.Assigned.Keys))
        {
            var key = category is { } c ? $"category:{c.Id}" : NoCategoryKey;
            var sums = Enumerable.Range(0, period.ColumnCount).Select(i => projects.SumTime(p => totals.Assigned[p][i])).ToArray();
            AddGroup(key, category?.Name ?? "No category", ProjectCatalog.BrushOf(category), sums,
                Hm(projects.SumTime(p => totals.Logged.GetValueOrDefault(p))));
            if (!_collapsed.Contains(key))
                foreach (var project in projects)
                    Tree.Add(new OverviewTreeRow(data.Catalog.NameOf(project), data.Catalog.BrushOf(project), false, false, null,
                        Cells(totals.Assigned[project]), Hm(totals.Assigned[project].SumTime(t => t)), Hm(totals.Logged.GetValueOrDefault(project))));
        }

        var noProject = totals.OnTask.Select((t, i) => t + totals.OffTask[i] + totals.Unclassified[i]).ToArray();
        AddGroup(NoProjectKey, "No project", null, noProject, "–");
        if (!_collapsed.Contains(NoProjectKey))
        {
            Tree.Add(new OverviewTreeRow("On-task", AppBrushes.OnTask, false, false, null, Cells(totals.OnTask), Hm(totals.OnTask.SumTime(t => t)), "–"));
            Tree.Add(new OverviewTreeRow("Off-task", AppBrushes.OffTask, false, false, null, Cells(totals.OffTask), Hm(totals.OffTask.SumTime(t => t)), "–"));
            Tree.Add(new OverviewTreeRow("Unclassified", AppBrushes.Unclassified, false, false, null, Cells(totals.Unclassified), Hm(totals.Unclassified.SumTime(t => t)), "–"));
        }

        var assigned = totals.AssignedPerColumn();
        AssignedFooter = Cells(assigned);
        RecordedFooter = Cells(totals.Recorded);
        AssignedTotalText = Hm(assigned.SumTime(t => t));
        LoggedTotalText = Hm(totals.Logged.Values.SumTime(t => t));
        RecordedTotalText = Hm(totals.Recorded.SumTime(t => t));
        NoProjectTotalText = Hm(noProject.SumTime(t => t));

        void AddGroup(string key, string name, IBrush? brush, TimeSpan[] cells, string loggedText)
        {
            Tree.Add(new OverviewTreeRow(name, brush, true, !_collapsed.Contains(key), new RelayCommand(() =>
            {
                if (!_collapsed.Remove(key))
                    _collapsed.Add(key);
                if (Data is { } shown)
                    ShowTree(shown);
            }), Cells(cells), Hm(cells.SumTime(t => t)), loggedText));
        }
    }

    private void ShowNotes(OverviewData data)
    {
        Notes.Clear();
        foreach (var summary in data.Days)
        {
            var day = summary.Day;
            // In the order the projects' first blocks start, then projects with a note and no time.
            var order = summary.Time.Blocks.Select(b => b.ProjectId).Distinct().ToList();
            var entries = summary.Notes
                .OrderBy(n => order.IndexOf(n.ProjectId) is var i and >= 0 ? i : int.MaxValue)
                .Select(n => new OverviewNoteEntry(data.Catalog.BrushOf(n.ProjectId), data.Catalog.NameOf(n.ProjectId), n.Text))
                .ToList();
            var dayNote = data.DayNotes.GetValueOrDefault(day, "");
            if (dayNote.Length == 0 && entries.Count == 0)
                continue;
            Notes.Add(new OverviewNoteRow(day, dayNote, entries, _expandedNotes.Contains(day), (d, expanded) =>
            {
                if (expanded) _expandedNotes.Add(d);
                else _expandedNotes.Remove(d);
            }));
        }
        HasNoNotes = Notes.Count == 0;
    }

    /// <summary>Seconds since the midnight the day's date begins with, as the timelines measure time.</summary>
    private static double Seconds(DateTimeOffset midnight, DateTimeOffset time) => (time - midnight).TotalSeconds;

    private static string Clock(DateTimeOffset time) => time.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);

    private static string Hm(TimeSpan time) => ProjectTimes.Hm(time);

    private static string HmOrDash(TimeSpan time) => time == TimeSpan.Zero ? "–" : Hm(time);

    private static IReadOnlyList<OverviewCell> Cells(TimeSpan[] values) =>
        values.Select(v => new OverviewCell(HmOrDash(v), v == TimeSpan.Zero)).ToList();
}

/// <summary>A period as read from the history, with what's needed to name and colour it.</summary>
public sealed record OverviewData(
    Period Period,
    List<DaySummary> Days,
    PeriodTotals Totals,
    Dictionary<DateOnly, string> DayNotes,
    ProjectCatalog Catalog,
    TimeOnly DayStart,
    Dictionary<DateOnly, int> Suggestions,
    IReadOnlyDictionary<DateOnly, TimeSpan> LoggedByDay)
{
    /// <summary>
    /// Reads a period with a connection of its own (connections are single-thread); for a background thread. A week
    /// also works out each day's activity for its timeline; a month only its totals. Each day's open suggestions are
    /// counted as stored (the Overview then works them out again).
    /// </summary>
    public static OverviewData Load(string dataFolder, Period period, TimeSpan maxCaptureLength, TimeOnly dayStart,
        WorklapseSettings settings)
    {
        using var db = WorklapseDatabase.Open(dataFolder);
        var history = new HistoryStore(db, dayStart);
        var projects = new ProjectStore(db);
        var days = DaySummaries.Build(history, projects, period.Start, period.End, maxCaptureLength, withActivity: period.Kind == PeriodKind.Week);
        var logged = projects.GetLogged(period.Start, period.End);
        return new OverviewData(period, days,
            PeriodTotals.Build(period, days, logged),
            projects.GetDayNotes(period.Start, period.End),
            ProjectCatalog.Read(projects),
            dayStart,
            settings.SuggestProjects
                ? new SuggestionStore(db).CountOpen(days.Select(d => (d.Day, history.DayRange(d.Day).Start, history.DayRange(d.Day).End)))
                : [],
            logged.GroupBy(l => l.Day).ToDictionary(g => g.Key, g => g.SumTime(l => l.Logged)));
    }
}
