using System.Diagnostics;
using Worklapse.Core.Storage;
using Worklapse.Video;

namespace Worklapse.Tests;

/// <summary>Encoding in a separate process: the same result as here, and what a crash or a quit leaves.</summary>
public class EncoderProcessTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(1);

    [Fact]
    public void TheEncoderProcessWritesTheSameVideoAsEncodingHere()
    {
        using var here = StagedRecording(10);
        using var there = StagedRecording(10);

        using (var encoder = new BatchEncoder(here.Folder.Path))
            Assert.True(encoder.WaitUntilIdle(Timeout));
        Exception? failed = null;
        using (var encoder = new BatchEncoder(there.Folder.Path, TestEncoderProcess.Working))
        {
            encoder.EncodingFailed += (_, e) => failed = e.Error;
            Assert.True(encoder.WaitUntilIdle(Timeout));
        }

        Assert.Null(failed);
        var segment = Assert.Single(there.SegmentIds());
        Assert.Equal(SegmentState.Encoded, there.State(segment));
        Assert.Equal(File.ReadAllBytes(here.FileOf(segment)), File.ReadAllBytes(there.FileOf(segment)));
        Assert.Equal(FrameRows(here, segment), FrameRows(there, segment));
        there.AssertTidy();
        there.AssertFramesShowWhatWasCaptured();
    }

    [Fact]
    public void APartlyDeletedSegmentIsRebuiltInTheEncoderProcess()
    {
        using var recording = new ReclaimTests.Recording();
        for (var i = 0; i < 10; i++)
            recording.Add(i);
        recording.FinishRecording();
        var old = recording.Captures[0].Frame.SegmentId;

        recording.Delete((30, 70));
        recording.Reclaim(encoderProcess: TestEncoderProcess.Working);

        var rebuilt = Assert.Single(recording.SegmentIds());
        Assert.NotEqual(old, rebuilt);
        Assert.Equal([0, 1, 2, 7, 8, 9], recording.FrameIndexes(rebuilt));
        Assert.Equal(SegmentState.Encoded, recording.State(rebuilt));
        recording.AssertTidy();
        recording.AssertFramesShowWhatWasCaptured();
    }

    [Fact]
    public void AnEncoderProcessThatDiesLeavesTheSegmentStagedAndIsReported()
    {
        using var recording = StagedRecording(5);
        var segment = Assert.Single(recording.SegmentIds());
        var file = recording.FileOf(segment);

        Exception? failed = null;
        string? problem;
        using (var encoder = new BatchEncoder(recording.Folder.Path, TestEncoderProcess.Crashing))
        {
            encoder.EncodingFailed += (_, e) => failed = e.Error;
            Assert.True(encoder.WaitUntilIdle(Timeout));
            problem = encoder.EncodingProblem;
        }

        Assert.IsType<EncoderProcessException>(failed);
        Assert.NotNull(problem);
        Assert.Contains(Path.GetFileName(file), problem);
        Assert.Contains("test crash", problem);
        Assert.Equal(SegmentState.Staged, recording.State(segment));
        recording.AssertTidy(); // the staging file kept, nothing half written left

        // Nothing is lost: the next encoder encodes it.
        using (var encoder = new BatchEncoder(recording.Folder.Path, TestEncoderProcess.Working))
        {
            Assert.True(encoder.WaitUntilIdle(Timeout));
            Assert.Null(encoder.EncodingProblem);
        }
        Assert.Equal(SegmentState.Encoded, recording.State(segment));
        recording.AssertTidy();
        recording.AssertFramesShowWhatWasCaptured();
    }

    [Fact]
    public void DisposingTheEncoderEndsItsProcessAndLeavesTheSegmentStaged()
    {
        using var recording = StagedRecording(5);
        var segment = Assert.Single(recording.SegmentIds());
        var pidFile = Path.Combine(recording.Folder.Path, "encoder.pid");

        var encoder = new BatchEncoder(recording.Folder.Path, TestEncoderProcess.Hanging(pidFile));
        var deadline = DateTime.UtcNow + Timeout;
        while (!File.Exists(pidFile) || new FileInfo(pidFile).Length == 0)
        {
            Assert.True(DateTime.UtcNow < deadline, "the encoder process never took the job");
            Thread.Sleep(20);
        }
        using var child = Process.GetProcessById(int.Parse(File.ReadAllText(pidFile)));
        var watch = Stopwatch.StartNew();
        encoder.Dispose();

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"disposing took {watch.Elapsed}");
        Assert.True(child.WaitForExit(5000));
        Assert.Equal(SegmentState.Staged, recording.State(segment));
        File.Delete(pidFile);
        recording.AssertTidy();
    }

    [Fact]
    public void TheEncoderProcessStopsAJobWhenItsInputEnds()
    {
        // As when Worklapse ends during a job: nothing would read the result.
        using var recording = StagedRecording(20);
        var segment = Assert.Single(recording.SegmentIds());
        var video = recording.FileOf(segment) + ".tmp";
        var frames = FrameRows(recording, segment).Select(f => (new FramePlace(f.Item1, (int)f.Item2), true)).ToList();
        var command = TestEncoderProcess.Working;
        var info = new ProcessStartInfo(command.FileName) { RedirectStandardInput = true, RedirectStandardOutput = true };
        foreach (var argument in command.Arguments)
            info.ArgumentList.Add(argument);
        using var child = Process.Start(info)!;
        using var responses = new BinaryReader(child.StandardOutput.BaseStream);
        Assert.Equal(EncoderProtocol.Magic, responses.ReadInt32());
        Assert.Equal(EncoderProtocol.Version, responses.ReadInt32());

        using (var requests = new BinaryWriter(child.StandardInput.BaseStream, EncoderProtocol.Text))
            EncoderProtocol.Write(requests, new EncodeJob(StagingFile.PathFor(recording.FileOf(segment)), video, 320, 180, 30, frames));

        Assert.True(child.WaitForExit(30_000));
        Assert.Equal(0, child.ExitCode);
        Assert.Equal(-1, child.StandardOutput.BaseStream.ReadByte()); // no result
        Assert.False(File.Exists(video));
    }

    /// <summary>A recording of this many frames, left staged as by a quit.</summary>
    private static ReclaimTests.Recording StagedRecording(int frames)
    {
        var recording = new ReclaimTests.Recording();
        for (var i = 0; i < frames; i++)
            recording.Add(i);
        recording.Sink.Dispose();
        return recording;
    }

    private static List<(long, long, long)> FrameRows(ReclaimTests.Recording recording, long segment)
    {
        using var command = recording.Db.Command("SELECT file_offset, length, is_key FROM segment_frames WHERE segment_id = $id ORDER BY frame_index;");
        command.Parameters.AddWithValue("$id", segment);
        using var reader = command.ExecuteReader();
        var rows = new List<(long, long, long)>();
        while (reader.Read())
            rows.Add((reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2)));
        return rows;
    }
}
