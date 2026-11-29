using Worklapse.Core.History;
using Worklapse.Core.Projects;

namespace Worklapse.Core.Suggestions;

/// <summary>
/// A stretch of time without a project that looks like one project's work: to accept, reject or give another project.
/// It runs over the project's own time and glances away, so it may hold time that has the project already.
/// </summary>
/// <param name="Adds">Recorded time with no project that accepting gives the project.</param>
/// <param name="Confidence">
/// How likely it is to be right, 0 to 1: the certainty of the time it guessed (<see cref="SuggestionBuilder.Certainty"/>),
/// averaged.
/// </param>
/// <param name="LeastSure">Where the capture the classifier was least sure of starts: where checking the stretch begins.</param>
/// <param name="Evidence">The words that pointed to the project most (<see cref="CaptureWords"/>, prefixed).</param>
public sealed record Suggestion(DateTimeOffset Start, DateTimeOffset End, long ProjectId, double Confidence, TimeSpan Adds,
    DateTimeOffset LeastSure, IReadOnlyList<string> Evidence)
{
    /// <summary>
    /// Below this, a suggestion is shown as unsure, and Accept Sure leaves it: wrong more than one time in four, now that
    /// certainty is calibrated (<see cref="Calibration"/>). On the developer's labelled days, each left out of the fit
    /// (2026-11-29), the offered stretches at or above it were right 86% of the time with the screen words and 84% with
    /// the titles alone, those below 73% and 75%. The 95% of before split the classifier's own certainty about as well
    /// (86% and 65% with the screen words), but that certainty called 99.9% sure what was right 86% of the time.
    /// docs/SUGGESTIONS.md, *Certainty*.
    /// </summary>
    public const double UnsureBelow = 0.75;

    public bool IsUnsure => Confidence < UnsureBelow;
}

/// <summary>
/// Time away (idle, off-task, nothing to go on, not recorded) between two stretches of project time, set or
/// suggested: counted toward one of them only if the developer says so.
/// </summary>
/// <param name="Before">The project of the time just before.</param>
/// <param name="After">The project of the time just after.</param>
public sealed record SuggestedBreak(DateTimeOffset Start, DateTimeOffset End, long Before, long After)
{
    /// <summary>The project on both sides, when it's the same one.</summary>
    public long? Inside => Before == After ? Before : null;
}

/// <summary>A day's suggestions: its stretches and its breaks, each in time order.</summary>
public sealed record DaySuggestions(IReadOnlyList<Suggestion> Stretches, IReadOnlyList<SuggestedBreak> Breaks)
{
    public static DaySuggestions None { get; } = new([], []);
}

/// <param name="Glance">Time away shorter than this is part of a stretch, no question asked.</param>
/// <param name="Split">Time away longer than this isn't asked about.</param>
public sealed record SuggestionLimits(TimeSpan Glance, TimeSpan Split)
{
    public static SuggestionLimits Default { get; } = new(TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(30));

    /// <summary>A stretch less sure than this (0 to 1, <see cref="Suggestion.Confidence"/>) isn't offered.</summary>
    public double MinimumCertainty { get; init; }
}

