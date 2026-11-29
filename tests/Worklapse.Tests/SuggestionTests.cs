using Worklapse.Core.History;
using Worklapse.Core.Projects;
using Worklapse.Core.Storage;
using Worklapse.Core.Suggestions;

namespace Worklapse.Tests;

public class SuggestionTests
{
    private const long Presayo = 1;
    private const long Frankensystem = 2;
    private static readonly TimeSpan Max = TimeSpan.FromSeconds(15);
    private static readonly DateTimeOffset Noon = new(2026, 6, 17, 12, 0, 0, TimeSpan.FromHours(-6));

    private static CaptureRecord Capture(int seconds, string app, string title, bool onTask = true, long? link = null,
        CaptureKind kind = CaptureKind.Active, bool marked = false) =>
        new(seconds, Noon.AddSeconds(seconds), kind, app, null, title, null, onTask, null, marked, [], [], RuleProjectId: link);

    /// <summary>One capture every 10 s from <paramref name="from"/> up to (not including) <paramref name="to"/>.</summary>
    private static IEnumerable<CaptureRecord> Run(int from, int to, string app, string title, bool onTask = true, long? link = null,
        CaptureKind kind = CaptureKind.Active)
    {
        for (var s = from; s < to; s += 10)
            yield return Capture(s, app, title, onTask, link, kind);
    }

    private static ProjectSpan Span(int from, int to, long? project) => new(Noon.AddSeconds(from), Noon.AddSeconds(to), project);

    private static int Seconds(DateTimeOffset time) => (int)(time - Noon).TotalSeconds;

    private static List<string> Words(TrainingExample example) => example.Texts.SelectMany(CaptureWords.Of).ToList();

    private static ProjectClassifier Classifier() => ProjectClassifier.Train([
        new(new CaptureText("rider64.exe", null, "Presayo – MigrateTo1_3.sql"), Presayo, 600),
        new(new CaptureText("WindowsTerminal.exe", null, "Group label presets by printer type"), Presayo, 600),
        new(new CaptureText("WindowsTerminal.exe", null, "Improve bride-of-frankensystem performance"), Frankensystem, 600),
        new(new CaptureText("firefox.exe", "facebook.com", "Facebook"), null, 600),
    ]);

    [Fact]
    public void TitleWordsSplitAtAnythingButLettersAndDigits()
    {
        Assert.Equal(["bride", "of", "frankensystem", "v2"], CaptureWords.Split("bride-of-Frankensystem v2.1 a", 2));
        Assert.Equal(["app:rider64.exe", "title:presayo", "title:sql"], CaptureWords.Of("rider64.exe", null, "Presayo – x.sql"));
    }

    [Fact]
    public void ScreenWordsKeepIdentifiersWholeAndCountEachOnce()
    {
        Assert.Equal(["direct_thermal_preset", "abc"], ScreenWords.Of("direct_thermal_preset 123 ab Abc ABC"));
    }

    [Fact]
    public void ClassifierGuessesTheProjectWhoseWordsMatch()
    {
        var classifier = Classifier();
        var probabilities = classifier.Probabilities(CaptureWords.Of("WindowsTerminal.exe", null, "Add label presets"));
        var best = classifier.Labels[Array.IndexOf(probabilities, probabilities.Max())];

        Assert.Equal(Presayo, best);
        Assert.Equal(1, probabilities.Sum(), precision: 9);
    }

    [Fact]
    public void ScreenWordsCountLessThanTitleWords()
    {
        // The title says Frankensystem; the screen says Presayo once. The title wins.
        var classifier = ProjectClassifier.Train([
            new(new CaptureText(null, null, "frankensystem", ["presayo"]), Frankensystem, 600),
            new(new CaptureText(null, null, "presayo", ["presayo"]), Presayo, 600),
        ]);
        var probabilities = classifier.Probabilities(["title:frankensystem", "screen:presayo"]);

        Assert.True(probabilities[classifier.Labels.ToList().IndexOf(Frankensystem)] > 0.5);
    }

