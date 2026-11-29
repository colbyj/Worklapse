using Worklapse.Core.History;
using Worklapse.Core.Projects;
using Worklapse.Core.Settings;
using Worklapse.Core.Storage;
using Worklapse.Core.Suggestions;

namespace Worklapse.Tests;

/// <summary>
/// Words read off screens, and window titles, are copied out of their captures by suggestions: into their evidence and
/// into the saved classifier. When the words or captures are deleted for good, the copies go too (the review's probe F).
/// </summary>
public class DeletedWordsTests
{
    private static readonly DateTimeOffset Nine = new(2026, 6, 17, 9, 0, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 6, 17, 9, 0, 0)));
    private static readonly DateOnly Day = DateOnly.FromDateTime(Nine.LocalDateTime);
    private static readonly ProgramKey Terminal = new(ProgramKind.App, "WindowsTerminal.exe");

    /// <summary>
    /// Yesterday from 9:00, ten minutes of "claude" in the terminal set to Presayo by hand, then ten set to Frankensystem;
    /// today ten minutes of it, not set. "zephyr" is on the screen of every Presayo capture and of today's, "quokka" on
    /// Frankensystem's.
    /// </summary>
    private sealed class ProbeF : IDisposable
    {
        private readonly TempFolder _folder = new();

        public ProbeF()
        {
            History = new HistoryStore(WorklapseDatabase.Open(_folder.Path));
            var projects = new ProjectStore(History.Database);
            Presayo = projects.AddProject("Presayo", null);
            var frankensystem = projects.AddProject("Frankensystem", null);
            var recording = new RecordingStore(History.Database);
            var terminal = recording.GetOrAddApp("WindowsTerminal.exe", null);
            History.SetOnTask(Terminal, true);
            var words = new ScreenWordStore(History.Database);
            var yesterday = Nine.AddDays(-1);
            for (var s = 0; s < 1200; s += 10)
                Assert.True(words.Set(recording.InsertCapture(yesterday.AddSeconds(s), CaptureKind.Active, terminal, "claude", null),
                    [s < 600 ? "zephyr" : "quokka"]));
            for (var s = 0; s < 600; s += 10)
                Assert.True(words.Set(recording.InsertCapture(Nine.AddSeconds(s), CaptureKind.Active, terminal, "claude", null), ["zephyr"]));
            projects.SetSpan(yesterday, yesterday.AddSeconds(600), Presayo);
            projects.SetSpan(yesterday.AddSeconds(600), yesterday.AddSeconds(1200), frankensystem);
        }

        public HistoryStore History { get; }
        public long Presayo { get; }
        public WorklapseSettings Settings { get; } = new();
        public SuggestionEngine Engine { get; } = new();
        public string ClassifierPath => ClassifierFile.PathIn(History.Database.DataFolder);
        public SuggestionStore Store => new(History.Database);

        /// <summary>Today's one stretch, accepted, as the developer would.</summary>
        public StoredSuggestion Accepted()
        {
            var suggestion = Assert.Single(Engine.Refresh(History, Day, Settings).Stretches);
            Assert.Equal(Presayo, suggestion.ProjectId);
            Assert.Contains("screen:zephyr", suggestion.Evidence);
            var (start, end) = History.DayRange(Day);
            Store.Accept(suggestion, History.LoadDay(Day).Captures, new ProjectStore(History.Database).GetSpans(start, end), Settings.MaxCaptureLength);
            return Stored(suggestion.Id);
        }

        public StoredSuggestion Stored(long id)
        {
            var (start, end) = History.DayRange(Day);
            return Assert.Single(Store.Get(start, end).Stretches, s => s.Id == id);
        }

        public void Dispose()
        {
            History.Dispose();
            _folder.Dispose();
        }
    }

    [Fact]
    public void ReadingTurnedOffTakesTheWordsOutOfEvidenceAndDeletesTheSavedClassifier()
    {
        using var probe = new ProbeF();
        var accepted = probe.Accepted();
        Assert.Equal(SuggestionState.Accepted, accepted.State);
        Assert.True(File.Exists(probe.ClassifierPath));

        probe.History.SetReadScreen(Terminal, false);

        Assert.Empty(new ScreenWordStore(probe.History.Database).Get(Nine.AddDays(-2), Nine.AddDays(1)));
        var after = probe.Stored(accepted.Id);
        Assert.Equal(SuggestionState.Accepted, after.State);
        Assert.Empty(after.Evidence); // "claude" is in both projects' titles: zephyr was its only evidence
        Assert.False(File.Exists(probe.ClassifierPath));

        // After a restart and a refresh: still gone.
        var restarted = new SuggestionEngine();
        Assert.DoesNotContain(restarted.Refresh(probe.History, Day, probe.Settings).Stretches.SelectMany(s => s.Evidence),
            w => w.StartsWith(CaptureWords.ScreenPrefix, StringComparison.Ordinal));
    }

    [Fact]
    public void CapturesDeletedTakeWhatCameFromThemOutOfEvidenceAndTheDecisionStays()
    {
        using var probe = new ProbeF();
        var accepted = probe.Accepted();
        // A word kept from another capture in its time stays; one only the deleted captures had goes.
        var (start, end) = probe.History.DayRange(Day);
        probe.History.SetPendingDelete(Nine, Nine.AddSeconds(300), pending: true);
        Assert.Equal(30, probe.History.DeleteMarked(Day).Captures);
        Assert.Equal(["screen:zephyr"], probe.Stored(accepted.Id).Evidence);
        Assert.False(File.Exists(probe.ClassifierPath));

        probe.Engine.Refresh(probe.History, Day, probe.Settings); // saves a classifier again
        Assert.True(File.Exists(probe.ClassifierPath));
        probe.History.SetPendingDelete(start, end, pending: true);
        Assert.Equal(30, probe.History.DeleteMarked(Day).Captures);

        var after = probe.Stored(accepted.Id);
        Assert.Equal((SuggestionState.Accepted, accepted.Start, accepted.End), (after.State, after.Start, after.End));
        Assert.Empty(after.Evidence);
        Assert.False(File.Exists(probe.ClassifierPath));
    }

    [Fact]
    public async Task WordsDeletedWhileADayIsWorkedOutArentStored()
    {
        using var probe = new ProbeF();
        var worked = await probe.Engine.WorkOutAsync(probe.History.Database.DataFolder, probe.History.DayStart, Day, probe.Settings, () => true);
        Assert.Contains("screen:zephyr", Assert.Single(worked!.Suggestions.Stretches).Evidence);

        probe.History.SetReadScreen(Terminal, false); // after it read them, before it's stored
        probe.Engine.Store(probe.History, worked);

        var (start, end) = probe.History.DayRange(Day);
        Assert.Empty(Assert.Single(probe.Store.Get(start, end).Stretches).Evidence);
    }

    [Fact]
    public async Task AClassifierIsntSavedOverWordsDeletedWhileItWasTrained()
    {
        using var probe = new ProbeF();
        var optOuts = SuggestionOptOuts.None;
        var max = probe.Settings.MaxCaptureLength;
        using var other = new HistoryStore(WorklapseDatabase.Open(probe.History.Database.DataFolder));
        var key = SuggestionEngine.Key(other, optOuts, max);
        var classifier = probe.Engine.Classifier(other, optOuts, max);
        File.Delete(probe.ClassifierPath);

        // Another connection is deleting the words training read; until it commits, saving waits for the write lock.
        bool saved;
        using (var transaction = probe.History.Database.BeginTransaction())
        {
            probe.History.SetReadScreen(Terminal, false);
            var saving = Task.Run(() => SuggestionEngine.Save(other, key, optOuts, max, classifier), TestContext.Current.CancellationToken);
            await Task.Delay(300, TestContext.Current.CancellationToken);
            Assert.False(saving.IsCompleted);
            transaction.Commit();
            saved = await saving;
        }

        Assert.False(saved);
        Assert.False(File.Exists(probe.ClassifierPath));
        Assert.True(SuggestionEngine.Save(other, SuggestionEngine.Key(other, optOuts, max), optOuts, max, classifier));
    }

    [Fact]
    public void UndoNeverPutsEvidenceBack()
    {
        using var folder = new TempFolder();
        using var db = WorklapseDatabase.Open(folder.Path);
        var project = new ProjectStore(db).AddProject("Presayo", null);
        db.Execute($"""
            INSERT INTO suggestions (id, start_ms, end_ms, project_id, confidence, evidence, state) VALUES
                (1, 0, 1000, {project}, 0.9, 'screen:zephyr title:claude', 0),
                (2, 1000, 2000, {project}, 0.9, 'screen:quokka', 2);
            """);
        var undo = new UndoHistory(db, ["suggestions"], ["suggestions.evidence"]);

        undo.Record("Accept", () => db.Execute("UPDATE suggestions SET state = 1, evidence = 'title:claude' WHERE id = 1;"));
        undo.Record("Delete", () => db.Execute("DELETE FROM suggestions WHERE id = 2;"));
        using (var log = db.Command("SELECT count(*) FROM temp.undo_log WHERE sql LIKE '%zephyr%' OR sql LIKE '%quokka%';"))
            Assert.Equal(0L, log.ExecuteScalar());
        Assert.True(undo.Undo());
        Assert.True(undo.Undo());

        using var rows = db.Command("SELECT id || ':' || state || ':' || evidence FROM suggestions ORDER BY id;");
        using var reader = rows.ExecuteReader();
        var found = new List<string>();
        while (reader.Read())
            found.Add(reader.GetString(0));
        Assert.Equal(["1:0:title:claude", "2:2:"], found);
    }
}