/// <summary>
/// How a guessed capture's certainty is worked out from the classifier's log probabilities
/// (<see cref="SuggestionBuilder.Certainty"/>), so that of the stretches shown as about X% sure, about X% are right. Naive
/// Bayes counts every word as a clue of its own, but the words of one screen are nearer one clue seen many times: 150
/// words each a little likelier for one project made it 99.99% sure (the review's finding 3). So the log probabilities are
/// divided by a temperature that grows as the square root of how many words they rest on (<see cref="TemperatureFor"/>).
/// </summary>
/// <param name="Temperature">The temperature of a capture resting on one word or none.</param>
/// <param name="Exponent">How the temperature grows with the words: as their count to this power.</param>
internal readonly record struct Calibration(double Temperature, double Exponent)
{
    /// <summary>
    /// Fitted 2026-11-29 on one person's data, the developer's: the stretches of their labelled days (51 with stretches
    /// to score, 2026-05-13 to 10-29, screens read), each day guessed by a classifier trained on the others, once with the
    /// words read off the screen and once with the window titles alone; the temperature whose certainty has the least log
    /// loss against the share of each stretch that's right. <c>SuggestionEvaluation</c> fits it again and prints it. See
    /// docs/SUGGESTIONS.md, *Certainty*.
    /// </summary>
    public const double FittedTemperature = 1.80;

    /// <summary>
    /// The square root. Fitted freely with the temperature on the same days, it came out 0.51; one temperature for every
    /// capture (0) fitted the screen words or the titles, never both (docs/SUGGESTIONS.md, *Certainty*).
    /// </summary>
    public const double FittedExponent = 0.5;

    /// <summary>What certainty is shown as, and what "unsure" and "Offer when" compare with.</summary>
    public static Calibration Fitted => new(FittedTemperature, FittedExponent);

    /// <summary>The classifier's probabilities as they are (how certainty was shown before 2026-11-29).</summary>
    public static Calibration None => new(1, 0);

    /// <summary>
    /// What the log probabilities of a capture divide by, from <paramref name="evidence"/>, the words they rest on (those
    /// seen in training, a screen word counting 0.3 of a title word).
    /// </summary>
    public double TemperatureFor(double evidence) => Temperature * Math.Pow(Math.Max(evidence, 1), Exponent);
}

/// <summary>
/// Turns a day's captures into suggestions. Captures with a project (by hand, link or title rule) keep it; the classifier
/// guesses the rest; a path that charges for every change of project (<see cref="SwitchCost"/>) turns the guesses into
/// stretches rather than flicker. Each project's guessed time is offered in stretches of its own, however projects take
/// turns: a stretch is joined only across glances away and the project's own time. The time away between project time
/// is offered as breaks, for the developer to count toward a project or not.
/// </summary>
public static class SuggestionBuilder
{
    /// <summary>
    /// What changing project costs on the path, in log probability; tuned on the developer's labelled days (at 10 s
    /// captures). Each guessed piece's log probabilities count by its length, in units of <see cref="SecondsPerPiece"/>,
    /// so the same stretch of time weighs the same against it at any capture interval.
    /// </summary>
    public const double SwitchCost = 6;

    /// <summary>
    /// A guessed piece this long counts its log probabilities once against <see cref="SwitchCost"/>; a longer or shorter
    /// one by its length. The interval the cost was tuned at, so 10 s captures decide as before.
    /// </summary>
    private const double SecondsPerPiece = 10;

    /// <summary>A stretch that would add less than this isn't worth showing.</summary>
    public static readonly TimeSpan MinimumAdds = TimeSpan.FromMinutes(1);

    /// <summary>How many words a suggestion shows as evidence.</summary>
    private const int EvidenceWords = 8;

    /// <param name="notRunning">Projects outside their dates on this day: never guessed nor suggested.</param>
    public static DaySuggestions ForDay(IReadOnlyList<CaptureRecord> captures, IReadOnlyList<ProjectSpan> spans,
        ProjectClassifier classifier, SuggestionLimits limits, TimeSpan maxCaptureLength, SuggestionOptOuts optOuts,
        Func<long, IReadOnlyCollection<string>?>? screenWords = null, IReadOnlySet<long>? notRunning = null)
    {
        notRunning ??= new HashSet<long>();
        var day = Day.Read(captures, spans, classifier, maxCaptureLength, optOuts, screenWords, useAssignments: true, notRunning);
        var pieces = day.Pieces;

        // What the breaks lie between: time with a project, and the time offered stretches guess.
        var projectTime = new bool[pieces.Count];
        for (var i = 0; i < pieces.Count; i++)
            projectTime[i] = pieces[i].State == PieceState.Assigned && day.Labels[i] is not null;

        var stretches = new List<Suggestion>();
        foreach (var candidate in Candidates(day, classifier, limits.Glance, optOuts, notRunning))
        {
            if (candidate.Suggestion.Confidence < limits.MinimumCertainty)
                continue;
            stretches.Add(candidate.Suggestion);
            for (var k = candidate.First; k <= candidate.Last; k++)
                projectTime[k] |= day.Labels[k] == candidate.Suggestion.ProjectId;
        }
        return new DaySuggestions(stretches, Breaks(day, projectTime, limits));
    }

