using System.Collections.Concurrent;
using Dapper;
using Worklapse.Core.Diagnostics;
using Worklapse.Core.Storage;

namespace Worklapse.Video;

/// <summary>
/// Encodes finished staged segments to AV1 on a low-priority background thread, one at a time, so only
/// one encoder's memory is in use and only while it works. Staged segments left over from an earlier run
/// (a crash, or quitting before encoding finished) are queued when it starts. An image needs no encoding: it is
/// marked finished (or deleted, if its capture was deleted while the recorder could still show it).
/// <para>
/// Given an <see cref="EncoderCommand"/>, libaom runs in a separate process (<see cref="EncoderProcess"/>), started for
/// each burst of work and ended when the queue drains, so its memory goes back to the OS and a crash in it is reported
/// as a failed encode. The database stays here; the process only turns one file into another. Without one, as in most
/// tests, the same work runs on the thread.
/// </para>
/// <para>
/// The same thread removes deleted captures' frames from disk (see <see cref="SpaceReclaimer"/>), one segment
/// per job between encodes: on <see cref="RequestReclaim"/>, and when it starts, for deletes made before a
/// crash or quit.
/// </para>
/// </summary>
public sealed class BatchEncoder : IDisposable
{
    /// <summary>
    /// Threads per encoder. Few, so a batch doesn't compete much with what the user is doing. Fewer doesn't use less
    /// memory: one thread took ~7% more and twice as long (PROJECT.md, Benchmarks).
    /// </summary>
    internal const int EncoderThreads = 2;

    /// <summary>How soon to try again when a file to delete was open in another program.</summary>
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(1);

    private readonly Action<string>? _rebuildStepHook;
    private readonly EncoderCommand? _encoderCommand;
    private EncoderProcess? _process; // encoder thread only; running during a burst of work
    private readonly BlockingCollection<Job> _queue = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Thread _thread;
    private readonly Timer _retry;
    private readonly Lock _gate = new();
    private readonly HashSet<long> _reclaimFailed = []; // encoder thread only
    private string? _firstFailure;                      // encoder thread only
    private string? _deletedContentLeft;
    private string? _encodingProblem;
    private bool _reclaimQueued; // under _gate
    private bool _closed;        // under _gate

    // Jobs queued or running: counted from before a job is queued until after it has finished, so there is no
    // moment between the queue and the thread where the encoder looks idle with work still to do.
    private int _jobs;

    /// <param name="encoderProcess">How to start the process libaom runs in; null runs it on the encoder thread.</param>
    public BatchEncoder(string dataFolder, EncoderCommand? encoderProcess = null)
        : this(dataFolder, rebuildStepHook: null, encoderProcess)
    {
    }

    /// <param name="rebuildStepHook">Called after each step of a rebuild that a crash could follow; lets tests stop there.</param>
    internal BatchEncoder(string dataFolder, Action<string>? rebuildStepHook, EncoderCommand? encoderProcess = null)
    {
        _rebuildStepHook = rebuildStepHook;
        _encoderCommand = encoderProcess;
        _retry = new Timer(_ => RequestReclaim());
        // Opened here and handed to the thread, so a database that can't be opened fails the constructor (the recorder
        // reports that and tries again) instead of the thread, where an exception would end the process.
        var db = WorklapseDatabase.Open(dataFolder);
        try
        {
            foreach (var id in StagedSegments(db))
                Add(new Job(JobKind.Encode, id));
        }
        catch
        {
            db.Dispose();
            throw;
        }
        RequestReclaim();

        _thread = new Thread(() => Run(db)) { Name = "Worklapse batch encoder", IsBackground = true, Priority = ThreadPriority.BelowNormal };
        _thread.Start();
    }

    // Outside the constructor: Dapper.AOT doesn't generate code for calls made in one.
    private static IEnumerable<long> StagedSegments(WorklapseDatabase db) =>
        db.Connection.Query<long>("SELECT id FROM segments WHERE state = $staged ORDER BY id;", new { staged = (int)SegmentState.Staged });

