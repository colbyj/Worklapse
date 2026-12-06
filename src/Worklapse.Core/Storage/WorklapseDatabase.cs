using System.Data;
using System.Globalization;
using Dapper;
using Microsoft.Data.Sqlite;

namespace Worklapse.Core.Storage;

/// <summary>
/// Opens the activity database in a data folder and keeps its schema current. Each instance wraps one
/// connection and must only be used from one thread at a time; the recorder and the UI open their own.
/// </summary>
public sealed class WorklapseDatabase : IDisposable
{
    public const string FileName = "worklapse.db";
    private const int SchemaVersion = 17;

    private WorklapseDatabase(string dataFolder, SqliteConnection connection)
    {
        DataFolder = dataFolder;
        Connection = connection;
    }

    public string DataFolder { get; }
    public SqliteConnection Connection { get; }

    public static WorklapseDatabase Open(string dataFolder)
    {
        Directory.CreateDirectory(dataFolder);
        var connection = new OpenTransactionConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(dataFolder, FileName),
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString());
        connection.Open();

        var db = new WorklapseDatabase(dataFolder, connection);
        // secure_delete: what is deleted (window titles, app names of deleted captures) is overwritten with
        // zeros instead of lingering in free space, where anyone opening the file could still read it.
        db.Execute("PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000; PRAGMA secure_delete=ON;");
        db.Migrate();
        return db;
    }

    public SqliteCommand Command(string sql)
    {
        var command = Connection.CreateCommand();
        command.CommandText = sql;
        return command;
    }

    public int Execute(string sql)
    {
        using var command = Command(sql);
        return command.ExecuteNonQuery();
    }

    public SqliteTransaction BeginTransaction() => Connection.BeginTransaction();

    /// <summary>Whether a transaction is open on the connection (<see cref="BeginTransaction"/>).</summary>
    public bool InTransaction => (Connection as OpenTransactionConnection)?.OpenTransaction is not null;

    public void Dispose() => Connection.Dispose();

    /// <summary>
    /// A connection whose commands run in its open transaction unless given another, as Dapper's do: Dapper leaves a
    /// new command the transaction its connection gave it, but Dapper.AOT's generated code sets the command's
    /// transaction to the one passed to the call (none, here), and SQLite then refuses to run a command outside the
    /// open transaction.
    /// </summary>
    private sealed class OpenTransactionConnection(string connectionString) : SqliteConnection(connectionString)
    {
        public override SqliteCommand CreateCommand() =>
            new OpenTransactionCommand { Connection = this, CommandTimeout = DefaultTimeout, Transaction = Transaction };

        public SqliteTransaction? OpenTransaction => Transaction;
    }

    private sealed class OpenTransactionCommand : SqliteCommand
    {
        public override SqliteTransaction? Transaction
        {
            get => base.Transaction;
            set => base.Transaction = value ?? (Connection as OpenTransactionConnection)?.OpenTransaction;
        }
    }

    /// <summary>
    /// Brings the schema up to date. The recorder and the UI open their own connections, often at the same moment, so the
    /// steps run under the write lock and the version is read again once it is held: the connections that lose the race
    /// wait (busy_timeout), then find the schema current.
    /// </summary>
    private void Migrate()
    {
        if (ReadVersion() == SchemaVersion)
            return;
        using var transaction = Connection.BeginTransaction(deferred: false);
        var version = ReadVersion();
        if (version > SchemaVersion)
            throw new DatabaseVersionException(
                $"The database in '{DataFolder}' was created by a newer version of Worklapse (schema {version}).");
        MigrateFrom(version);
        transaction.Commit();
    }

    private int ReadVersion()
    {
        using var command = Command("PRAGMA user_version;");
        return Convert.ToInt32(command.ExecuteScalar());
    }

    /// <summary>The steps from <paramref name="version"/> to <see cref="SchemaVersion"/>, inside the caller's transaction.</summary>
    private void MigrateFrom(int version)
    {

        if (version < 1)
        {
            Execute("""
                CREATE TABLE apps (
                    id        INTEGER PRIMARY KEY,
                    exe_name  TEXT NOT NULL COLLATE NOCASE,
                    exe_path  TEXT COLLATE NOCASE,
                    UNIQUE (exe_name, exe_path)
                );

                CREATE TABLE monitors (
                    id          INTEGER PRIMARY KEY,
                    device_name TEXT NOT NULL,
                    x           INTEGER NOT NULL,
                    y           INTEGER NOT NULL,
                    width       INTEGER NOT NULL,
                    height      INTEGER NOT NULL,
                    is_primary  INTEGER NOT NULL,
                    UNIQUE (device_name, x, y, width, height, is_primary)
                );

                -- One row per capture tick. Idle ticks have no frames; time with no rows was not recorded.
                CREATE TABLE captures (
                    id              INTEGER PRIMARY KEY,
                    ts_ms           INTEGER NOT NULL,          -- UTC, milliseconds since the Unix epoch
                    utc_offset_min  INTEGER NOT NULL,          -- local offset at capture time
                    kind            INTEGER NOT NULL,          -- 0 = active, 1 = idle
                    app_id          INTEGER REFERENCES apps (id),
                    window_title    TEXT,
                    window_x        INTEGER,
                    window_y        INTEGER,
                    window_width    INTEGER,
                    window_height   INTEGER,
                    pending_delete  INTEGER NOT NULL DEFAULT 0
                );
                CREATE INDEX ix_captures_ts ON captures (ts_ms);

                -- One AV1 stream per file; each segment starts with a key frame.
                CREATE TABLE segments (
                    id          INTEGER PRIMARY KEY,
                    monitor_id  INTEGER NOT NULL REFERENCES monitors (id),
                    path        TEXT NOT NULL,                 -- relative to the data folder
                    width       INTEGER NOT NULL,
                    height      INTEGER NOT NULL,
                    quality     INTEGER NOT NULL,
                    created_ms  INTEGER NOT NULL
                );

                -- Where each encoded frame sits inside its segment file.
                CREATE TABLE segment_frames (
                    segment_id   INTEGER NOT NULL REFERENCES segments (id),
                    frame_index  INTEGER NOT NULL,
                    file_offset  INTEGER NOT NULL,             -- start of the frame's payload
                    length       INTEGER NOT NULL,
                    is_key       INTEGER NOT NULL,
                    PRIMARY KEY (segment_id, frame_index)
                ) WITHOUT ROWID;

                -- Which encoded frame shows each monitor at each capture. Captures where a monitor did not
                -- change point at the earlier frame instead of storing a new one.
                CREATE TABLE frames (
                    capture_id   INTEGER NOT NULL REFERENCES captures (id) ON DELETE CASCADE,
                    monitor_id   INTEGER NOT NULL REFERENCES monitors (id),
                    segment_id   INTEGER NOT NULL,
                    frame_index  INTEGER NOT NULL,
                    PRIMARY KEY (capture_id, monitor_id),
                    FOREIGN KEY (segment_id, frame_index) REFERENCES segment_frames (segment_id, frame_index)
                ) WITHOUT ROWID;
                """);
            Execute("PRAGMA user_version = 1;");
        }

        if (version < 2)
        {
            // Segments are first written to a staging file and encoded to AV1 when complete. While staged,
            // segment_frames point into the staging file (path + ".staging").
            Execute("""
                ALTER TABLE segments ADD COLUMN state INTEGER NOT NULL DEFAULT 1;   -- 0 = staged, 1 = encoded
                CREATE INDEX ix_segments_state ON segments (state) WHERE state = 0;
                """);
            Execute("PRAGMA user_version = 2;");
        }

        if (version < 3)
        {
            Execute("ALTER TABLE apps ADD COLUMN productive INTEGER NOT NULL DEFAULT 0;");
            Execute("PRAGMA user_version = 3;");
        }

        if (version < 4)
        {
            // Removing deleted captures' video from disk. Segment frames can be dropped once no capture refers
            // to them; the batch encoder then removes or rebuilds their segment.
            Execute("""
                -- Finds who still refers to a segment frame (also what the foreign key check on deleting one uses).
                CREATE INDEX ix_frames_segment ON frames (segment_id, frame_index);

                -- Finds the apps left without captures after a delete.
                CREATE INDEX ix_captures_app ON captures (app_id);

                -- Segments that may hold frames nothing refers to any more. generation goes up each time a
                -- segment is queued again, so a check that started before a newer delete doesn't clear it.
                CREATE TABLE reclaim_queue (
                    segment_id  INTEGER PRIMARY KEY REFERENCES segments (id) ON DELETE CASCADE,
                    generation  INTEGER NOT NULL DEFAULT 0
                );

                -- Segments whose files are to be deleted: one no longer in segments, or one being written that
                -- isn't yet. Recorded in the same transaction that lets go of the files (or before writing them),
                -- so a crash in between leaves a note of what to clean up rather than an orphan. The path is the
                -- segment's (relative, ".ivf"); its ".staging" and ".tmp" files go too.
                CREATE TABLE dead_segment_files (
                    path  TEXT PRIMARY KEY
                );

                -- Deletes made before this version left their frames behind.
                INSERT INTO reclaim_queue (segment_id)
                SELECT DISTINCT sf.segment_id FROM segment_frames sf
                WHERE NOT EXISTS (SELECT 1 FROM frames f WHERE f.segment_id = sf.segment_id AND f.frame_index = sf.frame_index);
                """);
            Execute("PRAGMA user_version = 4;");
        }

        if (version < 5)
        {
            // Websites, from the browser's address bar at capture time (domain only). A capture with a site is
            // on-task if the site is; otherwise it follows its app. Older captures have no site.
            Execute("""
                CREATE TABLE sites (
                    id          INTEGER PRIMARY KEY,
                    domain      TEXT NOT NULL UNIQUE COLLATE NOCASE,
                    productive  INTEGER NOT NULL DEFAULT 0
                );
                ALTER TABLE captures ADD COLUMN site_id INTEGER REFERENCES sites (id);
                CREATE INDEX ix_captures_site ON captures (site_id) WHERE site_id IS NOT NULL;
                """);
            Execute("PRAGMA user_version = 5;");
        }

        if (version < 6)
        {
            // Which monitors were attached at each capture, captured or not, so Day review shows the arrangement
            // as it was. Plugging monitors in or out adds monitors rows, and without this every monitor of the day
            // was drawn at once, on top of each other. Older captures have none (Day review works it out).
            Execute("""
                CREATE TABLE layouts (
                    id        INTEGER PRIMARY KEY,
                    monitors  TEXT NOT NULL UNIQUE      -- monitor ids, ascending, comma-separated
                );
                ALTER TABLE captures ADD COLUMN layout_id INTEGER REFERENCES layouts (id);
                """);
            Execute("PRAGMA user_version = 6;");
        }

        if (version < 7)
        {
            // Recording as images (JPEG or WebP) instead of video: each image is a segment with one frame, in its own
            // file. Staged means the recorder may still show it again for a monitor that hasn't changed.
            Execute("""
                ALTER TABLE segments ADD COLUMN format INTEGER NOT NULL DEFAULT 0;   -- 0 = AV1 video, 1 = JPEG, 2 = WebP

                -- Finds a segment by its file. Images make a segment per changed capture, too many to search through.
                CREATE INDEX ix_segments_path ON segments (path);
                """);
            Execute("PRAGMA user_version = 7;");
        }

        if (version < 8)
        {
            // Apps (by exe name) and sites nothing is recorded for while they have the focus: no capture at all,
            // so that time shows as not recorded.
            Execute("""
                ALTER TABLE apps ADD COLUMN excluded INTEGER NOT NULL DEFAULT 0;
                ALTER TABLE sites ADD COLUMN excluded INTEGER NOT NULL DEFAULT 0;
                """);
            Execute("PRAGMA user_version = 8;");
        }

        if (version < 9)
        {
            // Projects. An app or site linked to a project marks its active time with it; ranges set by hand override
            // the links (a NULL project there means "no project"). Notes belonged to a project and a moment, shown
            // on the block of that project around it (until schema 10). The timesheet holds the time to bill per project per day.
            Execute("""
                CREATE TABLE categories (
                    id     INTEGER PRIMARY KEY,
                    name   TEXT NOT NULL,
                    color  INTEGER NOT NULL                         -- 0xRRGGBB
                );

                CREATE TABLE projects (
                    id           INTEGER PRIMARY KEY,
                    name         TEXT NOT NULL,
                    category_id  INTEGER REFERENCES categories (id) ON DELETE SET NULL,
                    color        INTEGER,                           -- 0xRRGGBB; NULL = the category's
                    archived     INTEGER NOT NULL DEFAULT 0
                );

                ALTER TABLE apps ADD COLUMN project_id INTEGER REFERENCES projects (id) ON DELETE SET NULL;
                ALTER TABLE sites ADD COLUMN project_id INTEGER REFERENCES projects (id) ON DELETE SET NULL;

                -- Never overlap; adjacent ranges with the same project are merged.
                CREATE TABLE project_spans (
                    id          INTEGER PRIMARY KEY,
                    start_ms    INTEGER NOT NULL,                   -- UTC, like captures.ts_ms
                    end_ms      INTEGER NOT NULL,
                    project_id  INTEGER REFERENCES projects (id) ON DELETE CASCADE
                );
                CREATE INDEX ix_project_spans_start ON project_spans (start_ms);

                CREATE TABLE notes (
                    id          INTEGER PRIMARY KEY,
                    project_id  INTEGER NOT NULL REFERENCES projects (id) ON DELETE CASCADE,
                    ts_ms       INTEGER NOT NULL,
                    text        TEXT NOT NULL
                );
                CREATE INDEX ix_notes_ts ON notes (ts_ms);

                CREATE TABLE day_notes (
                    day   TEXT PRIMARY KEY,                         -- local date, yyyy-MM-dd
                    text  TEXT NOT NULL
                );

                CREATE TABLE timesheet (
                    day         TEXT NOT NULL,                      -- local date, yyyy-MM-dd
                    project_id  INTEGER NOT NULL REFERENCES projects (id) ON DELETE CASCADE,
                    logged_min  INTEGER NOT NULL,
                    PRIMARY KEY (day, project_id)
                ) WITHOUT ROWID;
                """);
            Execute("PRAGMA user_version = 9;");
        }

        if (version < 10)
        {
            // Notes are per project per day, not per block (2026-10-19); none had been written yet to carry over.
            Execute("""
                DROP TABLE notes;

                CREATE TABLE project_notes (
                    day         TEXT NOT NULL,                      -- local date, yyyy-MM-dd
                    project_id  INTEGER NOT NULL REFERENCES projects (id) ON DELETE CASCADE,
                    text        TEXT NOT NULL,
                    PRIMARY KEY (day, project_id)
                ) WITHOUT ROWID;
                """);
            Execute("PRAGMA user_version = 10;");
        }

        if (version < 11)
        {
            // Window title rules: a capture whose window title contains a project's text (in one app, or any) is marked
            // with the project, before its site's and app's links. Looked up when history is read, like the links.
            Execute("""
                CREATE TABLE title_rules (
                    id          INTEGER PRIMARY KEY,
                    project_id  INTEGER NOT NULL REFERENCES projects (id) ON DELETE CASCADE,
                    text        TEXT NOT NULL,
                    app         TEXT,                               -- exe name; NULL = any app
                    position    INTEGER NOT NULL                    -- order in the project's list
                );
                """);
            Execute("PRAGMA user_version = 11;");
        }

        if (version < 12)
        {
            // Captures imported from TimeSnapper, by its ACTIVITY.ID, so importing again adds only what is new. A row
            // stays when its capture is deleted (capture_id NULL), so what was deleted doesn't come back. Captures
            // without a row here are Worklapse's own.
            Execute("""
                CREATE TABLE timesnapper_imports (
                    activity_id  INTEGER PRIMARY KEY,
                    capture_id   INTEGER UNIQUE REFERENCES captures (id) ON DELETE SET NULL
                );
                """);
            Execute("PRAGMA user_version = 12;");
        }

        if (version < 13)
        {
            // Suggested projects (docs/SUGGESTIONS.md): the words read off each capture's active window, what apps, sites
            // and projects opt out of, and the suggested blocks with the developer's decisions on them.
            Execute("""
                -- Words read off a capture's active window (lower case, each once, space-separated), for suggestions only.
                -- Never the text as read. Goes with its capture, and when reading is turned off for its app, site or project.
                CREATE TABLE screen_words (
                    capture_id  INTEGER PRIMARY KEY REFERENCES captures (id) ON DELETE CASCADE,
                    words       TEXT NOT NULL
                );

                ALTER TABLE apps     ADD COLUMN read_screen INTEGER NOT NULL DEFAULT 1;   -- read the text in its windows
                ALTER TABLE apps     ADD COLUMN learn       INTEGER NOT NULL DEFAULT 1;   -- its windows teach and sway suggestions
                ALTER TABLE sites    ADD COLUMN read_screen INTEGER NOT NULL DEFAULT 1;
                ALTER TABLE sites    ADD COLUMN learn       INTEGER NOT NULL DEFAULT 1;
                ALTER TABLE projects ADD COLUMN suggest     INTEGER NOT NULL DEFAULT 1;   -- suggested, and its time teaches
                ALTER TABLE projects ADD COLUMN read_screen INTEGER NOT NULL DEFAULT 1;   -- the screen is read during its time

                -- A suggested block and what became of it. Open ones are worked out again; decided ones are kept, so a
                -- rejected block isn't suggested again and an accepted one isn't offered twice.
                CREATE TABLE suggestions (
                    id          INTEGER PRIMARY KEY,
                    start_ms    INTEGER NOT NULL,                   -- UTC, like captures.ts_ms
                    end_ms      INTEGER NOT NULL,
                    project_id  INTEGER NOT NULL REFERENCES projects (id) ON DELETE CASCADE,
                    confidence  REAL NOT NULL,
                    evidence    TEXT NOT NULL,                      -- the words that pointed to the project, space-separated
                    state       INTEGER NOT NULL                    -- 0 = open, 1 = accepted, 2 = rejected, 3 = open with its project chosen
                );
                CREATE INDEX ix_suggestions_start ON suggestions (start_ms);

                -- Breaks and switches inside a suggestion, and the developer's decision on each.
                CREATE TABLE suggestion_parts (
                    suggestion_id  INTEGER NOT NULL REFERENCES suggestions (id) ON DELETE CASCADE,
                    start_ms       INTEGER NOT NULL,
                    end_ms         INTEGER NOT NULL,
                    kind           INTEGER NOT NULL,                -- 0 = break, 1 = switch
                    project_id     INTEGER REFERENCES projects (id) ON DELETE SET NULL,   -- a switch's project
                    decided        INTEGER NOT NULL DEFAULT 0,      -- break: counted toward the block; switch: kept in it
                    PRIMARY KEY (suggestion_id, start_ms)
                ) WITHOUT ROWID;
                """);
            Execute("PRAGMA user_version = 13;");
        }

        if (version < 14)
        {
            // When a project runs: suggestions don't offer it outside those days.
            Execute("""
                ALTER TABLE projects ADD COLUMN starts_on TEXT;   -- its first day (yyyy-MM-dd); NULL = no limit
                ALTER TABLE projects ADD COLUMN ends_on   TEXT;   -- its last day
                """);
            Execute("PRAGMA user_version = 14;");
        }

        if (version < 15)
        {
            // Suggestions become stretches of one project's time, and the breaks between project time are offered on their
            // own. Open blocks are worked out again as stretches; decided ones stay, so a rejected one isn't offered again.
            Execute("""
                DELETE FROM suggestions WHERE state IN (0, 3);
                DROP TABLE suggestion_parts;
                ALTER TABLE suggestions ADD COLUMN least_sure_ms INTEGER;   -- the capture the classifier was least sure of

                -- Time away between project time, and whether it was counted toward a project.
                CREATE TABLE suggestion_breaks (
                    id              INTEGER PRIMARY KEY,
                    start_ms        INTEGER NOT NULL,               -- UTC, like captures.ts_ms
                    end_ms          INTEGER NOT NULL,
                    before_project  INTEGER NOT NULL REFERENCES projects (id) ON DELETE CASCADE,   -- the project time on each side
                    after_project   INTEGER NOT NULL REFERENCES projects (id) ON DELETE CASCADE,
                    counted_to      INTEGER REFERENCES projects (id) ON DELETE CASCADE,
                    state           INTEGER NOT NULL                -- 0 = open, 1 = counted (toward counted_to), 2 = left out
                );
                CREATE INDEX ix_suggestion_breaks_start ON suggestion_breaks (start_ms);
                """);
            Execute("PRAGMA user_version = 15;");
        }

        if (version < 16)
        {
            // On-task or off-task set by hand on stretches of time, over what the app or site says.
            Execute("""
                ALTER TABLE captures ADD COLUMN task_mark INTEGER;   -- 1 = on-task, 0 = off-task, NULL = as its app or site
                CREATE INDEX ix_captures_task_mark ON captures (task_mark) WHERE task_mark IS NOT NULL;
                """);
            Execute("PRAGMA user_version = 16;");
        }

        if (version < 17)
        {
            // Apps and sites become on-task, off-task or neither: until marked they are unclassified rather than off-task,
            // so only time marked off-task counts as such. Off-task was the default, so it becomes unclassified.
            Execute("""
                ALTER TABLE apps ADD COLUMN on_task INTEGER;    -- 1 = on-task, 0 = off-task, NULL = unclassified
                ALTER TABLE sites ADD COLUMN on_task INTEGER;
                UPDATE apps SET on_task = 1 WHERE productive = 1;
                UPDATE sites SET on_task = 1 WHERE productive = 1;
                ALTER TABLE apps DROP COLUMN productive;
                ALTER TABLE sites DROP COLUMN productive;
                """);
            Execute("PRAGMA user_version = 17;");
        }
    }
}

/// <summary>A local date as the database keeps it: yyyy-MM-dd text, which sorts and compares in day order.</summary>
internal sealed class DayHandler : SqlMapper.TypeHandler<DateOnly>
{
    public override DateOnly Parse(object value) => ParseText((string)value);

    public static DateOnly ParseText(string text) => DateOnly.ParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    public override void SetValue(IDbDataParameter parameter, DateOnly value)
    {
        parameter.DbType = DbType.String;
        parameter.Value = value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }
}

/// <summary>The database was made by a newer Worklapse, whose schema this one can't read.</summary>
public sealed class DatabaseVersionException(string message) : InvalidOperationException(message);