    [Fact]
    public void EvidenceIsTheWordsThatPointToTheProject()
    {
        var classifier = Classifier();
        var evidence = classifier.Evidence([CaptureWords.Of("WindowsTerminal.exe", null, "label presets")], Presayo, 3);

        Assert.Contains("title:presets", evidence);
        Assert.DoesNotContain("app:windowsterminal.exe", evidence); // both projects use the terminal
    }

    [Fact]
    public void ScoresAndEvidenceAreExactlyWhatTheyWereBeforeWordsBecameIds()
    {
        // Recorded from the classifier that counted prefixed strings (5df3e7b), to the last bit; on a copy of the
        // developer's history every capture's probabilities and every suggestion were the same too.
        var classifier = ProjectClassifier.Train([
            new(new CaptureText("rider64.exe", null, "Presayo – MigrateTo1_3.sql", ["presayo", "migrate", "label_presets", "select", "from"]), 1, 600),
            new(new CaptureText("WindowsTerminal.exe", null, "Group label presets by printer type", ["thermal", "printer", "select"]), 1, 250),
            new(new CaptureText("WindowsTerminal.exe", null, "Improve bride-of-frankensystem performance", ["bride", "frankensystem", "from", "the"]), 2, 610),
            new(new CaptureText("SourceGit.exe", null, "bride-of-frankensystem ÄÖÜ 2026", ["commit", "push", "the"]), 2, 15),
            new(new CaptureText("firefox.exe", "facebook.com", "Facebook", ["friends", "the", "printer"]), null, 600),
            new(new CaptureText("firefox.exe", "github.com", "Pull request #12 · presayo", ["review", "presayo"]), 1, 30),
            new([new CaptureText(null, null, "Arduino"), new CaptureText("arduino.exe", null, "servo sketch")], 3, 60),
            new(new CaptureText("explorer.exe", null, "Downloads"), null, 0),
        ]);
        List<string>[] probes =
        [
            CaptureWords.Of("WindowsTerminal.exe", null, "Add label presets", ["select", "printer", "unknownword"]),
            CaptureWords.Of("firefox.exe", "facebook.com", "Facebook – bride", ["the"]),
            CaptureWords.Of("arduino.exe", null, "servo"),
            CaptureWords.Of(null, null, null, ["nothing", "known"]),
            CaptureWords.Of("SourceGit.exe", null, "frankensystem performance presayo", ["commit", "presayo", "frankensystem"]),
        ];
        long[][] probabilities =
        [
            [0x3FEFFFD3132A37B9, 0x3EBDF65012ED3C6D, 0x3E820F5FEBE88891, 0x3EF472E7231CCB0E],
            [0x3E10855C64B31622, 0x3E93DAF8C62DF38B, 0x3FEFFFF700E2F251, 0x3ED0BF8239347D53],
            [0x3ED3EB2719356510, 0x3ED7F921A7A66ED0, 0x3EF101587B4E4CFE, 0x3FEFFFC80B2AA8F6],
            [0x3FDA038C1EBE5FC7, 0x3FD279CACA32D863, 0x3FD1BC99B7DEE436, 0x3F9C60F5F2FE39EF],
            [0x3EF24DD0CD0EF93C, 0x3FEFE02F36093641, 0x3E82F41D7F6F774B, 0x3F6FABE284B9A4BD],
        ];

        Assert.Equal([1, 2, null, 3], classifier.Labels);
        for (var p = 0; p < probes.Length; p++)
            Assert.Equal(probabilities[p], classifier.Probabilities(probes[p]).Select(BitConverter.DoubleToInt64Bits));
        // Evidence over the first probe and the last.
        List<string>[] evidence = [probes[4], probes[0]];
        Assert.Equal(["title:presayo", "title:label", "title:presets", "screen:select", "screen:presayo"], classifier.Evidence(evidence, 1, 8));
        Assert.Equal(["title:frankensystem", "title:performance", "app:windowsterminal.exe", "screen:frankensystem"], classifier.Evidence(evidence, 2, 8));
        Assert.Equal(["screen:printer"], classifier.Evidence(evidence, null, 8));
        Assert.Equal(["app:sourcegit.exe", "screen:commit"], classifier.Evidence(evidence, 3, 8));
        Assert.Equal(["site:facebook.com", "title:facebook", "app:firefox.exe", "screen:printer"], classifier.Evidence([probes[1], probes[0]], null, 8));
        Assert.Equal(["app:arduino.exe", "title:servo"], classifier.Evidence([probes[2], probes[0]], 3, 8));
    }

