using System.Text;
using System.Text.Json;
using Worklapse.Core.History;
using Worklapse.Core.Projects;
using Worklapse.Core.Settings;
using Worklapse.Core.Storage;
using Worklapse.Core.Suggestions;

namespace Worklapse.Tests;

/// <summary>
/// Measures the project classifier on real history: each day with ranges set by hand is guessed by a classifier trained on
/// every other day, and compared with what the developer set. Explicit, so it runs only when asked:
/// <code>
/// WORKLAPSE_EVAL_DATA=&lt;a folder holding a COPY of worklapse.db&gt; Worklapse.Tests.exe -method "*SuggestionEvaluation*" -explicit only -showliveoutput on
/// </code>
/// Optional: WORKLAPSE_EVAL_OCR, the words read off screens: "db" for those in the database (screen_words), or a .jsonl of
/// {"id": capture id, "text": text read off its screen}; unset for none. WORKLAPSE_EVAL_FULL_DAYS,
/// comma-separated days labelled frame by frame (outside their ranges, links count and the rest is no project; on other
/// days time outside ranges isn't scored). Never point it at the real data folder: opening it may migrate the database.
/// It also fits how certainty is calibrated (<see cref="Calibration"/>) and prints the constants to copy, with how sure
/// the stretches were shown against how often they were right, before and after, on days the fit didn't see.
/// </summary>
public class SuggestionEvaluation
{
    [Fact(Explicit = true)]
    public void LeaveOneDayOut()
    {
        var folder = Environment.GetEnvironmentVariable("WORKLAPSE_EVAL_DATA");
        Assert.False(string.IsNullOrEmpty(folder), "Set WORKLAPSE_EVAL_DATA to a folder holding a copy of worklapse.db");
        var fullDays = (Environment.GetEnvironmentVariable("WORKLAPSE_EVAL_FULL_DAYS") ?? "2026-06-17")
            .Split(',', StringSplitOptions.RemoveEmptyEntries).Select(d => DateOnly.ParseExact(d.Trim(), "yyyy-MM-dd")).ToHashSet();
        var source = Environment.GetEnvironmentVariable("WORKLAPSE_EVAL_OCR");
        var screen = source == "db" ? [] : ReadScreenWords(source);
        Func<long, IReadOnlyCollection<string>?>? screenWords = screen is null ? null : id => screen.GetValueOrDefault(id);

        var max = TimeSpan.FromSeconds(15);
        using var history = new HistoryStore(WorklapseDatabase.Open(folder!));
        var stored = new ScreenWordStore(history.Database);
        var projects = new ProjectStore(history.Database);
        var days = new List<(DateOnly Day, DayHistory History, List<ProjectSpan> Spans)>();
        foreach (var day in history.GetDays())
        {
            var (start, end) = history.DayRange(day);
            var spans = projects.GetSpans(start, end);
            if (spans.Count == 0)
                continue;
            days.Add((day, history.LoadDay(day), spans));
            if (source == "db")
                foreach (var (id, words) in stored.Get(start, end))
                    screen![id] = words;
        }
        var starters = TrainingSet.Starters(projects.GetProjects(), projects.GetTitleRules(), history.GetPrograms(max), SuggestionOptOuts.None).ToList();
        var examples = days.ToDictionary(d => d.Day, d => TrainingSet.FromDay(d.History.Captures, d.Spans, max, SuggestionOptOuts.None, screenWords).ToList());

        var report = new StringBuilder();
        report.AppendLine($"{"day",-10} {"min",5} {"rules",6} {"guess",6} {"filled",7}   (filled: links and rules kept, the rest guessed, scored where nothing was linked)");
        var totals = new Score[3];
        var stretches = new List<HeldOut>();
        foreach (var (day, dayHistory, spans) in days)
        {
            var classifier = ProjectClassifier.Train(days.Where(d => d.Day != day).SelectMany(d => examples[d.Day]).Concat(starters));
            var captures = dayHistory.Captures;
            var truth = Truth(captures, spans, fullDays.Contains(day));
            var seconds = captures.Select((c, i) => i + 1 < captures.Count ? Math.Min((captures[i + 1].Time - c.Time).TotalSeconds, max.TotalSeconds) : max.TotalSeconds).ToArray();

            // Links and title rules alone; the classifier guessing everything; and as in use: the day's ranges not set yet,
            // links and rules kept, the classifier filling the rest (scored only where nothing was linked).
            var rules = captures.Select(c => c.IsActive ? c.LinkedProjectId : null).ToArray();
            var guessed = SuggestionBuilder.Guess(captures, spans, classifier, max, SuggestionOptOuts.None, screenWords, useAssignments: false);
            var filled = SuggestionBuilder.Guess(captures, [], classifier, max, SuggestionOptOuts.None, screenWords, useAssignments: true);
            var scores = new[]
            {
                Score.Of(truth, rules, seconds, _ => true),
                Score.Of(truth, guessed, seconds, _ => true),
                Score.Of(truth, filled, seconds, i => captures[i].LinkedProjectId is null),
            };
            for (var s = 0; s < scores.Length; s++)
                totals[s] = totals[s].Add(scores[s]);
            report.AppendLine($"{day:yyyy-MM-dd} {scores[0].Seconds / 60,5:F0} {scores[0].Accuracy,6:P0} {scores[1].Accuracy,6:P0} {scores[2].Accuracy,7:P0}");

            // The stretches worth offering at any certainty (the day's ranges not set yet), with what their certainty rests
            // on, and how much of what each adds is right: as read here, and with the window titles alone, as where the
            // screen isn't read (Linux; an app with Read screen off) from the same history.
            foreach (var (regime, words) in screenWords is null ? [(Regime.Titles, null)] : new[] { (Regime.Screen, screenWords), (Regime.Titles, null) })
                foreach (var candidate in SuggestionBuilder.Candidates(captures, [], classifier, SuggestionLimits.Default, max, SuggestionOptOuts.None, words))
                {
                    var suggestion = candidate.Suggestion;
                    var adds = Score.Of(truth, captures.Select(_ => (long?)suggestion.ProjectId).ToArray(), seconds,
                        i => captures[i].LinkedProjectId is null && captures[i].Time >= suggestion.Start && captures[i].Time < suggestion.End);
                    if (adds.Seconds > 0)
                        stretches.Add(new HeldOut(day, regime, candidate.Guessed, adds));
                }
        }
        report.AppendLine($"{"all days",-10} {totals[0].Seconds / 60,5:F0} {totals[0].Accuracy,6:P1} {totals[1].Accuracy,6:P1} {totals[2].Accuracy,7:P1}");
        Calibrate(report, stretches);
        TestContext.Current.TestOutputHelper?.WriteLine(report.ToString());
    }

