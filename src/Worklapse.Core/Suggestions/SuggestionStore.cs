using Dapper;
using Worklapse.Core.History;
using Worklapse.Core.Projects;
using Worklapse.Core.Storage;

namespace Worklapse.Core.Suggestions;

public enum SuggestionState
{
    Open = 0,

    /// <summary>A stretch accepted; a break counted toward a project.</summary>
    Accepted = 1,

    /// <summary>A stretch rejected; a break left out.</summary>
    Rejected = 2,

    /// <summary>Open, with its project picked by the developer: kept when the day is worked out again, as decided ones are.</summary>
    Chosen = 3,
}

/// <summary>A suggested stretch as stored, with what became of it.</summary>
public sealed record StoredSuggestion(long Id, DateTimeOffset Start, DateTimeOffset End, long ProjectId, double Confidence,
    DateTimeOffset LeastSure, IReadOnlyList<string> Evidence, SuggestionState State)
{
    /// <summary>The classifier wasn't sure of its project; a project the developer chose is sure.</summary>
    public bool IsUnsure => State != SuggestionState.Chosen && Confidence < Suggestion.UnsureBelow;

    /// <summary>Still to be accepted or rejected.</summary>
    public bool IsOpen => State is SuggestionState.Open or SuggestionState.Chosen;
}

/// <summary>A suggested break as stored, with what became of it.</summary>
/// <param name="CountedTo">The project it was counted toward, once <see cref="SuggestionState.Accepted"/>.</param>
public sealed record StoredBreak(long Id, DateTimeOffset Start, DateTimeOffset End, long Before, long After, long? CountedTo,
    SuggestionState State)
{
    /// <summary>The project on both sides, when it's the same one.</summary>
    public long? Inside => Before == After ? Before : null;

    /// <summary>Still to be counted or left out.</summary>
    public bool IsOpen => State == SuggestionState.Open;
}

/// <summary>A day's suggestions as stored, open and decided, each kind in time order.</summary>
public sealed record StoredDay(IReadOnlyList<StoredSuggestion> Stretches, IReadOnlyList<StoredBreak> Breaks)
{
    public static StoredDay None { get; } = new([], []);

    /// <summary>The stretches and breaks still to decide.</summary>
    public int OpenCount => Stretches.Count(s => s.IsOpen) + Breaks.Count(b => b.IsOpen);
}

/// <summary>
/// The suggested stretches and breaks of each day and the developer's decisions on them. Open ones are replaced whenever
/// a day is worked out again; decided ones stay, so a rejected stretch or a break left out isn't offered again and an
/// accepted one isn't offered twice. Accepting writes ranges by hand, so everything else (the Timesheet, the Overview)
/// sees ordinary project time. Uses the connection it's given, from one thread at a time.
/// </summary>
public sealed class SuggestionStore(WorklapseDatabase db)
{
    /// <summary>
    /// A new suggestion counts as one already decided when they overlap by at least this much of the new one (of the
    /// shorter, a small rejected stretch would hide a much larger one around it); a stretch also needs the same project,
    /// unless the decided one's project was chosen, which is compared by the shorter.
    /// </summary>
    public const double SameOverlap = 0.5;

    /// <summary>
    /// The stretches and breaks starting from start up to (not including) end, in time order: open ones and those decided.
    /// A day's are those starting in it, as <see cref="Replace"/> keeps them.
    /// </summary>
    public StoredDay Get(DateTimeOffset start, DateTimeOffset end)
    {
        (string, object?)[] range = [("start", start.ToUnixTimeMilliseconds()), ("end", end.ToUnixTimeMilliseconds())];
        var stretches = db.Connection.QueryByPosition<(long Id, long Start, long End, long Project, double Confidence, long? LeastSure, string Evidence, long State)>("""
            SELECT id, start_ms, end_ms, project_id, confidence, least_sure_ms, evidence, state FROM suggestions
            WHERE start_ms >= $start AND start_ms < $end ORDER BY start_ms, id;
            """,
            r => (r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetDouble(4), r.GetInt64OrNull(5), r.GetString(6), r.GetInt64(7)),
            range)
            .Select(r => new StoredSuggestion(r.Id, Time(r.Start), Time(r.End), r.Project, r.Confidence, Time(r.LeastSure ?? r.Start),
                r.Evidence.Split(' ', StringSplitOptions.RemoveEmptyEntries), (SuggestionState)r.State))
            .ToList();

        var breaks = db.Connection.QueryByPosition<(long Id, long Start, long End, long Before, long After, long? CountedTo, long State)>("""
            SELECT id, start_ms, end_ms, before_project, after_project, counted_to, state FROM suggestion_breaks
            WHERE start_ms >= $start AND start_ms < $end ORDER BY start_ms, id;
            """,
            r => (r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64OrNull(5), r.GetInt64(6)),
            range)
            .Select(r => new StoredBreak(r.Id, Time(r.Start), Time(r.End), r.Before, r.After, r.CountedTo, (SuggestionState)r.State))
            .ToList();
        return new StoredDay(stretches, breaks);
    }