    [Fact]
    public void TrainingTakesRangesByHandThenLinksAndCountsOffTaskTimeAsNoProject()
    {
        List<CaptureRecord> captures = [
            .. Run(0, 300, "rider64.exe", "Presayo – x.sql"),                                  // in the Presayo range
            .. Run(300, 400, "firefox.exe", "Facebook", onTask: false),                    // in the range, but off-task
            .. Run(400, 600, "SourceGit.exe", "bride-of-frankensystem", link: Frankensystem),  // a short switch inside the range
            .. Run(600, 700, "SourceGit.exe", "bride-of-frankensystem", link: Frankensystem),  // outside: its link teaches
            .. Run(700, 800, "explorer.exe", "Downloads"),                                     // nothing says anything
        ];
        captures.Add(Capture(800, "rider64.exe", "Presayo – x.sql", link: Presayo) with { PendingDelete = true });

        var examples = TrainingSet.FromDay(captures, [Span(0, 600, Presayo)], Max, SuggestionOptOuts.None).ToList();

        Assert.Equal(300, examples.Where(e => e.ProjectId == Presayo).Sum(e => e.Seconds));
        Assert.Equal(100, examples.Where(e => e.ProjectId is null).Sum(e => e.Seconds));
        Assert.Equal(100, examples.Where(e => e.ProjectId == Frankensystem).Sum(e => e.Seconds));
        Assert.DoesNotContain(examples, e => Words(e).Contains("app:explorer.exe"));
    }

    [Fact]
    public void TimeMarkedOnTaskTeachesItsRangesProjectAndOffTaskTeachesNoProject()
    {
        List<CaptureRecord> captures = [
            .. Run(0, 100, "firefox.exe", "A tutorial", onTask: false).Select(c => c with { TaskMark = true }),
            .. Run(100, 200, "rider64.exe", "Presayo – x.sql").Select(c => c with { TaskMark = false }),
            .. Run(200, 300, "rider64.exe", "Presayo – x.sql"),
        ];

        var examples = TrainingSet.FromDay(captures, [Span(0, 300, Presayo)], Max, SuggestionOptOuts.None).ToList();

        Assert.Equal(100, examples.Where(e => e.ProjectId == Presayo && Words(e).Contains("app:firefox.exe")).Sum(e => e.Seconds));
        Assert.Equal(100, examples.Where(e => e.ProjectId is null).Sum(e => e.Seconds));
        Assert.Equal(205, examples.Where(e => e.ProjectId == Presayo).Sum(e => e.Seconds));
    }

    [Fact]
    public void ALongSwitchInsideARangeTeachesTheRangesProject()
    {
        var captures = Run(0, 900, "SourceGit.exe", "bride-of-frankensystem", link: Frankensystem).ToList(); // 15 min

        var examples = TrainingSet.FromDay(captures, [Span(0, 900, Presayo)], Max, SuggestionOptOuts.None).ToList();

        Assert.Equal(905, examples.Where(e => e.ProjectId == Presayo).Sum(e => e.Seconds)); // the last capture counts the maximum
    }

    [Fact]
    public void OptedOutProjectsAndAppsTeachNothing()
    {
        List<CaptureRecord> captures = [
            .. Run(0, 100, "slack.exe", "Total Label", link: Presayo),
            .. Run(100, 200, "rider64.exe", "Admin stuff", link: 3),
            .. Run(200, 300, "rider64.exe", "Presayo – x.sql", link: Presayo),
        ];
        var optOuts = new SuggestionOptOuts(new HashSet<long> { 3 }, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Slack.exe" },
            new HashSet<string>());

        var examples = TrainingSet.FromDay(captures, [], Max, optOuts).ToList();

        Assert.All(examples, e => Assert.Contains("title:presayo", Words(e)));
        Assert.Equal(105, examples.Sum(e => e.Seconds));
    }