    /// <summary>Raised on the encoder thread after a segment has been encoded and its staging file removed.</summary>
    public event EventHandler<long>? SegmentEncoded;

    /// <summary>
    /// Raised on the encoder thread when the last job has finished and none is queued (<see cref="IsBusy"/> turns false):
    /// once after a burst of encodes, or a series of reclaim passes. Not raised while the encoder stops.
    /// </summary>
    public event EventHandler? Idle;

    /// <summary>Raised on the encoder thread when a segment could not be encoded; it stays staged.</summary>
    public event EventHandler<(long SegmentId, Exception Error)>? EncodingFailed;

    /// <summary>
    /// Raised on the encoder thread when a segment's space could not be reclaimed; it stays as it was and is
    /// tried again the next time an encoder starts on this folder.
    /// </summary>
    public event EventHandler<(long SegmentId, Exception Error)>? ReclaimFailed;

    /// <summary>
    /// What keeps deleted captures' video on disk after the last pass, for the user (null when nothing does):
    /// a segment that couldn't be rebuilt (tried again at the next start), or a file another program has
    /// open (tried again every minute).
    /// </summary>
    public string? DeletedContentLeft => Volatile.Read(ref _deletedContentLeft);

    /// <summary>Raised on the encoder thread when <see cref="DeletedContentLeft"/> changes.</summary>
    public event EventHandler? DeletedContentLeftChanged;

    /// <summary>
    /// The last segment that couldn't be encoded and why, for the user (null while none has failed). It stays staged,
    /// nothing lost, and is tried again the next time an encoder starts on this folder.
    /// </summary>
    public string? EncodingProblem => Volatile.Read(ref _encodingProblem);

    /// <summary>Raised on the encoder thread when <see cref="EncodingProblem"/> changes.</summary>
    public event EventHandler? EncodingProblemChanged;