    /// <summary>
    /// How sure stretches are shown against how often they're right, and the calibration fitted on these days
    /// (<see cref="Calibration"/>, to copy into its constants): the classifier's certainty as it was, one temperature for
    /// every capture, and the temperature growing as the square root of the capture's words (what is used), each fitted
    /// with each day left out in turn and scored on that day, so the scores are on days the fit didn't see. Then what each
    /// threshold would offer or mark unsure.
    /// </summary>
    private static void Calibrate(StringBuilder report, List<HeldOut> stretches)
    {
        var days = stretches.Select(s => s.Day).Distinct().ToList();
        var fitted = Fit(stretches, Calibration.FittedExponent);
        var free = FitExponent(stretches);
        report.AppendLine();
        report.AppendLine($"Fitted on all {days.Count} days: Calibration.FittedTemperature {fitted.Temperature:F2} (with FittedExponent " +
                          $"{fitted.Exponent}); with the exponent fitted too {free.Temperature:F2}, exponent {free.Exponent:F2}; " +
                          $"one temperature for every capture {Fit(stretches, 0).Temperature:F2}");

        // Each day's stretches scored at what was fitted on the other days.
        var heldOut = new (Calibration One, Calibration Fitted)[days.Count];
        Parallel.For(0, days.Count, d =>
        {
            var others = stretches.Where(s => s.Day != days[d]).ToList();
            heldOut[d] = (Fit(others, 0), Fit(others, Calibration.FittedExponent));
        });
        var byDay = days.Select((day, d) => (day, d)).ToDictionary(x => x.day, x => heldOut[x.d]);
        var ways = new (string Name, Func<HeldOut, double> Certainty)[]
        {
            ("as before 2026-11-29 (Calibration.None)", s => SuggestionBuilder.Confidence(s.Pieces, Calibration.None)),
            ("one temperature, fitted with the day left out", s => SuggestionBuilder.Confidence(s.Pieces, byDay[s.Day].One)),
            ("as used, fitted with the day left out", s => SuggestionBuilder.Confidence(s.Pieces, byDay[s.Day].Fitted)),
            ($"as shown (Calibration.Fitted, {Calibration.FittedTemperature}; fitted on these days)", s => SuggestionBuilder.Confidence(s.Pieces, Calibration.Fitted)),
        };
        foreach (var regime in stretches.Select(s => s.Regime).Distinct())
            foreach (var (name, certainty) in ways)
            {
                var shown = stretches.Where(s => s.Regime == regime).Select(s => (Stretch: s, Certainty: certainty(s))).ToList();
                report.AppendLine();
                report.AppendLine($"{Name(regime)}, {name}: ECE {Ece(shown):P1}, log loss {LogLoss(shown):F3}, Brier {Brier(shown):F3}");
                report.AppendLine($"{"certainty",-10} {"stretches",9} {"min",6} {"shown",6} {"right",6}");
                for (var b = 0; b < CertaintyBands.Length; b++)
                {
                    var upper = b + 1 < CertaintyBands.Length ? CertaintyBands[b + 1] : 1.01;
                    var band = shown.Where(s => s.Certainty >= CertaintyBands[b] && s.Certainty < upper).ToList();
                    var seconds = band.Sum(s => s.Stretch.Adds.Seconds);
                    report.AppendLine($"{$"{CertaintyBands[b]:P0}–{Math.Min(upper, 1):P0}",-10} {band.Count,9} {seconds / 60,6:F0} " +
                                      (seconds > 0 ? $"{band.Sum(s => s.Certainty * s.Stretch.Adds.Seconds) / seconds,6:P0} {band.Sum(s => s.Stretch.Adds.Right) / seconds,6:P0}" : ""));
                }
            }

        // What a threshold divides, with each day held out: offered (Offer when) or sure (Accept Sure) at or above it, not
        // offered or unsure below.
        foreach (var regime in stretches.Select(s => s.Regime).Distinct())
            foreach (var (name, certainty) in new[] { ways[0], ways[2] })
            {
                var shown = stretches.Where(s => s.Regime == regime).Select(s => (Stretch: s, Certainty: certainty(s))).ToList();
                report.AppendLine();
                report.AppendLine($"{Name(regime)}, {name}: at or above each threshold, and below");
                report.AppendLine($"{"threshold",-10} {"stretches",9} {"min",6} {"right",6}   {"below",6} {"min",6} {"right",6}");
                foreach (var threshold in Thresholds)
                {
                    var (above, below) = (shown.Where(s => s.Certainty >= threshold).ToList(), shown.Where(s => s.Certainty < threshold).ToList());
                    report.AppendLine($"{threshold,-10:P0} {above.Count,9} {Minutes(above),6:F0} {Right(above),6:P0}   {below.Count,6} {Minutes(below),6:F0} {Right(below),6:P0}");
                }
            }

        // The settings as they were (the classifier's certainty, unsure below 95%) and as they are now, held out.
        var defaults = new WorklapseSettings().MinimumCertainty / 100.0;
        foreach (var regime in stretches.Select(s => s.Regime).Distinct())
            foreach (var (name, certainty, offer, unsure) in new[] { (ways[0].Name, ways[0].Certainty, 0.51, 0.95), (ways[2].Name, ways[2].Certainty, defaults, Suggestion.UnsureBelow) })
            {
                var offered = stretches.Where(s => s.Regime == regime).Select(s => (Stretch: s, Certainty: certainty(s))).Where(s => s.Certainty >= offer).ToList();
                var (sure, notSure) = (offered.Where(s => s.Certainty >= unsure).ToList(), offered.Where(s => s.Certainty < unsure).ToList());
                report.AppendLine();
                report.AppendLine($"{Name(regime)}, {name}, offered from {offer:P0}, unsure below {unsure:P0}: offered {offered.Count} " +
                                  $"({Minutes(offered):F0} min, {Right(offered):P0} right); sure {sure.Count} ({Minutes(sure):F0} min, {Right(sure):P0}); " +
                                  $"unsure {notSure.Count} ({Minutes(notSure):F0} min, {Right(notSure):P0})");
            }

        static string Name(Regime regime) => regime == Regime.Screen ? "Screen words read" : "Window titles alone";
        static double Minutes(List<(HeldOut Stretch, double Certainty)> s) => s.Sum(x => x.Stretch.Adds.Seconds) / 60;
        static double Right(List<(HeldOut Stretch, double Certainty)> s) => s.Sum(x => x.Stretch.Adds.Right) / s.Sum(x => x.Stretch.Adds.Seconds);
    }