    /// <summary>How many open stretches and breaks start on each local day of <paramref name="days"/>, for the Overview.</summary>
    public Dictionary<DateOnly, int> CountOpen(IEnumerable<(DateOnly Day, DateTimeOffset Start, DateTimeOffset End)> days)
    {
        var counts = new Dictionary<DateOnly, int>();
        foreach (var (day, from, to) in days)
            counts[day] = db.Connection.ExecuteScalar<int>("""
                SELECT (SELECT count(*) FROM suggestions WHERE state IN (0, 3) AND start_ms >= $start AND start_ms < $end)
                     + (SELECT count(*) FROM suggestion_breaks WHERE state = 0 AND start_ms >= $start AND start_ms < $end);
                """, new { start = from.ToUnixTimeMilliseconds(), end = to.ToUnixTimeMilliseconds() });
        return counts;
    }

    /// <summary>
    /// Makes <paramref name="computed"/> the open stretches and breaks starting from start up to end: the open ones there
    /// before go (not stretches whose project was chosen), except that one computed again unchanged keeps its id, so a
    /// click on it made meanwhile still finds it; a computed one matching one decided already (<see cref="SameOverlap"/>)
    /// is left out. Evidence words no longer recorded in a stretch's time are left out (<see cref="StillRecorded"/>):
    /// they were deleted while the day was being worked out.
    /// </summary>
    public void Replace(DateTimeOffset start, DateTimeOffset end, DaySuggestions computed)
    {
        using var transaction = db.BeginTransaction();
        var before = Get(start, end);

        var openStretches = before.Stretches.Where(s => s.State == SuggestionState.Open).ToList();
        var kept = new HashSet<long>();
        foreach (var stretch in OfferedStretches(before, computed))
        {
            if (openStretches.FirstOrDefault(o => !kept.Contains(o.Id) && o.Start == stretch.Start && o.End == stretch.End
                    && o.ProjectId == stretch.ProjectId) is { } same)
            {
                kept.Add(same.Id);
                db.Connection.Execute("""
                    UPDATE suggestions SET confidence = $confidence, least_sure_ms = $leastSure, evidence = $evidence WHERE id = $id;
                    """,
                    new { id = same.Id, confidence = stretch.Confidence, leastSure = stretch.LeastSure.ToUnixTimeMilliseconds(),
                        evidence = string.Join(' ', StillRecorded(stretch.Start, stretch.End, stretch.Evidence)) });
                continue;
            }
            db.Connection.Execute("""
                INSERT INTO suggestions (start_ms, end_ms, project_id, confidence, least_sure_ms, evidence, state)
                VALUES ($start, $end, $project, $confidence, $leastSure, $evidence, 0);
                """,
                new { start = stretch.Start.ToUnixTimeMilliseconds(), end = stretch.End.ToUnixTimeMilliseconds(), project = stretch.ProjectId,
                    confidence = stretch.Confidence, leastSure = stretch.LeastSure.ToUnixTimeMilliseconds(),
                    evidence = string.Join(' ', StillRecorded(stretch.Start, stretch.End, stretch.Evidence)) });
        }
        Delete("suggestions", openStretches.Where(o => !kept.Contains(o.Id)).Select(o => o.Id));

        var openBreaks = before.Breaks.Where(b => b.IsOpen).ToList();
        kept.Clear();
        foreach (var computedBreak in OfferedBreaks(before, computed))
        {
            if (openBreaks.FirstOrDefault(o => !kept.Contains(o.Id) && o.Start == computedBreak.Start && o.End == computedBreak.End
                    && o.Before == computedBreak.Before && o.After == computedBreak.After) is { } same)
            {
                kept.Add(same.Id);
                continue;
            }
            db.Connection.Execute("""
                INSERT INTO suggestion_breaks (start_ms, end_ms, before_project, after_project, state)
                VALUES ($start, $end, $before, $after, 0);
                """,
                new { start = computedBreak.Start.ToUnixTimeMilliseconds(), end = computedBreak.End.ToUnixTimeMilliseconds(),
                    before = computedBreak.Before, after = computedBreak.After });
        }
        Delete("suggestion_breaks", openBreaks.Where(o => !kept.Contains(o.Id)).Select(o => o.Id));
        transaction.Commit();
    }