    /// <summary>
    /// The stretches <see cref="ForDay"/> offers at any certainty, with what each one's certainty rests on: for measuring
    /// and fitting the certainty (<see cref="Calibration"/>) on labelled days.
    /// </summary>
    internal static List<Candidate> Candidates(IReadOnlyList<CaptureRecord> captures, IReadOnlyList<ProjectSpan> spans,
        ProjectClassifier classifier, SuggestionLimits limits, TimeSpan maxCaptureLength, SuggestionOptOuts optOuts,
        Func<long, IReadOnlyCollection<string>?>? screenWords = null)
    {
        var notRunning = new HashSet<long>();
        var day = Day.Read(captures, spans, classifier, maxCaptureLength, optOuts, screenWords, useAssignments: true, notRunning);
        return Candidates(day, classifier, limits.Glance, optOuts, notRunning);
    }

    /// <summary>Every stretch worth offering but for its certainty: one that adds at least <see cref="MinimumAdds"/>.</summary>
    private static List<Candidate> Candidates(Day day, ProjectClassifier classifier, TimeSpan glance, SuggestionOptOuts optOuts,
        IReadOnlySet<long> notRunning)
    {
        var pieces = day.Pieces;
        var candidates = new List<Candidate>();
        var first = 0;
        while (first < pieces.Count)
        {
            if (pieces[first].State != PieceState.Guessed || day.Labels[first] is not { } project)
            {
                first++;
                continue;
            }
            var last = StretchEnd(day, first, project, glance);
            if (!optOuts.UnsuggestedProjects.Contains(project) && !notRunning.Contains(project)
                && Stretch(day, first, last, project, classifier) is { } candidate
                && candidate.Suggestion.Adds >= MinimumAdds)
                candidates.Add(candidate);
            first = last + 1;
        }
        return candidates;
    }

    /// <summary>
    /// Each capture's project as the path decides it, for measuring the classifier: null for none, and for captures that
    /// aren't active or are marked for deletion. With <paramref name="useAssignments"/> off, it guesses every active
    /// capture, as if nothing had been set.
    /// </summary>
    public static long?[] Guess(IReadOnlyList<CaptureRecord> captures, IReadOnlyList<ProjectSpan> spans, ProjectClassifier classifier,
        TimeSpan maxCaptureLength, SuggestionOptOuts optOuts, Func<long, IReadOnlyCollection<string>?>? screenWords, bool useAssignments)
    {
        var day = Day.Read(captures, spans, classifier, maxCaptureLength, optOuts, screenWords, useAssignments, new HashSet<long>());
        var guesses = new long?[captures.Count];
        for (var i = 0; i < day.Pieces.Count; i++)
            if (captures[day.Pieces[i].Capture].IsActive)
                guesses[day.Pieces[i].Capture] = day.Labels[i];
        return guesses;
    }

    /// <summary>
    /// The last piece of the stretch of <paramref name="project"/> starting at the guessed piece <paramref name="first"/>:
    /// the project's pieces, guessed or set, joined across time away shorter than <paramref name="glance"/>. Another
    /// project's time, or time set to none by hand, ends it. It ends on guessed time: what's set to the project already at
    /// its end stays out.
    /// </summary>
    private static int StretchEnd(Day day, int first, long project, TimeSpan glance)
    {
        var pieces = day.Pieces;
        var last = first;
        for (var k = first + 1; k < pieces.Count; k++)
        {
            var away = pieces[k].To - pieces[last].To;
            if (day.Labels[k] == project)
            {
                if (pieces[k].From > pieces[last].To && pieces[k].From - pieces[last].To >= glance)
                    break;
                last = k;
            }
            else if (pieces[k].State == PieceState.Assigned || day.Labels[k] is not null || away >= glance)
                break;
        }
        while (pieces[last].State != PieceState.Guessed)
            last--;
        return last;
    }

