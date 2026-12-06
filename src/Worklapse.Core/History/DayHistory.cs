using Worklapse.Core.Platform;
using Worklapse.Core.Storage;

namespace Worklapse.Core.History;

public sealed record MonitorRecord(long Id, string DeviceName, PixelRect Bounds, bool IsPrimary)
{
    /// <summary>Where pictures imported from TimeSnapper are shown: each is a window, at its own size, not a monitor.</summary>
    public bool IsTimeSnapper => DeviceName == Import.TimeSnapperImport.MonitorName;
}

public readonly record struct MonitorFrame(long MonitorId, FrameRef Frame);

/// <summary>One capture tick as recorded, with how its app and site are classified now.</summary>
/// <param name="Site">The website a browser showed (domain only); null for other apps and older captures.</param>
/// <param name="AppOnTask">The app's classification; null when it's unclassified (or there is no app).</param>
/// <param name="SiteOnTask">The site's classification; null when there is no site or it's unclassified.</param>
/// <param name="MonitorIds">
/// The monitors attached at the time, captured or not (ascending ids, see <see cref="DayHistory.Monitors"/>): as
/// recorded, or for captures recorded before that, as <see cref="MonitorLayouts"/> works it out.
/// </param>
/// <param name="AppProjectId">The project the app is linked to, if any.</param>
/// <param name="SiteProjectId">The project the site is linked to, if any.</param>
/// <param name="RuleProjectId">The project of the window title rule that decides for its title, if any (<see cref="Projects.TitleRuleSet"/>).</param>
/// <param name="TaskMark">On-task (true) or off-task (false) as set by hand on its time; null when its app or site decides.</param>
public sealed record CaptureRecord(
    long Id,
    DateTimeOffset Time,
    CaptureKind Kind,
    string? AppName,
    string? Site,
    string? WindowTitle,
    PixelRect? Window,
    bool? AppOnTask,
    bool? SiteOnTask,
    bool PendingDelete,
    IReadOnlyList<MonitorFrame> Frames,
    IReadOnlyList<long> MonitorIds,
    long? AppProjectId = null,
    long? SiteProjectId = null,
    long? RuleProjectId = null,
    bool? TaskMark = null)
{
    public bool IsActive => Kind == CaptureKind.Active;

    /// <summary>
    /// On-task (true), off-task (false) or unclassified (null): a mark set by hand on its time decides, then the more
    /// specific classification: the site's when it has one, otherwise the app's. So a browser marked on-task counts for
    /// pages whose site isn't classified.
    /// </summary>
    public bool? Task => TaskMark ?? SiteOnTask ?? AppOnTask;

    /// <summary>Classified on-task (<see cref="Task"/>); unclassified time is not.</summary>
    public bool OnTask => Task == true;

    /// <summary>
    /// The project this capture's rules and links point to: a window title rule's when one matches, otherwise the site's
    /// link when it has one, otherwise the app's. Unlike <see cref="OnTask"/>, a site without a link leaves it to its
    /// browser, so a browser kept for one project covers every page that isn't linked elsewhere.
    /// </summary>
    public long? LinkedProjectId => RuleProjectId ?? SiteProjectId ?? AppProjectId;
}

/// <summary>
/// What a day's totals need of a capture: when, active or idle, on-task, marked for deletion, and the project its
/// links point to (<see cref="CaptureRecord.LinkedProjectId"/>). Read for many days at once
/// (<see cref="HistoryStore.LoadSamples"/>) without names, titles or frames.
/// </summary>
public readonly record struct ActivitySample(DateTimeOffset Time, CaptureKind Kind, bool? Task, bool PendingDelete, long? LinkedProjectId)
{
    public bool IsActive => Kind == CaptureKind.Active;

    /// <summary>As <see cref="CaptureRecord.OnTask"/>.</summary>
    public bool OnTask => Task == true;

    public static ActivitySample Of(CaptureRecord capture) =>
        new(capture.Time, capture.Kind, capture.Task, capture.PendingDelete, capture.LinkedProjectId);
}

public enum ProgramKind
{
    App,
    Site,
}

/// <summary>An app (by exe name) or a website (by domain), as classified on-task or not.</summary>
public readonly record struct ProgramKey(ProgramKind Kind, string Name);

/// <summary>An app or site with its classification (null: unclassified) and how long it was recorded.</summary>
/// <param name="Excluded">Nothing is recorded while it has the focus.</param>
/// <param name="ProjectId">The project its active time is marked with, if it's linked to one.</param>
/// <param name="ReadScreen">The text in its windows is read, for suggestions.</param>
/// <param name="Learn">Its windows teach and sway suggestions.</param>
public sealed record ProgramUsage(ProgramKey Program, bool? OnTask, bool Excluded, TimeSpan Recorded, long? ProjectId = null,
    bool ReadScreen = true, bool Learn = true);