    /// <summary>
    /// Whether <see cref="Replace"/> would change the open stretches or breaks starting from start up to end: offer another,
    /// take one away, or move one; not when only a stretch's certainty and evidence would change.
    /// </summary>
    public bool Changes(DateTimeOffset start, DateTimeOffset end, DaySuggestions computed)
    {
        var before = Get(start, end);
        var stretches = before.Stretches.Where(s => s.State == SuggestionState.Open).Select(s => (s.Start, s.End, s.ProjectId)).ToList();
        foreach (var stretch in OfferedStretches(before, computed))
            if (!stretches.Remove((stretch.Start, stretch.End, stretch.ProjectId)))
                return true;
        var breaks = before.Breaks.Where(b => b.IsOpen).Select(b => (b.Start, b.End, b.Before, b.After)).ToList();
        foreach (var computedBreak in OfferedBreaks(before, computed))
            if (!breaks.Remove((computedBreak.Start, computedBreak.End, computedBreak.Before, computedBreak.After)))
                return true;
        return stretches.Count > 0 || breaks.Count > 0;
    }

    /// <summary>The computed stretches offered: those not matching one decided or chosen already.</summary>
    private static IEnumerable<Suggestion> OfferedStretches(StoredDay before, DaySuggestions computed)
    {
        var decided = before.Stretches.Where(s => s.State != SuggestionState.Open).ToList(); // accepted, rejected or chosen
        return computed.Stretches.Where(stretch => !decided.Any(d => SameStretch(d, stretch)));
    }

    /// <summary>The computed breaks offered: those not overlapping one decided already by half of their own length.</summary>
    private static IEnumerable<SuggestedBreak> OfferedBreaks(StoredDay before, DaySuggestions computed)
    {
        var decided = before.Breaks.Where(b => !b.IsOpen).ToList();
        return computed.Breaks.Where(b => !decided.Any(d => Overlap(d.Start, d.End, b.Start, b.End) is var overlap
            && overlap > TimeSpan.Zero && overlap >= (b.End - b.Start) * SameOverlap));
    }

    /// <summary>
    /// After captures or the words read off them were deleted for good: every stretch, open or decided, over one of
    /// <paramref name="deletedMs"/> (the deleted captures' times) loses the evidence words its time no longer holds, so
    /// a deleted word or title isn't kept here either. Decided stretches stay, without those words: they are kept so
    /// what was decided isn't offered again, and what's left of their time could be. Inside the caller's transaction.
    /// </summary>
    internal void ForgetDeleted(IReadOnlyCollection<long> deletedMs)
    {
        if (deletedMs.Count == 0)
            return;
        var times = deletedMs.Order().ToArray();
        var stretches = db.Connection.QueryByPosition<(long Id, long Start, long End, string Evidence)>("""
            SELECT id, start_ms, end_ms, evidence FROM suggestions WHERE evidence <> '' AND end_ms > $first AND start_ms <= $last;
            """,
            r => (r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetString(3)), ("first", times[0]), ("last", times[^1])).ToList();
        foreach (var (id, start, end, evidence) in stretches)
        {
            // The first deleted time at or after the stretch's start: inside it?
            var i = Array.BinarySearch(times, start);
            if (i < 0)
                i = ~i;
            if (i == times.Length || times[i] >= end)
                continue;
            var words = evidence.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var kept = StillRecorded(Time(start), Time(end), words);
            if (kept.Count != words.Length)
                db.Connection.Execute("UPDATE suggestions SET evidence = $evidence WHERE id = $id;", new { id, evidence = string.Join(' ', kept) });
        }
    }

    /// <summary>
    /// The evidence words (<see cref="CaptureWords"/>) that the captures from start up to end still hold: an app, site or
    /// window title word one of them has, or a word read off one of their screens.
    /// </summary>
    private List<string> StillRecorded(DateTimeOffset start, DateTimeOffset end, IReadOnlyList<string> evidence)
    {
        var kept = new List<string>();
        HashSet<string>? recorded = null; // the words of their apps, sites and titles, read when first needed
        foreach (var word in evidence)
        {
            bool still;
            if (word.StartsWith(CaptureWords.ScreenPrefix, StringComparison.Ordinal))
                still = db.Connection.ExecuteScalar<bool>("""
                    SELECT EXISTS (SELECT 1 FROM captures c JOIN screen_words w ON w.capture_id = c.id
                                   WHERE c.ts_ms >= $start AND c.ts_ms < $end AND instr(' ' || w.words || ' ', $word) > 0);
                    """,
                    new { start = start.ToUnixTimeMilliseconds(), end = end.ToUnixTimeMilliseconds(),
                        word = $" {word[CaptureWords.ScreenPrefix.Length..]} " });
            else
                still = (recorded ??= Recorded(start, end)).Contains(word);
            if (still)
                kept.Add(word);
        }
        return kept;
    }

