using Worklapse.Core.History;
using Worklapse.Core.Platform;
using Worklapse.Core.Storage;

namespace Worklapse.Tests;

public class StorageTests
{
    [Fact]
    public void OpeningCreatesTheSchemaAndReopeningKeepsData()
    {
        using var folder = new TempFolder();
        long captureId;
        using (var db = WorklapseDatabase.Open(folder.Path))
        {
            var store = new RecordingStore(db);
            var app = store.GetOrAddApp("rider64.exe", @"C:\Program Files\Rider\rider64.exe");
            captureId = store.InsertCapture(DateTimeOffset.Now, CaptureKind.Active, app, "MainWindow.axaml", new PixelRect(1, 2, 3, 4));
        }

        using (var db = WorklapseDatabase.Open(folder.Path))
        {
            using var command = db.Command("SELECT window_title FROM captures WHERE id = $id;");
            command.Parameters.AddWithValue("$id", captureId);
            Assert.Equal("MainWindow.axaml", command.ExecuteScalar());
        }
    }

    [Fact]
    public void ConnectionsOpeningAnOlderDatabaseAtOnceUpgradeItOnce()
    {
        using var folder = new TempFolder();
        for (var round = 0; round < 10; round++)
        {
            using (var db = WorklapseDatabase.Open(folder.Path))
                db.Execute("ALTER TABLE apps ADD COLUMN productive INTEGER NOT NULL DEFAULT 0; ALTER TABLE apps DROP COLUMN on_task; ALTER TABLE sites ADD COLUMN productive INTEGER NOT NULL DEFAULT 0; ALTER TABLE sites DROP COLUMN on_task; DROP INDEX ix_captures_task_mark; ALTER TABLE captures DROP COLUMN task_mark; PRAGMA user_version = 15;");

            // The recorder, Day review and the Overview's background load all open one when the app starts.
            using var start = new Barrier(4);
            var opened = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
            {
                start.SignalAndWait();
                using var db = WorklapseDatabase.Open(folder.Path);
                using var version = db.Command("PRAGMA user_version;");
                return Convert.ToInt32(version.ExecuteScalar());
            })).ToArray();
            Assert.All(opened.Select(t => t.GetAwaiter().GetResult()), v => Assert.Equal(17, v));
        }
    }

    [Fact]
    public void UpgradingToThreeStateClassificationKeepsOnTaskAndLeavesTheRestUnclassified()
    {
        using var folder = new TempFolder();
        using (var db = WorklapseDatabase.Open(folder.Path))
        {
            // Schema 16: on-task or not, off-task by default.
            db.Execute("""
                ALTER TABLE apps ADD COLUMN productive INTEGER NOT NULL DEFAULT 0; ALTER TABLE apps DROP COLUMN on_task; ALTER TABLE sites ADD COLUMN productive INTEGER NOT NULL DEFAULT 0; ALTER TABLE sites DROP COLUMN on_task;
                PRAGMA user_version = 16;
                INSERT INTO apps (exe_name, productive) VALUES ('rider64.exe', 1), ('firefox.exe', 0);
                INSERT INTO sites (domain, productive) VALUES ('github.com', 1), ('youtube.com', 0);
                """);
        }

        using (var db = WorklapseDatabase.Open(folder.Path))
        {
            using (var version = db.Command("PRAGMA user_version;"))
                Assert.Equal(17L, version.ExecuteScalar());
            var programs = new HistoryStore(db).GetPrograms(TimeSpan.FromSeconds(10)).ToDictionary(p => p.Program.Name, p => p.OnTask);
            Assert.Equal(new Dictionary<string, bool?>
            {
                ["rider64.exe"] = true,
                ["firefox.exe"] = null,
                ["github.com"] = true,
                ["youtube.com"] = null,
            }, programs);
        }
    }

    [Fact]
    public void AppsAreDeduplicatedIncludingThoseWithoutAPath()
    {
        using var folder = new TempFolder();
        using var db = WorklapseDatabase.Open(folder.Path);
        var a = new RecordingStore(db).GetOrAddApp("pid 4", null);
        // A fresh store has no cache, so this goes to the database.
        var b = new RecordingStore(db).GetOrAddApp("pid 4", null);
        Assert.Equal(a, b);
    }

    [Fact]
    public void MonitorsAreDeduplicatedByGeometry()
    {
        using var folder = new TempFolder();
        using var db = WorklapseDatabase.Open(folder.Path);
        var monitor = new MonitorInfo(@"\\.\DISPLAY1", new PixelRect(0, 0, 3440, 1440), true);
        var a = new RecordingStore(db).GetOrAddMonitor(monitor);
        var b = new RecordingStore(db).GetOrAddMonitor(monitor);
        var c = new RecordingStore(db).GetOrAddMonitor(monitor with { Bounds = new PixelRect(0, 0, 2560, 1440) });
        Assert.Equal(a, b);
        Assert.NotEqual(a, c);
    }
}