    [Fact]
    public void StartersTeachEachProjectsNameLinksAndRules()
    {
        var examples = TrainingSet.Starters(
            [new Project { Id = Presayo, Name = "Presayo" }, new Project { Id = 9, Name = "Old", Archived = true }],
            [new TitleRule(1, Presayo, "Label tools", null)],
            [new ProgramUsage(new ProgramKey(ProgramKind.App, "Presayo.exe"), true, false, TimeSpan.Zero, Presayo)],
            SuggestionOptOuts.None).ToList();

        var starter = Assert.Single(examples);
        Assert.Equal(["title:presayo", "title:label", "title:tools", "app:presayo.exe"], Words(starter));
    }

    [Fact]
    public void ThePathIgnoresFlickerButFollowsALongChange()
    {
        double[] A = [Math.Log(0.8), Math.Log(0.2)], B = [Math.Log(0.2), Math.Log(0.8)];

        Assert.Equal([0, 0, 0, 0, 0], BlockPath.Find([A, A, B, A, A], 6));
        // Each A step favours A by log 4 ≈ 1.39: two of them don't pay for a switch, five do.
        Assert.Equal([1, 1, 1, 1, 1, 1, 1, 1], BlockPath.Find([A, A, B, B, B, B, B, B], 6));
        Assert.Equal([0, 0, 0, 0, 0, 1, 1, 1, 1, 1], BlockPath.Find([A, A, A, A, A, B, B, B, B, B], 6));
    }

    [Fact]
    public void EachProjectsGuessedTimeIsAStretchAndTheTimeAwayBetweenIsABreak()
    {
        List<CaptureRecord> captures = [
            .. Run(0, 300, "rider64.exe", "Presayo – x.sql", link: Presayo),             // already Presayo, by its rule
            .. Run(300, 600, "WindowsTerminal.exe", "Group label presets by printer type"),
            .. Run(600, 900, "firefox.exe", "Facebook", onTask: false),             // 5 min away: a break
            .. Run(900, 1200, "WindowsTerminal.exe", "Group label presets by printer type"),
            .. Run(1200, 1500, "WindowsTerminal.exe", "Improve bride-of-frankensystem performance"),
            .. Run(1500, 1800, "WindowsTerminal.exe", "Group label presets by printer type"),
            .. Run(1800, 1860, "WindowsTerminal.exe", "", kind: CaptureKind.Idle),    // 1 min away: part of the stretch
            .. Run(1860, 2100, "WindowsTerminal.exe", "Group label presets by printer type"),
            // 40 minutes not recorded: past the split limit, so no break.
            .. Run(4500, 4800, "WindowsTerminal.exe", "Improve bride-of-frankensystem performance"),
        ];

        var day = SuggestionBuilder.ForDay(captures, [], Classifier(), SuggestionLimits.Default, Max, SuggestionOptOuts.None);

        Assert.Equal([(Presayo, 300, 600), (Presayo, 900, 1200), (Frankensystem, 1200, 1500), (Presayo, 1500, 2105), (Frankensystem, 4500, 4805)],
            day.Stretches.Select(s => (s.ProjectId, Seconds(s.Start), Seconds(s.End))));
        var glance = day.Stretches[3];
        Assert.Equal(TimeSpan.FromSeconds(300 + 60 + 245), glance.Adds);
        Assert.Contains("title:presets", glance.Evidence);
        Assert.False(glance.IsUnsure);
        Assert.InRange(glance.LeastSure, glance.Start, glance.End);

        var away = Assert.Single(day.Breaks);
        Assert.Equal((600, 900, (long?)Presayo), (Seconds(away.Start), Seconds(away.End), away.Inside));
    }