/// <summary>A window title as recorded in an app (by exe name), with its active time.</summary>
public sealed record TitleUsage(string App, string Title, TimeSpan Recorded);

/// <summary>Everything recorded on one local calendar day, in time order.</summary>
/// <param name="Monitors">
/// Every monitor attached at some point that day. Not all at once: plugging monitors in or out records them as
/// new ones, which can occupy the same place; each capture's <see cref="CaptureRecord.MonitorIds"/> says which.
/// </param>
public sealed record DayHistory(DateOnly Day, IReadOnlyList<CaptureRecord> Captures, IReadOnlyList<MonitorRecord> Monitors)
{
    public bool IsEmpty => Captures.Count == 0;
}

/// <summary>
/// Totals for a span of time; durations come from the captures inside it. Active time is on-task, off-task or
/// unclassified (<see cref="CaptureRecord.Task"/>). Idle is time recorded as idle (no input); NotRecorded is time inside the span with no captures at all (Worklapse not running, paused,
/// or the screen locked).
/// </summary>
public sealed record SpanSummary(TimeSpan Length, TimeSpan Active, TimeSpan OnTask, TimeSpan OffTask, TimeSpan Unclassified, TimeSpan Idle, TimeSpan Marked, TimeSpan NotRecorded)
{
    /// <summary>
    /// Sums a span. Each capture stands for the time until the next one, capped at
    /// <paramref name="maxCaptureLength"/> so a gap in recording isn't credited to the capture before it.
    /// </summary>
    public static SpanSummary For(IReadOnlyList<CaptureRecord> captures, DateTimeOffset start, DateTimeOffset end, TimeSpan maxCaptureLength)
    {
        var active = TimeSpan.Zero;
        var onTask = TimeSpan.Zero;
        var unclassified = TimeSpan.Zero;
        var marked = TimeSpan.Zero;
        var idle = TimeSpan.Zero;
        foreach (var (capture, length) in Lengths(captures, start, end, maxCaptureLength))
        {
            if (capture.PendingDelete)
                marked += length;
            else if (capture.IsActive)
            {
                active += length;
                if (capture.Task is not { } task)
                    unclassified += length;
                else if (task)
                    onTask += length;
            }
            else
            {
                idle += length;
            }
        }

        var total = end - start;
        var notRecorded = total - active - marked - idle;
        return new SpanSummary(total, active, onTask, active - onTask - unclassified, unclassified, idle, marked,
            notRecorded < TimeSpan.Zero ? TimeSpan.Zero : notRecorded);
    }

    /// <summary>
    /// Active time (not marked for deletion) per app and per site within the span, longest first. A browser
    /// capture with a site counts for both its app and its site.
    /// </summary>
    public static List<(ProgramKey Program, TimeSpan Time)> ByProgram(IReadOnlyList<CaptureRecord> captures,
        DateTimeOffset start, DateTimeOffset end, TimeSpan maxCaptureLength)
    {
        var times = new Dictionary<ProgramKey, TimeSpan>();
        foreach (var (capture, length) in Lengths(captures, start, end, maxCaptureLength))
        {
            if (!capture.IsActive || capture.PendingDelete)
                continue;
            if (capture.AppName is { } app)
                Add(new ProgramKey(ProgramKind.App, app));
            if (capture.Site is { } site)
                Add(new ProgramKey(ProgramKind.Site, site));

            void Add(ProgramKey key) => times[key] = times.GetValueOrDefault(key) + length;
        }
        return times.Select(t => (t.Key, t.Value)).OrderByDescending(t => t.Value).ThenBy(t => t.Key.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Each capture stands for the time until the next one, capped at <paramref name="maxCaptureLength"/>,
    /// clipped to the span; captures with nothing inside the span are left out.
    /// </summary>
    private static IEnumerable<(CaptureRecord Capture, TimeSpan Length)> Lengths(IReadOnlyList<CaptureRecord> captures,
        DateTimeOffset start, DateTimeOffset end, TimeSpan maxCaptureLength)
    {
        for (var i = 0; i < captures.Count; i++)
        {
            var from = captures[i].Time;
            var to = i + 1 < captures.Count ? captures[i + 1].Time : from + maxCaptureLength;
            if (to - from > maxCaptureLength)
                to = from + maxCaptureLength;

            if (from < start) from = start;
            if (to > end) to = end;
            if (to > from)
                yield return (captures[i], to - from);
        }
    }
}