    /// <summary>
    /// The stretch from piece <paramref name="first"/> to <paramref name="last"/> (both guessed) as a suggestion; null when
    /// none of its windows learn.
    /// </summary>
    private static Candidate? Stretch(Day day, int first, int last, long project, ProjectClassifier classifier)
    {
        var pieces = day.Pieces;
        var adds = TimeSpan.Zero;
        Piece? leastSure = null;
        var guessed = new List<GuessedPiece>();
        var evidence = new List<IReadOnlyList<string>>();
        for (var k = first; k <= last; k++)
        {
            var piece = pieces[k];
            if (piece.State == PieceState.Assigned)
                continue;
            // Guessed as the project, or a glance away: time accepting gives the project.
            adds += piece.Length;
            if (piece.State != PieceState.Guessed || !piece.Learns || day.Labels[k] != project)
                continue; // a window that doesn't learn says nothing about the project
            guessed.Add(piece.Guess!);
            if (leastSure is null || piece.Certainty < leastSure.Certainty)
                leastSure = piece;
            evidence.Add(piece.Words);
        }
        // Only windows that don't learn: nothing says it's this project's time but its neighbours, and it has none.
        if (guessed.Count == 0)
            return null;
        var suggestion = new Suggestion(pieces[first].From, pieces[last].To, project, Confidence(guessed, Calibration.Fitted), adds,
            leastSure!.From, classifier.Evidence(evidence, project, EvidenceWords));
        return new Candidate(suggestion, first, last, guessed);
    }

    /// <summary>
    /// A stretch's certainty: each guessed piece's certainty of the stretch's project (<see cref="Certainty"/>), averaged
    /// over their length.
    /// </summary>
    internal static double Confidence(IReadOnlyList<GuessedPiece> guessed, Calibration calibration)
    {
        var (seconds, sum) = (0.0, 0.0);
        foreach (var piece in guessed)
        {
            seconds += piece.Seconds;
            sum += piece.Seconds * Certainty(piece, calibration);
        }
        return sum / seconds;
    }

    /// <summary>
    /// How sure a guessed piece is of its project: the classifier's log probabilities divided by the piece's temperature
    /// (<see cref="Calibration"/>), made to add up to 1 again. Ruled-out labels stay out. The path chooses from the
    /// probabilities as they are: dividing them by one temperature before it would be the same as multiplying
    /// <see cref="SwitchCost"/> by it, which would change the stretches.
    /// </summary>
    internal static double Certainty(GuessedPiece piece, Calibration calibration)
    {
        var (logProbabilities, temperature) = (piece.LogProbabilities, calibration.TemperatureFor(piece.Evidence));
        var max = double.NegativeInfinity;
        foreach (var p in logProbabilities)
            max = Math.Max(max, p);
        var sum = 0.0;
        foreach (var p in logProbabilities)
            sum += Math.Exp((p - max) / temperature); // 0 for one ruled out
        return Math.Exp((logProbabilities[piece.Label] - max) / temperature) / sum;
    }

    /// <summary>
    /// The time away between pieces of project time (<paramref name="projectTime"/>), from the glance limit up to the split
    /// limit: time with no project, including time not recorded and guesses not offered. Time set to none by hand ends it.
    /// </summary>
    private static List<SuggestedBreak> Breaks(Day day, bool[] projectTime, SuggestionLimits limits)
    {
        var pieces = day.Pieces;
        var breaks = new List<SuggestedBreak>();
        int? before = null;
        for (var k = 0; k < pieces.Count; k++)
        {
            if (projectTime[k])
            {
                if (before is { } b && day.Labels[b] is { } from && day.Labels[k] is { } to
                    && pieces[k].From - pieces[b].To is var away && away >= limits.Glance && away <= limits.Split)
                    breaks.Add(new SuggestedBreak(pieces[b].To, pieces[k].From, from, to));
                before = k;
            }
            else if (pieces[k].State == PieceState.Assigned)
                before = null; // set to none by hand
        }
        return breaks;
    }

    /// <summary>A stretch worth offering whatever its certainty, from piece <paramref name="First"/> to <paramref name="Last"/>.</summary>
    /// <param name="Guessed">What its certainty is worked out from (<see cref="Confidence"/>).</param>
    internal sealed record Candidate(Suggestion Suggestion, int First, int Last, IReadOnlyList<GuessedPiece> Guessed);