    public void Enqueue(long segmentId)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            Add(new Job(JobKind.Encode, segmentId));
        }
    }

    /// <summary>
    /// Frees the space of frames no capture refers to any more (after deletes), between encodes. Safe to call
    /// from any thread, also once the encoder is disposed (the next one to start does it then).
    /// </summary>
    public void RequestReclaim()
    {
        lock (_gate)
        {
            if (_closed || _reclaimQueued)
                return;
            _reclaimQueued = true;
            Add(new Job(JobKind.Reclaim, 0));
        }
    }

    /// <summary>True while segments are queued or being encoded or reclaimed.</summary>
    public bool IsBusy => Volatile.Read(ref _jobs) > 0;

    /// <summary>Waits until the queue is empty. For tests and orderly shutdown.</summary>
    public bool WaitUntilIdle(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (IsBusy)
        {
            if (DateTime.UtcNow > deadline)
                return false;
            Thread.Sleep(20);
        }
        return true;
    }

    /// <summary>
    /// Stops after the frame being encoded, or at once when an encoder process is encoding it (the process is killed).
    /// Segments not yet encoded stay staged and are picked up the next time a batch encoder starts on this folder; so
    /// is space not yet reclaimed.
    /// </summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_closed)
                return;
            _closed = true;
            _queue.CompleteAdding();
        }
        _stop.Cancel();
        _thread.Join();
        // After the thread, which may still set it; a retry firing now finds the encoder closed.
        _retry.Dispose();
        _queue.Dispose();
        _stop.Dispose();
    }

    private enum JobKind
    {
        Encode,
        Reclaim,
    }

    private readonly record struct Job(JobKind Kind, long SegmentId);

    private void Add(Job job)
    {
        Interlocked.Increment(ref _jobs);
        _queue.Add(job);
    }

    private void Run(WorklapseDatabase db)
    {
        using var _ = db;
        try
        {
            foreach (var job in _queue.GetConsumingEnumerable(_stop.Token))
            {
                try
                {
                    if (job.Kind == JobKind.Encode)
                        EncodeAndReport(db, job.SegmentId);
                    else
                        ReclaimAndReport(db);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                finally
                {
                    // The last job of a burst (any job this one queued has been counted by now): the process exits
                    // before the encoder says it is idle, so what is released then includes it.
                    if (Volatile.Read(ref _jobs) == 1)
                        EndProcess();
                    if (Interlocked.Decrement(ref _jobs) == 0 && !_stop.IsCancellationRequested)
                        Idle?.Invoke(this, EventArgs.Empty);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            EndProcess();
        }
    }

    /// <summary>Runs a job in the encoder process (started if none is running), or here without one.</summary>
    private List<(FramePlace Place, bool IsKey)> Run(EncodeJob job, CancellationToken cancel) =>
        _encoderCommand is null ? job.Run(cancel) : InEncoderProcess(process => process.Run(job, cancel));

    /// <inheritdoc cref="Run(EncodeJob, CancellationToken)"/>
    private List<FramePlace> Run(RestageJob job, CancellationToken cancel) =>
        _encoderCommand is null ? job.Run(cancel) : InEncoderProcess(process => process.Run(job, cancel));

    private T InEncoderProcess<T>(Func<EncoderProcess, T> call)
    {
        _process ??= EncoderProcess.Start(_encoderCommand!);
        try
        {
            return call(_process);
        }
        finally
        {
            // Killed by a cancel, or it crashed: the next job starts another.
            if (_process.HasStopped || _stop.IsCancellationRequested)
                EndProcess();
        }
    }

    private void EndProcess()
    {
        _process?.Dispose();
        _process = null;
    }

    private void EncodeAndReport(WorklapseDatabase db, long segmentId)
    {
        try
        {
            if (Encode(db, segmentId, _stop.Token))
                SegmentEncoded?.Invoke(this, segmentId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Error($"Couldn't encode segment {segmentId}; it stays staged.", ex);
            var problem = $"{SegmentPath(db, segmentId)}: {ex.Message}";
            if (Interlocked.Exchange(ref _encodingProblem, problem) != problem)
                EncodingProblemChanged?.Invoke(this, EventArgs.Empty);
            EncodingFailed?.Invoke(this, (segmentId, ex));
        }
    }

    /// <summary>
    /// Reclaims, keeping the thread alive through an error outside a segment's rebuild (the database busy or
    /// unreadable, say): reported where deleted content is, and tried again in a minute.
    /// </summary>
    private void ReclaimAndReport(WorklapseDatabase db)
    {
        try
        {
            ReclaimOne(db);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var left = $"{ex.Message} (trying again every minute)";
            if (DeletedContentLeft != left)
                Log.Error("Removing deleted recordings from disk failed.", ex);
            SetDeletedContentLeft(left);
            _retry.Change(RetryDelay, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>
    /// Reclaims one queued segment and queues another pass if there was one, so encodes queued meanwhile
    /// don't wait for a long series of rebuilds.
    /// </summary>
    private void ReclaimOne(WorklapseDatabase db)
    {
        lock (_gate)
            _reclaimQueued = false; // a request from now on queues another pass

        // Left by a crash or by a file another program had open.
        var locked = SpaceReclaimer.DeleteDeadFiles(db);
        if (SpaceReclaimer.NextQueued(db, _reclaimFailed) is not { } next)
        {
            // All done for now. Empty the database log, which still holds the pages as they were before the
            // deletes, and say what (if anything) is left.
            var logEmptied = SpaceReclaimer.TruncateLog(db);
            SetDeletedContentLeft(_firstFailure ?? (locked.Count > 0 ? $"{locked[0]} is open in another program; trying again every minute" : null));
            if (locked.Count > 0 || !logEmptied)
                _retry.Change(RetryDelay, Timeout.InfiniteTimeSpan);
            return;
        }

        long? rebuilt;
        try
        {
            rebuilt = SpaceReclaimer.Reclaim(db, next.SegmentId, next.Generation, job => Run(job, _stop.Token), _rebuildStepHook);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Not again in this run, so a segment that fails every time doesn't keep the thread busy.
            _reclaimFailed.Add(next.SegmentId);
            _firstFailure ??= $"{SegmentPath(db, next.SegmentId)}: {ex.Message} (tried again when Worklapse next starts)";
            Log.Error($"Couldn't remove deleted frames from segment {next.SegmentId}; tried again at the next start.", ex);
            ReclaimFailed?.Invoke(this, (next.SegmentId, ex));
            RequestReclaim();
            return;
        }

        if (rebuilt is { } id)
            EncodeAndReport(db, id);
        RequestReclaim();
    }

    private void SetDeletedContentLeft(string? text)
    {
        if (Interlocked.Exchange(ref _deletedContentLeft, text) != text)
            DeletedContentLeftChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>A segment's file, for messages; its number when the database can't say (it may be what failed).</summary>
    private static string SegmentPath(WorklapseDatabase db, long segmentId)
    {
        try
        {
            return db.Connection.ExecuteScalar<string?>("SELECT path FROM segments WHERE id = $id;", new { id = segmentId })
                ?? $"segment {segmentId}";
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            return $"segment {segmentId}";
        }
    }

    /// <summary>
    /// Encodes one staged segment. Frames whose captures were all deleted while it was staged are left out,
    /// and a segment with none left is deleted. Returns false if nothing was encoded.
    /// </summary>
    private bool Encode(WorklapseDatabase db, long segmentId, CancellationToken cancel)
    {
        var segment = db.Connection.QueryByPosition<(string Path, int Width, int Height, int Quality, long State, long Format)>(
            "SELECT path, width, height, quality, state, format FROM segments WHERE id = $id;",
            r => (r.GetString(0), r.GetInt32(1), r.GetInt32(2), r.GetInt32(3), r.GetInt64(4), r.GetInt64(5)), ("id", segmentId));
        if (segment is not [var (relative, width, height, quality, state, formatNumber)])
            return false; // deleted meanwhile
        if (state != (int)SegmentState.Staged)
            return false;
        var format = (FrameFormat)formatNumber;
        if (format != FrameFormat.Video)
            return FinishImage(db, segmentId, relative);

        var frames = db.Connection.QueryByPosition<(int Index, long Offset, int Length)>(
            "SELECT frame_index, file_offset, length FROM segment_frames WHERE segment_id = $id ORDER BY frame_index;",
            r => (r.GetInt32(0), r.GetInt64(1), r.GetInt32(2)), ("id", segmentId));

        // The recorder only adds references to the segment it is writing, and a segment is encoded once it is
        // closed, so frames unreferenced now stay that way and can be left out. Deletes queued it for that;
        // the queue entry is read first, so one made after the references are read keeps it queued.
        var queued = db.Connection.ExecuteScalar<long?>("SELECT generation FROM reclaim_queue WHERE segment_id = $id;", new { id = segmentId });
        var referenced = SpaceReclaimer.ReferencedFrames(db, segmentId);
        if (referenced.Count == 0)
        {
            SpaceReclaimer.Remove(db, segmentId, relative);
            return false;
        }
        var last = frames.FindLastIndex(f => referenced.Contains(f.Index));

        var finalPath = Path.Combine(db.DataFolder, relative);
        var stagingPath = StagingFile.PathFor(finalPath);
        var tempPath = finalPath + ".tmp";
        File.Delete(tempPath);

        var job = new EncodeJob(stagingPath, tempPath, width, height, quality,
            frames.Take(last + 1).Select(f => (new FramePlace(f.Offset, f.Length), referenced.Contains(f.Index))).ToList());
        var encoded = new List<(int Index, long Offset, int Length, bool IsKey)>(referenced.Count);
        try
        {
            var written = Run(job, cancel);
            var kept = frames.Take(last + 1).Where(f => referenced.Contains(f.Index)).ToList();
            if (written.Count != kept.Count)
                throw new InvalidDataException($"The encoder wrote {written.Count} frames, not {kept.Count}.");
            for (var i = 0; i < kept.Count; i++)
                encoded.Add((kept[i].Index, written[i].Place.Offset, written[i].Place.Length, written[i].IsKey));

            // The finished file replaces any partial one from an interrupted earlier attempt.
            File.Move(tempPath, finalPath, overwrite: true);
        }
        catch
        {
            // Also what a killed or crashed encoder process left.
            File.Delete(tempPath);
            throw;
        }

        using (var transaction = db.BeginTransaction())
        {
            // One command prepared once for every frame of the segment, so these loops stay hand-written.
            using var update = db.Command("""
                UPDATE segment_frames SET file_offset = $offset, length = $length, is_key = $key
                WHERE segment_id = $id AND frame_index = $index;
                """);
            var pOffset = update.Parameters.Add("$offset", Microsoft.Data.Sqlite.SqliteType.Integer);
            var pLength = update.Parameters.Add("$length", Microsoft.Data.Sqlite.SqliteType.Integer);
            var pKey = update.Parameters.Add("$key", Microsoft.Data.Sqlite.SqliteType.Integer);
            var pIndex = update.Parameters.Add("$index", Microsoft.Data.Sqlite.SqliteType.Integer);
            update.Parameters.AddWithValue("$id", segmentId);
            foreach (var (index, offset, length, isKey) in encoded)
            {
                pOffset.Value = offset;
                pLength.Value = length;
                pKey.Value = isKey ? 1 : 0;
                pIndex.Value = index;
                update.ExecuteNonQuery();
            }

            // Frames left out keep no row. The foreign key from frames makes this fail, rather than lose a
            // frame, if one is in use after all.
            using var drop = db.Command("DELETE FROM segment_frames WHERE segment_id = $id AND frame_index = $index;");
            drop.Parameters.AddWithValue("$id", segmentId);
            var pDrop = drop.Parameters.Add("$index", Microsoft.Data.Sqlite.SqliteType.Integer);
            foreach (var (index, _, _) in frames)
            {
                if (referenced.Contains(index))
                    continue;
                pDrop.Value = index;
                drop.ExecuteNonQuery();
            }

            db.Connection.Execute("""
                UPDATE segments SET state = $encoded WHERE id = $id;
                DELETE FROM reclaim_queue WHERE segment_id = $id AND generation = $generation;
                """,
                new { encoded = (int)SegmentState.Encoded, id = segmentId, generation = queued });
            transaction.Commit();
        }

        // Readers open staging files with delete sharing, so this succeeds even while one is being read.
        File.Delete(stagingPath);
        return true;
    }

    /// <summary>
    /// Marks an image finished once the recorder has moved on from it (it no longer shows it again for an unchanged
    /// monitor), so deletes can remove it from then on; or deletes it now if its captures were deleted meanwhile.
    /// </summary>
    private static bool FinishImage(WorklapseDatabase db, long segmentId, string relative)
    {
        // As for video: the queue entry is read before the references.
        var queued = db.Connection.ExecuteScalar<long?>("SELECT generation FROM reclaim_queue WHERE segment_id = $id;", new { id = segmentId });
        if (SpaceReclaimer.ReferencedFrames(db, segmentId).Count == 0)
        {
            SpaceReclaimer.Remove(db, segmentId, relative);
            return false;
        }

        using var transaction = db.BeginTransaction();
        db.Connection.Execute("""
            UPDATE segments SET state = $encoded WHERE id = $id;
            DELETE FROM reclaim_queue WHERE segment_id = $id AND generation = $generation;
            """,
            new { encoded = (int)SegmentState.Encoded, id = segmentId, generation = queued });
        transaction.Commit();
        return true;
    }
}