    [Fact]
    public void AnotherProjectsTimeIsNeverInsideAStretch()
    {
        // As on 22 October: Presayo guessed, YouTube, Frankensystem by its rule, a short Presayo guess, Frankensystem guessed.
        List<CaptureRecord> captures = [
            .. Run(0, 600, "WindowsTerminal.exe", "Group label presets by printer type"),
            .. Run(600, 900, "firefox.exe", "YouTube", onTask: false),
            .. Run(900, 1260, "WindowsTerminal.exe", "Improve bride-of-frankensystem performance", link: Frankensystem),
            .. Run(1260, 1380, "WindowsTerminal.exe", "Group label presets by printer type"),
            .. Run(1380, 1800, "WindowsTerminal.exe", "Improve bride-of-frankensystem performance"),
        ];

        var day = SuggestionBuilder.ForDay(captures, [], Classifier(), SuggestionLimits.Default, Max, SuggestionOptOuts.None);

        Assert.Equal([(Presayo, 0, 600), (Presayo, 1260, 1380), (Frankensystem, 1380, 1805)],
            day.Stretches.Select(s => (s.ProjectId, Seconds(s.Start), Seconds(s.End))));
        var away = Assert.Single(day.Breaks);
        Assert.Equal((600, 900, Presayo, Frankensystem, (long?)null),
            (Seconds(away.Start), Seconds(away.End), away.Before, away.After, away.Inside));
    }

    [Fact]
    public void ABreakBetweenTimeThatHasAProjectIsOfferedOnItsOwn()
    {
        List<CaptureRecord> captures = [
            .. Run(0, 300, "WindowsTerminal.exe", "bride-of-frankensystem", link: Frankensystem),
            .. Run(300, 600, "WindowsTerminal.exe", "", kind: CaptureKind.Idle),      // waiting for a build?
            .. Run(600, 900, "WindowsTerminal.exe", "bride-of-frankensystem", link: Frankensystem),
        ];

        var day = SuggestionBuilder.ForDay(captures, [], Classifier(), SuggestionLimits.Default, Max, SuggestionOptOuts.None);

        Assert.Empty(day.Stretches);
        var away = Assert.Single(day.Breaks);
        Assert.Equal((300, 600, (long?)Frankensystem), (Seconds(away.Start), Seconds(away.End), away.Inside));
    }

    [Fact]
    public void ProjectsWorkedOnInTurnAreStretchesOfTheirOwn()
    {
        List<CaptureRecord> captures = [
            .. Run(0, 600, "WindowsTerminal.exe", "Group label presets by printer type"),
            .. Run(600, 1500, "WindowsTerminal.exe", "Improve bride-of-frankensystem performance"),
            .. Run(1500, 2100, "WindowsTerminal.exe", "Group label presets by printer type"),
        ];

        var day = SuggestionBuilder.ForDay(captures, [], Classifier(), SuggestionLimits.Default, Max, SuggestionOptOuts.None);

        Assert.Equal([(Presayo, 0, 600), (Frankensystem, 600, 1500), (Presayo, 1500, 2105)],
            day.Stretches.Select(s => (s.ProjectId, Seconds(s.Start), Seconds(s.End))));
        Assert.Empty(day.Breaks);
    }

    [Fact]
    public void TimeSetByHandIsLeftAloneEvenWhenSetToNoProject()
    {
        List<CaptureRecord> captures = [
            .. Run(0, 300, "WindowsTerminal.exe", "Group label presets by printer type"),
            .. Run(300, 600, "WindowsTerminal.exe", "Group label presets by printer type"),   // set to no project by hand
            .. Run(600, 900, "WindowsTerminal.exe", "Group label presets by printer type"),
        ];

        var day = SuggestionBuilder.ForDay(captures, [Span(300, 600, null)], Classifier(), SuggestionLimits.Default, Max, SuggestionOptOuts.None);

        Assert.Equal([(0, 300, 300.0), (600, 905, 305.0)], day.Stretches.Select(s => (Seconds(s.Start), Seconds(s.End), s.Adds.TotalSeconds)));
        Assert.Empty(day.Breaks); // the range by hand is no time away
    }

    [Fact]
    public void NothingIsSuggestedWhereEverythingHasAProject()
    {
        var captures = Run(0, 600, "rider64.exe", "Presayo – x.sql", link: Presayo).ToList();

        var day = SuggestionBuilder.ForDay(captures, [], Classifier(), SuggestionLimits.Default, Max, SuggestionOptOuts.None);

        Assert.Empty(day.Stretches);
        Assert.Empty(day.Breaks);
    }