    /// <summary>Where the certainty bands start.</summary>
    private static readonly double[] CertaintyBands = [0, 0.1, 0.2, 0.3, 0.4, 0.5, 0.6, 0.7, 0.8, 0.9, 0.95, 0.99];

    private static readonly double[] Thresholds = [0.3, 0.4, 0.45, 0.5, 0.51, 0.55, 0.6, 0.65, 0.7, 0.75, 0.8, 0.85, 0.9, 0.95];

    /// <summary>The temperature, at this exponent, that makes the stretches' certainty likeliest (least log loss).</summary>
    private static Calibration Fit(List<HeldOut> stretches, double exponent) =>
        new(Minimize(t => Loss(stretches, new Calibration(t, exponent)), 0.01, 1000), exponent);

    /// <summary>The temperature and exponent that together make the stretches' certainty likeliest.</summary>
    private static Calibration FitExponent(List<HeldOut> stretches)
    {
        var calibration = Fit(stretches, Calibration.FittedExponent);
        for (var round = 0; round < 4; round++)
        {
            var temperature = calibration.Temperature;
            var exponent = Minimize(e => Loss(stretches, new Calibration(temperature, e - 1)), 1, 2) - 1;
            calibration = Fit(stretches, exponent);
        }
        return calibration;
    }