    /// <summary>A guessed piece of a stretch, for its certainty: how long it is and how likely the classifier finds each label.</summary>
    /// <param name="LogProbabilities">The classifier's, for each of the path's labels; negative infinity rules one out.</param>
    /// <param name="Evidence">How many words it was guessed from (<see cref="ProjectClassifier.Probabilities(IReadOnlyList{string}, out double)"/>).</param>
    /// <param name="Label">The project the path chose, by its index in <paramref name="LogProbabilities"/>.</param>
    internal sealed record GuessedPiece(double Seconds, double[] LogProbabilities, double Evidence, int Label);

    private enum PieceState
    {
        /// <summary>A project (or none) set by hand, a link or a title rule: kept as it is.</summary>
        Assigned,

        /// <summary>Active and on-task with nothing set: the classifier guesses.</summary>
        Guessed,

        /// <summary>Idle or off-task with nothing set: no project, but time a break may count.</summary>
        Away,
    }

    /// <summary>The time one capture stands for, and what's known or guessed about it.</summary>
    /// <param name="Learns">Whether its window counts (<see cref="SuggestionOptOuts.Learns"/>): one that doesn't has no say.</param>
    private sealed record Piece(int Capture, DateTimeOffset From, DateTimeOffset To, PieceState State, bool Learns, IReadOnlyList<string> Words)
    {
        public TimeSpan Length => To - From;

        /// <summary>For a guessed piece that learns, what its certainty is worked out from.</summary>
        public GuessedPiece? Guess { get; set; }

        /// <summary>For a guessed piece that learns, how sure it is of the project the path chose (<see cref="Certainty"/>).</summary>
        public double Certainty { get; set; }
    }

    /// <summary>A day's pieces (captures marked for deletion left out) and the project the path gives each.</summary>
    private sealed record Day(List<Piece> Pieces, long?[] Labels)
    {
        public static Day Read(IReadOnlyList<CaptureRecord> captures, IReadOnlyList<ProjectSpan> spans, ProjectClassifier classifier,
            TimeSpan maxCaptureLength, SuggestionOptOuts optOuts, Func<long, IReadOnlyCollection<string>?>? screenWords, bool useAssignments,
            IReadOnlySet<long> notRunning)
        {
            var assignments = TrainingSet.Assignments(captures, spans);
            var lengths = CaptureLengths.Spans(captures, maxCaptureLength);
            var pieces = new List<Piece>();
            for (var i = 0; i < captures.Count; i++)
            {
                var capture = captures[i];
                if (capture.PendingDelete)
                    continue;
                var state = useAssignments && assignments[i].IsAssigned ? PieceState.Assigned
                    : capture.IsActive && capture.OnTask ? PieceState.Guessed
                    : PieceState.Away;
                var learns = optOuts.Learns(capture);
                var words = state == PieceState.Guessed && learns
                    ? CaptureWords.Of(capture, screenWords?.Invoke(capture.Id))
                    : (IReadOnlyList<string>)[];
                pieces.Add(new Piece(i, capture.Time, capture.Time + lengths[i], state, learns, words));
            }

            // Every label the path may use: the classifier's, none, and whatever is already assigned that day.
            var labels = new List<long?>(classifier.Labels);
            if (!labels.Contains(null))
                labels.Add(null);
            foreach (var piece in pieces)
                if (piece.State == PieceState.Assigned && !labels.Contains(assignments[piece.Capture].ProjectId))
                    labels.Add(assignments[piece.Capture].ProjectId);

            var none = labels.IndexOf(null);
            var emissions = new double[pieces.Count][];
            var evidence = new double[pieces.Count];
            for (var p = 0; p < pieces.Count; p++)
            {
                var emission = emissions[p] = new double[labels.Count];
                Array.Fill(emission, double.NegativeInfinity);
                switch (pieces[p].State)
                {
                    case PieceState.Assigned:
                        emission[labels.IndexOf(assignments[pieces[p].Capture].ProjectId)] = 0;
                        break;
                    case PieceState.Away:
                        emission[none] = 0;
                        break;
                    case PieceState.Guessed when !pieces[p].Learns:
                        // A window that doesn't learn neither teaches nor sways: every label alike, so the time around it
                        // decides. Asked with no words, the classifier would answer with the priors, the project with
                        // the most labelled time, which won once such a window lasted a few minutes (the review's finding 4).
                        for (var l = 0; l < labels.Count; l++)
                            if (labels[l] is not { } id || !notRunning.Contains(id))
                                emission[l] = 0;
                        break;
                    default:
                        var probabilities = classifier.Probabilities(pieces[p].Words, out evidence[p]);
                        // A project outside its dates isn't a guess: the others share its probability.
                        var allowed = 0.0;
                        for (var l = 0; l < probabilities.Length; l++)
                            if (labels[l] is not { } id || !notRunning.Contains(id))
                                allowed += probabilities[l];
                        for (var l = 0; l < probabilities.Length; l++)
                            if (allowed > 0 && (labels[l] is not { } id || !notRunning.Contains(id)))
                                emission[l] = Math.Log(probabilities[l] / allowed);
                        if (probabilities.Length == 0 || allowed <= 0)
                            emission[none] = 0;
                        break;
                }
            }

            var path = BlockPath.Find(ByLength(emissions, pieces), SwitchCost);
            var result = new long?[pieces.Count];
            for (var p = 0; p < pieces.Count; p++)
            {
                result[p] = labels[path[p]];
                if (pieces[p].State == PieceState.Guessed && pieces[p].Learns && path[p] < classifier.Labels.Count)
                {
                    pieces[p].Guess = new GuessedPiece(pieces[p].Length.TotalSeconds, emissions[p], evidence[p], path[p]);
                    pieces[p].Certainty = Certainty(pieces[p].Guess!, Calibration.Fitted);
                }
            }
            return new Day(pieces, result);
        }

