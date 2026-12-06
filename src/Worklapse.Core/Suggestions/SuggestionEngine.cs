using System.Globalization;
using Dapper;
using Microsoft.Data.Sqlite;
using Worklapse.Core.Diagnostics;
using Worklapse.Core.History;
using Worklapse.Core.Projects;
using Worklapse.Core.Settings;
using Worklapse.Core.Storage;

namespace Worklapse.Core.Suggestions;

/// <summary>A day's suggestions worked out again and not stored yet (<see cref="SuggestionEngine.Store"/>).</summary>
/// <param name="Stamp">What they were worked out from, so storing them saves working the day out again.</param>
public sealed record WorkedOutDay(DateOnly Day, DateTimeOffset Start, DateTimeOffset End, DaySuggestions Suggestions,
    string Stamp);

/// <summary>
/// Works out a day's suggestions from what history teaches and keeps them (<see cref="SuggestionStore"/>). The classifier
/// is trained on every day with ranges set by hand and kept until something it learns from changes (<see cref="Key"/>):
/// the ranges, links, title rules, projects and opt-outs, the labelled days' captures and the words read off them, the
/// settings training uses. It is saved in the data folder under that key (<see cref="ClassifierFile"/>),
/// so the next window process reads it instead of training again. A project is never suggested on a day
/// outside its dates (<see cref="Project.RunsOn"/>). A day is worked out again only when
/// the classifier, the day's captures or words, or the settings it uses have changed since; otherwise its suggestions
/// are read as stored. One engine serves the whole app (Day review and the Overview), so the classifier is trained and
/// held once; it takes one call at a time. Training reads the labelled days whole, so call it off the UI thread.
/// </summary>
public sealed class SuggestionEngine
{
    private readonly SemaphoreSlim _turn = new(1, 1);
    private (string Key, ProjectClassifier Classifier)? _trained;

    /// <summary>Whether a saved classifier couldn't be read, or one couldn't be saved, already: each is logged once.</summary>
    private bool _readProblemLogged, _saveProblemLogged;

    /// <summary>
    /// What each day's stored suggestions were worked out from (<see cref="DayStamp"/>), by data folder and day. Locked:
    /// <see cref="Store"/> is called outside the turn.
    /// </summary>
    private readonly Dictionary<(string Folder, DateOnly Day), string> _workedOut = [];

    /// <summary>
    /// Works <paramref name="day"/>'s suggestions out again (when anything they rest on changed) and returns them all,
    /// open and decided; none when suggestions are turned off.
    /// </summary>
    public StoredDay Refresh(HistoryStore history, DateOnly day, WorklapseSettings settings)
    {
        _turn.Wait();
        try
        {
            return RefreshInTurn(history, day, settings);
        }
        finally
        {
            _turn.Release();
        }
    }

    /// <summary>
    /// As <see cref="Refresh"/>, on a background thread with a connection of its own, after the calls already waiting;
    /// null when, by its turn, <paramref name="stillWanted"/> says the result isn't needed any more.
    /// </summary>
    public Task<StoredDay?> RefreshAsync(string dataFolder, TimeOnly dayStart, DateOnly day,
        WorklapseSettings settings, Func<bool> stillWanted) =>
        InTurnAsync(dataFolder, dayStart, stillWanted, history => RefreshInTurn(history, day, settings));

    /// <summary>
    /// Works <paramref name="day"/>'s suggestions out again as <see cref="RefreshAsync"/> does, without storing them, so
    /// they can be shown later (<see cref="Store"/>); null when nothing they rest on changed since they were stored, when
    /// suggestions are turned off, or when by its turn <paramref name="stillWanted"/> says they aren't needed any more.
    /// </summary>
    public Task<WorkedOutDay?> WorkOutAsync(string dataFolder, TimeOnly dayStart, DateOnly day, WorklapseSettings settings,
        Func<bool> stillWanted) =>
        InTurnAsync(dataFolder, dayStart, stillWanted, history => settings.SuggestProjects ? WorkOutInTurn(history, day, settings) : null);

    /// <summary>Stores a day's suggestions as worked out (<see cref="SuggestionStore.Replace"/>), keeping its decisions.</summary>
    public void Store(HistoryStore history, WorkedOutDay worked)
    {
        new SuggestionStore(history.Database).Replace(worked.Start, worked.End, worked.Suggestions);
        lock (_workedOut)
            _workedOut[(history.Database.DataFolder, worked.Day)] = worked.Stamp;
    }