    private static double Loss(List<HeldOut> stretches, Calibration calibration) =>
        LogLoss(stretches.Select(s => (s, SuggestionBuilder.Confidence(s.Pieces, calibration))).ToList());

    /// <summary>Where <paramref name="loss"/> is least between two positive numbers, by golden-section search on its log.</summary>
    private static double Minimize(Func<double, double> loss, double from, double to)
    {
        var ratio = (Math.Sqrt(5) - 1) / 2;
        var (a, b) = (Math.Log(from), Math.Log(to));
        var (c, d) = (b - ratio * (b - a), a + ratio * (b - a));
        var (fc, fd) = (loss(Math.Exp(c)), loss(Math.Exp(d)));
        for (var i = 0; i < 30; i++)
            if (fc < fd)
            {
                (b, d, fd) = (d, c, fc);
                c = b - ratio * (b - a);
                fc = loss(Math.Exp(c));
            }
            else
            {
                (a, c, fc) = (c, d, fd);
                d = a + ratio * (b - a);
                fd = loss(Math.Exp(d));
            }
        return Math.Exp((a + b) / 2);
    }

    /// <summary>
    /// Log loss of each stretch's certainty against the share of it that's right, weighted by its length where the truth
    /// is known.
    /// </summary>
    private static double LogLoss(List<(HeldOut Stretch, double Certainty)> shown)
    {
        var (loss, seconds) = (0.0, 0.0);
        foreach (var (stretch, certainty) in shown)
        {
            var (p, right) = (Math.Clamp(certainty, 1e-6, 1 - 1e-6), stretch.Adds.Accuracy);
            loss -= stretch.Adds.Seconds * (right * Math.Log(p) + (1 - right) * Math.Log(1 - p));
            seconds += stretch.Adds.Seconds;
        }
        return loss / seconds;
    }