    /// <summary>The app, site and window title words of the captures from start up to end.</summary>
    private HashSet<string> Recorded(DateTimeOffset start, DateTimeOffset end)
    {
        var words = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (app, site, title) in db.Connection.QueryByPosition<(string? App, string? Site, string? Title)>("""
                     SELECT DISTINCT a.exe_name, s.domain, c.window_title
                     FROM captures c LEFT JOIN apps a ON a.id = c.app_id LEFT JOIN sites s ON s.id = c.site_id
                     WHERE c.ts_ms >= $start AND c.ts_ms < $end;
                     """,
                     r => (r.GetStringOrNull(0), r.GetStringOrNull(1), r.GetStringOrNull(2)),
                     ("start", start.ToUnixTimeMilliseconds()), ("end", end.ToUnixTimeMilliseconds())))
            words.UnionWith(CaptureWords.Of(app, site, title));
        return words;
    }

    /// <summary>
    /// Changes an open stretch's project before it's accepted. That's a decision: the stretch is kept as it is
    /// (<see cref="SuggestionState.Chosen"/>) when the day is worked out again.
    /// </summary>
    public void SetProject(long suggestionId, long projectId) =>
        db.Connection.Execute("UPDATE suggestions SET project_id = $project, state = 3 WHERE id = $id AND state IN (0, 3);",
            new { id = suggestionId, project = projectId });

    /// <summary>Rejects a stretch: it stays, so the same stretch isn't suggested again.</summary>
    public void Reject(long suggestionId) => SetState("suggestions", suggestionId, SuggestionState.Rejected);

    /// <summary>
    /// Accepts a stretch: its time becomes ranges set by hand. Time that already has another project (by hand, a link or a
    /// title rule), or was set to no project by hand, is left as it is.
    /// </summary>
    /// <param name="captures">The captures of the stretch's day, as <see cref="HistoryStore.LoadDay"/> reads them.</param>
    /// <param name="spans">The ranges set by hand over that day, in time order.</param>
    public void Accept(StoredSuggestion suggestion, IReadOnlyList<CaptureRecord> captures, IReadOnlyList<ProjectSpan> spans,
        TimeSpan maxCaptureLength)
    {
        using var transaction = db.BeginTransaction();
        SetSpans(suggestion.Start, suggestion.End, suggestion.ProjectId, captures, spans, maxCaptureLength);
        SetState("suggestions", suggestion.Id, SuggestionState.Accepted);
        transaction.Commit();
    }

    /// <summary>Counts a break toward <paramref name="projectId"/>: its time becomes a range set by hand, as for a stretch.</summary>
    public void Count(StoredBreak suggestedBreak, long projectId, IReadOnlyList<CaptureRecord> captures, IReadOnlyList<ProjectSpan> spans,
        TimeSpan maxCaptureLength)
    {
        using var transaction = db.BeginTransaction();
        SetSpans(suggestedBreak.Start, suggestedBreak.End, projectId, captures, spans, maxCaptureLength);
        db.Connection.Execute("UPDATE suggestion_breaks SET counted_to = $project, state = 1 WHERE id = $id;",
            new { id = suggestedBreak.Id, project = projectId });
        transaction.Commit();
    }

    /// <summary>Leaves a break out of the projects around it: it stays, so it isn't offered again.</summary>
    public void LeaveOut(long breakId) => SetState("suggestion_breaks", breakId, SuggestionState.Rejected);

    /// <summary>
    /// Sets start..end to <paramref name="projectId"/> by hand, without the time that has another project of its own or was
    /// set to none by hand. Inside the caller's transaction.
    /// </summary>
    private void SetSpans(DateTimeOffset start, DateTimeOffset end, long projectId, IReadOnlyList<CaptureRecord> captures,
        IReadOnlyList<ProjectSpan> spans, TimeSpan maxCaptureLength)
    {
        var projects = new ProjectStore(db);
        foreach (var (from, to) in Subtract([(start, end)], Elsewhere(captures, spans, maxCaptureLength, projectId)))
            projects.SetSpanInTransaction(from, to, projectId);
    }

    /// <summary>The day's time that belongs to another project than <paramref name="projectId"/>, or to none by hand.</summary>
    private static List<(DateTimeOffset Start, DateTimeOffset End)> Elsewhere(IReadOnlyList<CaptureRecord> captures,
        IReadOnlyList<ProjectSpan> spans, TimeSpan maxCaptureLength, long projectId) =>
        Assigned(captures, spans, maxCaptureLength).Where(a => a.ProjectId != projectId).Select(a => (a.Start, a.End)).ToList();

    /// <summary>
    /// The stretches of the day's time a range by hand, a link or a title rule decides, with the project (null: none, by
    /// hand), each capture lasting until the next one at most <paramref name="maxCaptureLength"/>.
    /// </summary>
    private static List<(DateTimeOffset Start, DateTimeOffset End, long? ProjectId)> Assigned(
        IReadOnlyList<CaptureRecord> captures, IReadOnlyList<ProjectSpan> spans, TimeSpan maxCaptureLength)
    {
        var assignments = TrainingSet.Assignments(captures, spans);
        var lengths = CaptureLengths.Spans(captures, maxCaptureLength);
        var stretches = new List<(DateTimeOffset, DateTimeOffset, long?)>();
        for (var i = 0; i < captures.Count; i++)
            if (assignments[i].IsAssigned)
                stretches.Add((captures[i].Time, captures[i].Time + lengths[i], assignments[i].ProjectId));
        // Ranges by hand cover time without captures too.
        foreach (var span in spans)
            stretches.Add((span.Start, span.End, span.ProjectId));
        return stretches;
    }

    /// <summary><paramref name="ranges"/> without <paramref name="holes"/>, in time order, empty pieces dropped.</summary>
    public static List<(DateTimeOffset Start, DateTimeOffset End)> Subtract(IEnumerable<(DateTimeOffset Start, DateTimeOffset End)> ranges,
        IEnumerable<(DateTimeOffset Start, DateTimeOffset End)> holes)
    {
        var sortedHoles = holes.Where(h => h.End > h.Start).OrderBy(h => h.Start).ToList();
        var result = new List<(DateTimeOffset, DateTimeOffset)>();
        foreach (var (start, end) in ranges.OrderBy(r => r.Start))
        {
            var from = start;
            foreach (var hole in sortedHoles)
            {
                if (hole.End <= from || hole.Start >= end)
                    continue;
                if (hole.Start > from)
                    result.Add((from, hole.Start));
                if (hole.End > from)
                    from = hole.End;
                if (from >= end)
                    break;
            }
            if (from < end)
                result.Add((from, end));
        }
        return result;
    }

    /// <summary>
    /// Whether a computed stretch is one already decided: the same project and overlapping enough. A stretch whose project
    /// the developer chose stands for its time whatever project is computed for it now.
    /// </summary>
    private static bool SameStretch(StoredSuggestion decided, Suggestion computed)
    {
        if (decided.ProjectId != computed.ProjectId && decided.State != SuggestionState.Chosen)
            return false;
        var overlap = Overlap(decided.Start, decided.End, computed.Start, computed.End);
        var (a, b) = (decided.End - decided.Start, computed.End - computed.Start);
        // Of the new stretch: one mostly inside a decided stretch is that stretch again, but one reaching well past a small
        // decided stretch is new time. A chosen stretch is still open, so nothing may be offered over it.
        var basis = decided.State == SuggestionState.Chosen && a < b ? a : b;
        return overlap > TimeSpan.Zero && overlap >= basis * SameOverlap;
    }

    /// <summary>How long two ranges overlap; zero or less when they don't.</summary>
    private static TimeSpan Overlap(DateTimeOffset aStart, DateTimeOffset aEnd, DateTimeOffset bStart, DateTimeOffset bEnd) =>
        (aEnd < bEnd ? aEnd : bEnd) - (aStart > bStart ? aStart : bStart);

    /// <param name="table">suggestions or suggestion_breaks.</param>
    private void SetState(string table, long id, SuggestionState state) =>
        db.Connection.Execute($"UPDATE {table} SET state = $state WHERE id = $id;", new { id, state = (int)state });

    /// <param name="table">suggestions or suggestion_breaks.</param>
    private void Delete(string table, IEnumerable<long> ids) =>
        db.Connection.Execute($"DELETE FROM {table} WHERE id = $id;", ids.Select(id => new { id }));

    private static DateTimeOffset Time(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms);
}