    private async Task<T?> InTurnAsync<T>(string dataFolder, TimeOnly dayStart, Func<bool> stillWanted, Func<HistoryStore, T?> work)
        where T : class
    {
        await _turn.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!stillWanted())
                return null;
            return await Task.Run(() =>
            {
                using var history = new HistoryStore(WorklapseDatabase.Open(dataFolder), dayStart);
                return work(history);
            }).ConfigureAwait(false);
        }
        finally
        {
            _turn.Release();
        }
    }

    /// <summary>The classifier for history as it is now, trained again only when what it learns from has changed.</summary>
    public ProjectClassifier Classifier(HistoryStore history, SuggestionOptOuts optOuts, TimeSpan maxCaptureLength)
    {
        _turn.Wait();
        try
        {
            return Trained(history, Key(history, optOuts, maxCaptureLength), optOuts, maxCaptureLength);
        }
        finally
        {
            _turn.Release();
        }
    }

    private StoredDay RefreshInTurn(HistoryStore history, DateOnly day, WorklapseSettings settings)
    {
        if (!settings.SuggestProjects)
            return StoredDay.None;
        if (WorkOutInTurn(history, day, settings) is { } worked)
            Store(history, worked);
        var (start, end) = history.DayRange(day);
        return new SuggestionStore(history.Database).Get(start, end);
    }

    /// <summary>The day's suggestions worked out again; null when nothing they rest on changed since they were stored.</summary>
    private WorkedOutDay? WorkOutInTurn(HistoryStore history, DateOnly day, WorklapseSettings settings)
    {
        var (start, end) = history.DayRange(day);
        var optOuts = SuggestionOptOuts.Load(history.Database);
        var classifierKey = Key(history, optOuts, settings.MaxCaptureLength);
        var dayStamp = DayStamp(history, start, end, settings, classifierKey);
        lock (_workedOut)
            if (_workedOut.GetValueOrDefault((history.Database.DataFolder, day)) == dayStamp)
                return null;

        var classifier = Trained(history, classifierKey, optOuts, settings.MaxCaptureLength);
        var projects = new ProjectStore(history.Database);
        var words = new ScreenWordStore(history.Database).Get(start, end);
        var computed = SuggestionBuilder.ForDay(history.LoadDay(day).Captures, projects.GetSpans(start, end), classifier,
            new SuggestionLimits(TimeSpan.FromMinutes(settings.GlanceMinutes), TimeSpan.FromMinutes(settings.SplitMinutes))
            {
                MinimumCertainty = settings.MinimumCertainty / 100.0,
            },
            settings.MaxCaptureLength, optOuts, id => words.GetValueOrDefault(id),
            projects.GetProjects().Where(p => !p.RunsOn(day)).Select(p => p.Id).ToHashSet());
        return new WorkedOutDay(day, start, end, computed, dayStamp);
    }

    /// <summary>
    /// The classifier trained under <paramref name="key"/>: the one held, else the one saved in the data folder, else one
    /// trained now (and saved). Saved in the turn, after training, so a later turn never reads a file being written.
    /// </summary>
    private ProjectClassifier Trained(HistoryStore history, string key, SuggestionOptOuts optOuts, TimeSpan maxCaptureLength)
    {
        if (_trained is { } trained && trained.Key == key)
            return trained.Classifier;
        _trained = null; // let go of it before reading or training the next
        var path = ClassifierFile.PathIn(history.Database.DataFolder);
        ProjectClassifier? classifier = null;
        try
        {
            classifier = ClassifierFile.Read(path, key);
        }
        catch (Exception e)
        {
            // Damaged, cut short or unreadable: trained again, and saved over it.
            if (!_readProblemLogged)
                Log.Error($"The saved suggestion classifier '{path}' couldn't be read; training it again.", e);
            _readProblemLogged = true;
        }
        if (classifier is null)
        {
            // Fed to training one example at a time, day after day: every labelled day's examples at once (each a list of
            // its screen's words) came to ~700 MB with a year of history, garbage as soon as training was done.
            classifier = ProjectClassifier.Train(Examples(history, optOuts, maxCaptureLength));
            try
            {
                Save(history, key, optOuts, maxCaptureLength, classifier);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or SqliteException)
            {
                if (!_saveProblemLogged)
                    Log.Error($"The suggestion classifier couldn't be saved to '{path}'; the next window trains it again.", e);
                _saveProblemLogged = true;
            }
        }
        _trained = (key, classifier);
        return classifier;
    }

    /// <summary>
    /// Saves a classifier just trained under <paramref name="key"/>, unless what training read has changed since (the key
    /// worked out again differs): words or captures deleted meanwhile may be in it. Checked and written holding the
    /// database's write lock, as the deletions that delete the file do theirs (<see cref="ClassifierFile.Delete"/>), so a
    /// deletion either came first, and is seen here, or waits for the file and deletes it; in any window process.
    /// </summary>
    /// <returns>Whether it was saved.</returns>
    internal static bool Save(HistoryStore history, string key, SuggestionOptOuts optOuts, TimeSpan maxCaptureLength,
        ProjectClassifier classifier)
    {
        var db = history.Database;
        using var transaction = db.InTransaction ? null : db.BeginTransaction(); // immediate: takes the write lock
        if (Key(history, optOuts, maxCaptureLength) != key)
            return false;
        ClassifierFile.Write(ClassifierFile.PathIn(db.DataFolder), key, classifier);
        return true; // nothing written to the database: the transaction only held the lock
    }

    /// <summary>What training learns from: each project's starter example, then each labelled day's, read a day at a time.</summary>
    private static IEnumerable<TrainingExample> Examples(HistoryStore history, SuggestionOptOuts optOuts, TimeSpan maxCaptureLength)
    {
        var projects = new ProjectStore(history.Database);
        var screenWords = new ScreenWordStore(history.Database);
        foreach (var example in TrainingSet.Starters(projects.GetProjects(), projects.GetTitleRules(),
                     history.GetPrograms(maxCaptureLength), optOuts))
            yield return example;
        foreach (var day in LabelledDays(history))
        {
            var (start, end) = history.DayRange(day);
            var words = screenWords.Get(start, end);
            foreach (var example in TrainingSet.FromDay(history.LoadDay(day).Captures, projects.GetSpans(start, end), maxCaptureLength,
                         optOuts, id => words.GetValueOrDefault(id)))
                yield return example;
        }
    }

    /// <summary>
    /// A summary of what a day's suggestions rest on besides the classifier's history: the day's bounds, its captures (new
    /// ones, idle marking, deletions), the words read off them, and the settings used; with the classifier's key.
    /// </summary>
    private static string DayStamp(HistoryStore history, DateTimeOffset start, DateTimeOffset end, WorklapseSettings settings,
        string classifierKey)
    {
        var captures = history.Database.Connection.ExecuteScalar<string>("""
            SELECT count(*) || ':' || coalesce(max(c.id), 0) || ':' || coalesce(sum(c.kind), 0) || ':' || coalesce(sum(c.pending_delete), 0)
                || ':' || (SELECT count(*) FROM screen_words w JOIN captures d ON d.id = w.capture_id WHERE d.ts_ms >= $start AND d.ts_ms < $end)
            FROM captures c WHERE c.ts_ms >= $start AND c.ts_ms < $end;
            """, new { start = start.ToUnixTimeMilliseconds(), end = end.ToUnixTimeMilliseconds() });
        return string.Join('|', start.ToUnixTimeMilliseconds(), end.ToUnixTimeMilliseconds(), captures!,
            settings.GlanceMinutes, settings.SplitMinutes, settings.MinimumCertainty, settings.MaxCaptureLength.Ticks, classifierKey);
    }

    /// <summary>The local days with at least one range set by hand.</summary>
    public static List<DateOnly> LabelledDays(HistoryStore history)
    {
        var projects = new ProjectStore(history.Database);
        var days = new SortedSet<DateOnly>();
        foreach (var span in projects.GetSpans(DateTimeOffset.MinValue.AddYears(1), DateTimeOffset.MaxValue.AddYears(-1)))
        {
            days.Add(LocalDay.Of(span.Start.LocalDateTime, history.DayStart));
            days.Add(LocalDay.Of(span.End.AddTicks(-1).LocalDateTime, history.DayStart));
        }
        return [.. days];
    }

    /// <summary>
    /// A summary of everything training learns from, which the classifier is kept and saved under: equal keys mean the
    /// same classifier. Exact, but for the current day: its new captures, and the words read off its screens, count once
    /// the day is over (each would train again while recording); marks for deletion on it count at once. Words are
    /// counted by capture, which is exact for what's read (a capture's words are written once and not changed); every
    /// way of deleting them changes something else here too (the captures' marks for deletion, Read screen, a project's
    /// reading, the ranges, links or title rules), so words read and others deleted at once can't cancel out.
    /// </summary>
    internal static string Key(HistoryStore history, SuggestionOptOuts optOuts, TimeSpan maxCaptureLength)
    {
        var db = history.Database.Connection;
        // Which history it is, so a classifier file beside another database isn't read. Not the folder's path, which
        // differs between Windows and Linux for the same shared folder.
        var identity = db.ExecuteScalar<string>("""
            SELECT coalesce((SELECT id || ':' || ts_ms FROM captures ORDER BY id LIMIT 1), '')
                || ':' || (SELECT user_version FROM pragma_user_version);
            """)!;
        var learnedFrom = db.ExecuteScalar<string>($"""
            SELECT (SELECT count(*) || ':' || coalesce(sum(start_ms % 1000003 + end_ms % 1000033 + coalesce(project_id, 0)), 0) FROM project_spans)
                || '|' || (SELECT coalesce(group_concat(id || ',' || project_id || ',' || text || ',' || coalesce(app, ''), ';'), '') FROM title_rules)
                || '|' || (SELECT coalesce(group_concat(exe_name || ',' || coalesce(project_id, '') || ',' || learn || ',' || coalesce(on_task, '') || ',' || read_screen, ';'), '') FROM apps
                           WHERE project_id IS NOT NULL OR learn = 0 OR on_task IS NOT NULL OR read_screen = 0)
                || '|' || (SELECT coalesce(group_concat(domain || ',' || coalesce(project_id, '') || ',' || learn || ',' || coalesce(on_task, '') || ',' || read_screen, ';'), '') FROM sites
                           WHERE project_id IS NOT NULL OR learn = 0 OR on_task IS NOT NULL OR read_screen = 0)
                || '|' || (SELECT coalesce(group_concat(id || ',' || name || ',' || archived || ',' || suggest || ',' || read_screen || ',' || coalesce(starts_on, '') || ',' || coalesce(ends_on, ''), ';'), '') FROM projects)
                || '|' || (SELECT count(*) || ':' || coalesce(sum(id % 1000003 * (task_mark + 1)), 0) FROM captures WHERE task_mark IS NOT NULL);
            """)!;

        // The labelled days' captures, as DayStamp counts a day's: new ones, idle marking, marks for deletion, deletions;
        // and those with words read off their screens.
        var today = history.Today;
        var past = new List<string>();
        var current = "0";
        foreach (var day in LabelledDays(history))
        {
            var (start, end) = history.DayRange(day);
            var range = $"(ts_ms >= {start.ToUnixTimeMilliseconds()} AND ts_ms < {end.ToUnixTimeMilliseconds()})";
            if (day < today)
                past.Add(range);
            else if (day == today)
                current = range;
        }
        // Each day's captures on their own (UNION ALL), not one OR of the days: looking each up in screen_words took 110 ms
        // that way on the developer's history, against 35 ms.
        var pastCaptures = past.Count > 0 ? string.Join(" UNION ALL ", past.Select(range => $"SELECT id FROM captures WHERE {range}")) : "SELECT 0 AS id WHERE 0";
        var captures = db.ExecuteScalar<string>($"""
            SELECT (SELECT count(*) || ':' || coalesce(max(id), 0) || ':' || coalesce(sum(kind), 0) || ':' || coalesce(sum(pending_delete), 0)
                    FROM captures WHERE {(past.Count > 0 ? string.Join(" OR ", past) : "0")})
                || ':' || (SELECT count(*) FROM ({pastCaptures}) d WHERE EXISTS (SELECT 1 FROM screen_words w WHERE w.capture_id = d.id))
                || ':' || (SELECT coalesce(sum(pending_delete), 0) FROM captures WHERE {current});
            """)!;

        var unlearned = string.Join(',', optOuts.UnsuggestedProjects.Order())
                        + ';' + string.Join(',', optOuts.UnlearnedApps.Select(a => a.ToLowerInvariant()).Order(StringComparer.Ordinal))
                        + ';' + string.Join(',', optOuts.UnlearnedSites.Select(s => s.ToLowerInvariant()).Order(StringComparer.Ordinal));
        return string.Join('|', ProjectClassifier.Version, identity, history.DayStart.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
            maxCaptureLength.Ticks, unlearned, captures, learnedFrom);
    }
}