    private static double Brier(List<(HeldOut Stretch, double Certainty)> shown) =>
        shown.Sum(s => s.Stretch.Adds.Seconds * Math.Pow(s.Stretch.Adds.Accuracy - s.Certainty, 2)) / shown.Sum(s => s.Stretch.Adds.Seconds);

    /// <summary>Expected calibration error: how far shown is from right in each band (<see cref="CertaintyBands"/>), by time.</summary>
    private static double Ece(List<(HeldOut Stretch, double Certainty)> shown) =>
        shown.GroupBy(s => Array.FindLastIndex(CertaintyBands, b => s.Certainty >= b))
            .Sum(band => Math.Abs(band.Sum(s => s.Stretch.Adds.Right - s.Certainty * s.Stretch.Adds.Seconds)))
        / shown.Sum(s => s.Stretch.Adds.Seconds);

    private enum Regime
    {
        /// <summary>With the words read off the screen, as on Windows.</summary>
        Screen,

        /// <summary>With the window titles alone, as where nothing is read: the same classifier, trained with screen words.</summary>
        Titles,
    }

    /// <summary>A stretch worth offering on a day left out of training, what its certainty rests on, and how much of it is right.</summary>
    private sealed record HeldOut(DateOnly Day, Regime Regime, IReadOnlyList<SuggestionBuilder.GuessedPiece> Pieces, Score Adds);

    /// <summary>
    /// What the developer says each active capture is: its range by hand (none if the range has none), else on a day
    /// labelled frame by frame its link or rule (none without one); null where unknown. Off-task time is no project.
    /// </summary>
    private static Label?[] Truth(IReadOnlyList<CaptureRecord> captures, IReadOnlyList<ProjectSpan> spans, bool fullDay)
    {
        var assignments = TrainingSet.Assignments(captures, spans);
        var truth = new Label?[captures.Count];
        for (var i = 0; i < captures.Count; i++)
        {
            var capture = captures[i];
            if (!capture.IsActive || capture.PendingDelete)
                continue;
            if (assignments[i].ByHand)
                truth[i] = new Label(capture.OnTask ? assignments[i].ProjectId : null);
            else if (fullDay)
                truth[i] = new Label(capture.OnTask ? capture.LinkedProjectId : null);
        }
        return truth;
    }

    private static Dictionary<long, IReadOnlyCollection<string>>? ReadScreenWords(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return null;
        var words = new Dictionary<long, IReadOnlyCollection<string>>();
        foreach (var line in File.ReadLines(path))
        {
            using var json = JsonDocument.Parse(line);
            words[json.RootElement.GetProperty("id").GetInt64()] = ScreenWords.Of(json.RootElement.GetProperty("text").GetString() ?? "");
        }
        return words;
    }

    /// <summary>A project, or none: what a capture is, told apart from "not known".</summary>
    private readonly record struct Label(long? ProjectId);

    private readonly record struct Score(double Right, double Seconds)
    {
        public double Accuracy => Seconds > 0 ? Right / Seconds : double.NaN;

        public Score Add(Score other) => new(Right + other.Right, Seconds + other.Seconds);

        public static Score Of(Label?[] truth, long?[] guess, double[] seconds, Func<int, bool> counts)
        {
            var score = new Score();
            for (var i = 0; i < truth.Length; i++)
                if (truth[i] is { } label && counts(i))
                    score = score.Add(new Score(label.ProjectId == guess[i] ? seconds[i] : 0, seconds[i]));
            return score;
        }
    }
}