    [Fact]
    public void AProjectNeverSuggestedIsntSuggested()
    {
        var captures = Run(0, 600, "WindowsTerminal.exe", "Group label presets by printer type").ToList();
        var optOuts = new SuggestionOptOuts(new HashSet<long> { Presayo }, new HashSet<string>(), new HashSet<string>());

        Assert.DoesNotContain(SuggestionBuilder.ForDay(captures, [], Classifier(), SuggestionLimits.Default, Max, optOuts).Stretches,
            s => s.ProjectId == Presayo);
    }
    [Theory]
    [InlineData(60)]
    [InlineData(90)]
    [InlineData(120)]
    [InlineData(150)]
    [InlineData(180)]
    [InlineData(300)]
    [InlineData(1200)]
    public void TimeInAnAppThatDoesntLearnFollowsTheWorkAroundIt(int slackSeconds)
    {
        // The review's probe C: A has 60% of the labelled time, B 20%, none 20%. Slack doesn't learn; inside B's work
        // it used to be guessed as A (the priors) once it ran past two minutes.
        const long a = 1, b = 2;
        var classifier = ProjectClassifier.Train([
            new(new CaptureText("rider64.exe", null, "alpha widget"), a, 3600),
            new(new CaptureText("git.exe", null, "beta gadget"), b, 1200),
            new(new CaptureText("firefox.exe", "facebook.com", "Facebook"), null, 1200),
        ]);
        var optOuts = SuggestionOptOuts.None with { UnlearnedApps = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "slack.exe" } };
        var end = 1200 + slackSeconds;
        List<CaptureRecord> captures = [
            .. Run(0, 600, "git.exe", "beta gadget"),
            .. Run(600, 600 + slackSeconds, "slack.exe", "general"),
            .. Run(600 + slackSeconds, end, "git.exe", "beta gadget"),
        ];

        var day = SuggestionBuilder.ForDay(captures, [], classifier, SuggestionLimits.Default, Max, optOuts);