        /// <summary>
        /// The guessed pieces' log probabilities counted by their length (<see cref="SecondsPerPiece"/>), as training counts
        /// each capture by its length. A piece cut short by the next capture counts less; one before a gap, idle time or
        /// the day's end counts for as long as it's taken to last, up to the longest a capture lasts (1.5 intervals), as
        /// in training and the totals. Ruled-out labels stay ruled out.
        /// </summary>
        private static double[][] ByLength(double[][] emissions, List<Piece> pieces)
        {
            var weighted = new double[emissions.Length][];
            for (var p = 0; p < emissions.Length; p++)
            {
                var weight = pieces[p].Length.TotalSeconds / SecondsPerPiece;
                if (pieces[p].State != PieceState.Guessed || weight == 1)
                {
                    weighted[p] = emissions[p];
                    continue;
                }
                weighted[p] = new double[emissions[p].Length];
                for (var l = 0; l < emissions[p].Length; l++)
                    weighted[p][l] = double.IsNegativeInfinity(emissions[p][l]) ? double.NegativeInfinity : emissions[p][l] * weight;
            }
            return weighted;
        }
    }
}

/// <summary>The most likely label for each step of a sequence when every change of label costs the same.</summary>
internal static class BlockPath
{
    /// <param name="logEmissions">Per step, the log probability of each label; negative infinity rules a label out.</param>
    /// <param name="switchCost">What changing label costs, in log probability.</param>
    /// <returns>The chosen label's index per step.</returns>
    public static int[] Find(IReadOnlyList<double[]> logEmissions, double switchCost)
    {
        if (logEmissions.Count == 0)
            return [];
        var count = logEmissions[0].Length;
        var score = (double[])logEmissions[0].Clone();
        var from = new int[logEmissions.Count][];
        for (var t = 1; t < logEmissions.Count; t++)
        {
            var best = 0;
            for (var l = 1; l < count; l++)
                if (score[l] > score[best])
                    best = l;
            var next = new double[count];
            var back = from[t] = new int[count];
            for (var l = 0; l < count; l++)
            {
                var stay = score[l];
                var change = score[best] - switchCost;
                back[l] = stay >= change ? l : best;
                next[l] = Math.Max(stay, change) + logEmissions[t][l];
            }
            score = next;
        }

        var path = new int[logEmissions.Count];
        var last = 0;
        for (var l = 1; l < count; l++)
            if (score[l] > score[last])
                last = l;
        path[^1] = last;
        for (var t = logEmissions.Count - 1; t > 0; t--)
            path[t - 1] = from[t][path[t]];
        return path;
    }
}
