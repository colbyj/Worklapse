using Worklapse.Core.History;
using Worklapse.Core.Projects;
using Worklapse.Core.Settings;
using Worklapse.Core.Storage;
using Worklapse.Core.Suggestions;

namespace Worklapse.Tests;

/// <summary>The trained classifier saved in the data folder, and when a saved one is used.</summary>
public class ClassifierFileTests
{
    private static readonly TimeSpan Max = new WorklapseSettings().MaxCaptureLength;
    private static readonly DateTimeOffset Nine = new(2026, 6, 17, 9, 0, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 6, 17, 9, 0, 0)));
    private static readonly DateOnly Day = DateOnly.FromDateTime(Nine.LocalDateTime);

    /// <summary>Not what the history teaches: a saved classifier that is used shows by its one label.</summary>
    private static readonly ProjectClassifier Sentinel = ProjectClassifier.Train([new(new CaptureText("sentinel.exe", null, "sentinel"), 99, 600)]);

    private static readonly TrainingExample[] Examples =
    [
        new(new CaptureText("rider64.exe", null, "Presayo – MigrateTo1_3.sql", ["presayo", "migrate", "label_presets", "select"]), 1, 600),
        new(new CaptureText("WindowsTerminal.exe", null, "Improve bride-of-frankensystem performance", ["bride", "frankensystem", "the"]), 2, 610),
        new(new CaptureText("firefox.exe", "facebook.com", "Facebook – ÄÖÜ", ["friends", "the"]), null, 600),
        new([new CaptureText(null, null, "Arduino"), new CaptureText("arduino.exe", null, "servo sketch")], 3, 60),
    ];

    private static readonly List<string>[] Probes =
    [
        CaptureWords.Of("WindowsTerminal.exe", null, "label presets bride", ["select", "unknown"]),
        CaptureWords.Of("firefox.exe", "facebook.com", "Facebook", ["the"]),
        CaptureWords.Of("arduino.exe", null, "servo"),
    ];

    /// <summary>Yesterday set to Presayo by hand; today the same work, not set.</summary>
    private sealed class Labelled : IDisposable
    {
        private readonly TempFolder _folder = new();

        public Labelled()
        {
            History = new HistoryStore(WorklapseDatabase.Open(_folder.Path));
            Projects = new ProjectStore(History.Database);
            Presayo = Projects.AddProject("Presayo", null);
            var recording = new RecordingStore(History.Database);
            var terminal = recording.GetOrAddApp("WindowsTerminal.exe", null);
            History.SetOnTask(new ProgramKey(ProgramKind.App, "WindowsTerminal.exe"), true);
            for (var s = 0; s < 600; s += 10)
            {
                recording.InsertCapture(Nine.AddDays(-1).AddSeconds(s), CaptureKind.Active, terminal, "Group label presets by printer type", null);
                recording.InsertCapture(Nine.AddSeconds(s), CaptureKind.Active, terminal, "Label presets: thermal printers", null);
            }
            Projects.SetSpan(Nine.AddDays(-1), Nine.AddDays(-1).AddSeconds(600), Presayo);
        }

        public HistoryStore History { get; }
        public ProjectStore Projects { get; }
        public long Presayo { get; }
        public string Path => ClassifierFile.PathIn(History.Database.DataFolder);
        public string Key => SuggestionEngine.Key(History, SuggestionOptOuts.None, Max);

        public ProjectClassifier Classifier() => new SuggestionEngine().Classifier(History, SuggestionOptOuts.None, Max);

        public void Dispose()
        {
            History.Dispose();
            _folder.Dispose();
        }
    }

    private static void AssertSame(ProjectClassifier expected, ProjectClassifier actual)
    {
        Assert.Equal(expected.Labels, actual.Labels);
        foreach (var words in Probes)
        {
            Assert.Equal(expected.Probabilities(words).Select(BitConverter.DoubleToInt64Bits), actual.Probabilities(words).Select(BitConverter.DoubleToInt64Bits));
            foreach (var label in expected.Labels)
                Assert.Equal(expected.Evidence(Probes, label, 8), actual.Evidence(Probes, label, 8));
        }
    }

    [Fact]
    public void ASavedClassifierReadsBackExactly()
    {
        using var folder = new TempFolder();
        var path = ClassifierFile.PathIn(folder.Path);
        var classifier = ProjectClassifier.Train(Examples);

        ClassifierFile.Write(path, "key", classifier);

        AssertSame(classifier, ClassifierFile.Read(path, "key")!);
        Assert.Null(ClassifierFile.Read(path, "another key"));
        Assert.Null(ClassifierFile.Read(ClassifierFile.PathIn(Path.Combine(folder.Path, "none")), "key"));
        Assert.Equal([ClassifierFile.FileName], Directory.GetFiles(folder.Path).Select(Path.GetFileName)); // no temporary file left
    }

    [Fact]
    public void ANewEngineReadsTheSavedClassifierAndSuggestsTheSame()
    {
        using var day = new Labelled();
        var settings = new WorklapseSettings();
        var first = new SuggestionEngine();
        var suggested = first.Refresh(day.History, Day, settings).Stretches;
        Assert.Single(suggested);
        var trained = first.Classifier(day.History, SuggestionOptOuts.Load(day.History.Database), Max);
        Assert.True(File.Exists(day.Path));

        var read = new SuggestionEngine().Classifier(day.History, SuggestionOptOuts.Load(day.History.Database), Max);

        Assert.NotSame(trained, read);
        AssertSame(trained, read);
        var captures = day.History.LoadDay(Day).Captures;
        Assert.Equal(SuggestionBuilder.ForDay(captures, [], trained, SuggestionLimits.Default, Max, SuggestionOptOuts.None),
            SuggestionBuilder.ForDay(captures, [], read, SuggestionLimits.Default, Max, SuggestionOptOuts.None), new SameSuggestions());
    }

    [Fact]
    public void ASavedClassifierIsUsedOnlyWhileItsKeyHolds()
    {
        using var day = new Labelled();
        ClassifierFile.Write(day.Path, day.Key, Sentinel);
        Assert.Equal([99], day.Classifier().Labels);

        // The labels change: trained again, and saved under the new key.
        day.Projects.SetSpan(Nine.AddDays(-1).AddSeconds(100), Nine.AddDays(-1).AddSeconds(200), null);
        var trained = day.Classifier();
        Assert.Contains(day.Presayo, trained.Labels);
        AssertSame(trained, ClassifierFile.Read(day.Path, day.Key)!);
    }

    [Fact]
    public void AClassifierSavedByAnotherVersionIsTrainedAgain()
    {
        using var day = new Labelled();
        ClassifierFile.Write(day.Path, day.Key, Sentinel, ProjectClassifier.Version + 1);

        Assert.Contains(day.Presayo, day.Classifier().Labels);
        Assert.NotNull(ClassifierFile.Read(day.Path, day.Key));
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("cut short")]
    [InlineData("a byte changed")]
    [InlineData("empty")]
    public void ADamagedFileIsTrainedAgainAndReplaced(string damage)
    {
        using var day = new Labelled();
        ClassifierFile.Write(day.Path, day.Key, Sentinel);
        var bytes = File.ReadAllBytes(day.Path);
        switch (damage)
        {
            case "garbage":
                Random.Shared.NextBytes(bytes);
                break;
            case "cut short":
                bytes = bytes[..^20];
                break;
            case "a byte changed":
                bytes[^20] ^= 0x40;
                break;
            case "empty":
                bytes = [];
                break;
        }
        File.WriteAllBytes(day.Path, bytes);

        Assert.Contains(day.Presayo, day.Classifier().Labels);
        Assert.Contains(day.Presayo, ClassifierFile.Read(day.Path, day.Key)!.Labels);
    }

    [Fact]
    public void TheKeyChangesWithWhatTrainingReads()
    {
        using var day = new Labelled();
        var db = day.History.Database;
        var keys = new List<string> { day.Key };
        void Changed(string key)
        {
            Assert.DoesNotContain(key, keys);
            keys.Add(key);
        }

        Changed(SuggestionEngine.Key(day.History, SuggestionOptOuts.None, Max * 2));
        Changed(SuggestionEngine.Key(day.History, SuggestionOptOuts.None with { UnsuggestedProjects = new HashSet<long> { day.Presayo } }, Max));
        using (var other = new HistoryStore(WorklapseDatabase.Open(db.DataFolder), new TimeOnly(4, 0)))
            Changed(SuggestionEngine.Key(other, SuggestionOptOuts.None, Max));
        // A capture of a labelled day marked for deletion, and one deleted.
        var yesterday = day.History.LoadDay(Day.AddDays(-1)).Captures;
        db.Execute($"UPDATE captures SET pending_delete = 1 WHERE id = {yesterday[5].Id};");
        Changed(day.Key);
        db.Execute($"DELETE FROM captures WHERE id = {yesterday[5].Id};");
        Changed(day.Key);
        // A capture of a labelled day now idle.
        db.Execute($"UPDATE captures SET kind = 1 WHERE id = {yesterday[6].Id};");
        Changed(day.Key);
        // The screen no longer read for the app (its words pruned).
        db.Execute("UPDATE apps SET read_screen = 0;");
        Changed(day.Key);

        // A capture on a day nobody labelled changes nothing training reads.
        db.Execute($"UPDATE captures SET pending_delete = 1 WHERE id = {day.History.LoadDay(Day).Captures[0].Id};");
        Assert.Equal(keys[^1], day.Key);
    }

    [Fact]
    public void TheKeyCountsEveryWordReadOnALabelledDayAndTodaysOnceItsOver()
    {
        using var day = new Labelled();
        var db = day.History.Database;
        var words = new ScreenWordStore(db);
        var yesterday = day.History.LoadDay(Day.AddDays(-1)).Captures;
        var keys = new List<string> { day.Key };
        void Changed()
        {
            Assert.DoesNotContain(day.Key, keys);
            keys.Add(day.Key);
        }

        // One capture of a labelled day read (probe F: 180 of them went unnoticed, the key counting in steps of 1000),
        // then another: training reads both.
        Assert.True(words.Set(yesterday[0].Id, ["zephyr"]));
        Changed();
        Assert.True(words.Set(yesterday[1].Id, ["zephyr", "quokka"]));
        Changed();
        // Words on a day nobody labelled: training doesn't read them.
        Assert.True(words.Set(day.History.LoadDay(Day).Captures[0].Id, ["quokka"]));
        Assert.Equal(keys[^1], day.Key);

        // Today labelled while it's recorded: its words, like its new captures, count once the day is over, or the
        // window would train again at every capture.
        var recording = new RecordingStore(db);
        var now = DateTimeOffset.Now.AddMinutes(-2);
        if (LocalDay.Of(now.LocalDateTime, day.History.DayStart) != day.History.Today)
            return; // just after the day started: nothing to test
        var terminal = recording.GetOrAddApp("WindowsTerminal.exe", null);
        var current = recording.InsertCapture(now, CaptureKind.Active, terminal, "Group label presets by printer type", null);
        day.Projects.SetSpan(now, now.AddSeconds(10), day.Presayo);
        keys.Add(day.Key);
        Assert.True(words.Set(current, ["zephyr"]));
        Assert.Equal(keys[^1], day.Key);
    }

    /// <summary>Suggestions alike, certainty to the last bit.</summary>
    private sealed class SameSuggestions : IEqualityComparer<DaySuggestions>
    {
        public bool Equals(DaySuggestions? x, DaySuggestions? y) =>
            x!.Breaks.SequenceEqual(y!.Breaks) && x.Stretches.Count == y.Stretches.Count
            && x.Stretches.Zip(y.Stretches).All(p => p.First with { Evidence = [] } == p.Second with { Evidence = [] }
                                                     && p.First.Evidence.SequenceEqual(p.Second.Evidence));

        public int GetHashCode(DaySuggestions obj) => 0;
    }
}