        var stretch = Assert.Single(day.Stretches);
        Assert.Equal((b, 0, end + 5), (stretch.ProjectId, Seconds(stretch.Start), Seconds(stretch.End)));
        // Certain as B's own windows are: Slack's time says nothing either way.
        var bOnly = SuggestionBuilder.ForDay(Run(0, 600, "git.exe", "beta gadget").ToList(), [], classifier, SuggestionLimits.Default, Max, optOuts);
        Assert.Equal(Assert.Single(bOnly.Stretches).Confidence, stretch.Confidence, precision: 12);
    }

    [Fact]
    public void TimeInAnAppThatDoesntLearnWithNothingAroundItIsntSuggested()
    {
        var optOuts = SuggestionOptOuts.None with { UnlearnedApps = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "slack.exe" } };
        var captures = Run(0, 1200, "slack.exe", "general").ToList();

        Assert.Empty(SuggestionBuilder.ForDay(captures, [], Classifier(), SuggestionLimits.Default, Max, optOuts).Stretches);
    }
    [Theory]
    [InlineData(5)]
    [InlineData(10)]
    [InlineData(30)]
    [InlineData(60)]
    public void TheSameHourGivesTheSameStretchesAtAnyCaptureInterval(int interval)
    {
        // The review's probe B: 20 minutes of windows leaning 55% toward A in the middle of B's work. At 30 s the switch
        // cost, charged once per capture, used to outweigh them: one B stretch of an hour.
        const long a = 1, b = 2;
        var classifier = ProjectClassifier.Train([
            new(new CaptureText("term", null, "common alpha"), a, 1000),
            new(new CaptureText("term", null, "common alpha"), b, 820),
            new(new CaptureText("term", null, "common beta"), b, 180),
        ]);
        var max = TimeSpan.FromSeconds(interval * 1.5);
        var captures = new List<CaptureRecord>();
        for (var t = 0; t < 3600; t += interval)
            captures.Add(Capture(t, "term", t is >= 1200 and < 2400 ? "common alpha" : "beta"));

        var day = SuggestionBuilder.ForDay(captures, [], classifier, SuggestionLimits.Default, max, SuggestionOptOuts.None);

        Assert.Equal([(b, 0, 1200), (a, 1200, 2400), (b, 2400, 3600 - interval + (int)max.TotalSeconds)],
            day.Stretches.Select(s => (s.ProjectId, Seconds(s.Start), Seconds(s.End))));
    }

    [Fact]
    public void ManyWeakWordsOffOneScreenMakeAStretchModestlySure()
    {
        // The review's probe D: 150 words, each on 55% of A's screens and 45% of B's. Naive Bayes counts each as a clue of
        // its own, so all 150 made it 99.99% sure; they're nearer one weak clue seen 150 times.
        const long a = 1, b = 2;
        var words = Enumerable.Range(0, 150).Select(i => $"word{i}").ToList();
        var classifier = ProjectClassifier.Train(words.SelectMany(word => new TrainingExample[]
        {
            new(new CaptureText(null, null, null, [word]), a, 55),
            new(new CaptureText(null, null, null, ["filler"]), a, 45),
            new(new CaptureText(null, null, null, [word]), b, 45),
            new(new CaptureText(null, null, null, ["filler"]), b, 55),
        }));
        var labelA = classifier.Labels.ToList().IndexOf(a);
        double Raw(int n) => classifier.Probabilities(CaptureWords.Of(null, null, null, words[..n]))[labelA];
        double Shown(int n)
        {
            var probabilities = classifier.Probabilities(CaptureWords.Of(null, null, null, words[..n]), out var evidence);
            var piece = new SuggestionBuilder.GuessedPiece(10, probabilities.Select(p => Math.Log(p)).ToArray(), evidence, labelA);
            return SuggestionBuilder.Certainty(piece, Calibration.Fitted);
        }

        Assert.Equal(0.5147, Raw(1), precision: 4);
        Assert.True(Raw(150) > 0.9998);
        Assert.InRange(Shown(1), 0.5, 0.52);
        Assert.InRange(Shown(20), 0.53, 0.6);
        Assert.InRange(Shown(150), 0.6, 0.75);
        Assert.True(Shown(1) < Shown(5) && Shown(5) < Shown(20) && Shown(20) < Shown(150));

        // Ten minutes of such a screen, as a stretch: modestly sure, and shown unsure.
        var captures = Run(0, 600, "term", "").ToList();
        var stretch = Assert.Single(SuggestionBuilder.ForDay(captures, [], classifier, SuggestionLimits.Default, Max, SuggestionOptOuts.None,
            _ => words).Stretches);
        Assert.Equal(a, stretch.ProjectId);
        Assert.Equal(Shown(150), stretch.Confidence, precision: 9);
        Assert.True(stretch.IsUnsure);
    }

    [Fact]
    public void AStretchsCertaintyIsCalibratedAfterThePathChose()
    {
        // The path chooses from the classifier's probabilities as they are; the certainty shown is worked out after it,
        // lower than the classifier's own.
        var classifier = Classifier();
        List<CaptureRecord> captures =
        [
            .. Run(0, 900, "WindowsTerminal.exe", "Group label presets by printer type"),
            .. Run(900, 1500, "WindowsTerminal.exe", "Improve bride-of-frankensystem performance"),
        ];
        var candidates = SuggestionBuilder.Candidates(captures, [], classifier, SuggestionLimits.Default, Max, SuggestionOptOuts.None);

        Assert.Equal([(Presayo, 0, 900), (Frankensystem, 900, 1505)],
            candidates.Select(c => (c.Suggestion.ProjectId, Seconds(c.Suggestion.Start), Seconds(c.Suggestion.End))));
        foreach (var candidate in candidates)
        {
            var asItWas = SuggestionBuilder.Confidence(candidate.Guessed, Calibration.None);
            Assert.True(asItWas > 0.99);
            Assert.True(candidate.Suggestion.Confidence < asItWas);
            Assert.Equal(SuggestionBuilder.Confidence(candidate.Guessed, Calibration.Fitted), candidate.Suggestion.Confidence, precision: 12);
        }
    }
}
