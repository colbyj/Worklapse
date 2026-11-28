using System.Text;
using Worklapse.Core.Imaging;

namespace Worklapse.Video;

/// <summary>Where a frame's record is in a file: its offset and length.</summary>
internal readonly record struct FramePlace(long Offset, int Length);

/// <summary>
/// Encodes a staged segment into a new video file. Pure file work, with nothing from the database, so it can run in
/// the encoder process (see <see cref="EncoderProcess"/>) as well as in this one, with the same result.
/// </summary>
/// <param name="Frames">The staged frames in order up to the last one kept; only those marked Keep go in the video.</param>
internal sealed record EncodeJob(string StagingPath, string VideoPath, int Width, int Height, int Quality,
    IReadOnlyList<(FramePlace Place, bool Keep)> Frames)
{
    /// <summary>
    /// Writes the video file (which must not exist) and returns where each kept frame went. A failure deletes the
    /// file again.
    /// </summary>
    public List<(FramePlace Place, bool IsKey)> Run(CancellationToken cancel)
    {
        var encoded = new List<(FramePlace Place, bool IsKey)>(Frames.Count);
        try
        {
            using var staging = new StagingReader(StagingPath);
            using var encoder = new Av1Encoder(Width, Height, Quality, threads: BatchEncoder.EncoderThreads);
            using var writer = new IvfWriter(VideoPath, Width, Height);
            foreach (var (place, keep) in Frames)
            {
                cancel.ThrowIfCancellationRequested();
                // Staged frames are deltas of the one before, so the ones left out are applied too.
                staging.Apply(place.Offset, place.Length);
                if (!keep)
                    continue;
                var frame = encoder.Encode(staging.Frame, staging.FramePtsMs);
                var position = writer.WriteFrame(staging.FramePtsMs, frame.Data.Span);
                encoded.Add((new FramePlace(position, frame.Data.Length), frame.IsKey));
            }
        }
        catch
        {
            File.Delete(VideoPath);
            throw;
        }
        return encoded;
    }
}

/// <summary>
/// Decodes an encoded segment's frames into a new staging file, the first step of rebuilding it without its deleted
/// frames (see <see cref="SpaceReclaimer"/>). Like <see cref="EncodeJob"/>, pure file work.
/// </summary>
/// <param name="Frames">The video's frames in order up to the last one kept; only those marked Keep are staged.</param>
internal sealed record RestageJob(string VideoPath, string StagingPath, int Width, int Height,
    IReadOnlyList<(int Index, FramePlace Place, bool Keep)> Frames)
{
    /// <summary>Writes the staging file (which must not exist) and returns where each kept frame went.</summary>
    public List<FramePlace> Run(CancellationToken cancel)
    {
        var staged = new List<FramePlace>(Frames.Count);
        using var ivf = new FileStream(VideoPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var decoder = new Av1Decoder(threads: 1);
        using var writer = new StagingWriter(StagingPath, Width, Height);
        var frame = new byte[I420.Size(Width, Height)];
        var buffer = Array.Empty<byte>();
        foreach (var (index, place, keep) in Frames)
        {
            cancel.ThrowIfCancellationRequested();
            // Frames depend on the ones before them, so the ones being dropped are decoded too.
            decoder.Decode(IvfReader.ReadFrame(ivf, place.Offset, place.Length, ref buffer));
            if (!keep)
                continue;
            if ((decoder.Width, decoder.Height) != (Width, Height))
                throw new InvalidDataException($"Frame {index} is {decoder.Width}×{decoder.Height}, not {Width}×{Height}.");
            decoder.CopyI420(frame);
            var (offset, length) = writer.WriteFrame(frame, IvfReader.ReadTimestamp(ivf, place.Offset));
            staged.Add(new FramePlace(offset, length));
        }
        return staged;
    }
}

/// <summary>
/// The messages between Worklapse and its encoder process, over the child's standard input and output. Binary, written
/// by hand (no serializer). The child starts by sending <see cref="Magic"/> and <see cref="Version"/>; then each
/// request (a job) gets one response, in turn: <see cref="Succeeded"/> and the job's result, or <see cref="Failed"/>,
/// the error's message and its full text.
/// </summary>
internal static class EncoderProtocol
{
    public const int Magic = 0x4E454C57; // "WLEN"
    /// <summary>Increased whenever a message changes, so a child from another build is noticed.</summary>
    public const int Version = 1;

    public const byte Encode = 1;
    public const byte Restage = 2;
    public const byte Succeeded = 0;
    public const byte Failed = 1;

    public static readonly Encoding Text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    public static void Write(BinaryWriter writer, EncodeJob job)
    {
        writer.Write(Encode);
        writer.Write(job.StagingPath);
        writer.Write(job.VideoPath);
        writer.Write(job.Width);
        writer.Write(job.Height);
        writer.Write(job.Quality);
        writer.Write(job.Frames.Count);
        foreach (var (place, keep) in job.Frames)
        {
            writer.Write(place.Offset);
            writer.Write(place.Length);
            writer.Write(keep);
        }
    }

    public static void Write(BinaryWriter writer, RestageJob job)
    {
        writer.Write(Restage);
        writer.Write(job.VideoPath);
        writer.Write(job.StagingPath);
        writer.Write(job.Width);
        writer.Write(job.Height);
        writer.Write(job.Frames.Count);
        foreach (var (index, place, keep) in job.Frames)
        {
            writer.Write(index);
            writer.Write(place.Offset);
            writer.Write(place.Length);
            writer.Write(keep);
        }
    }

    /// <summary>The next request, an <see cref="EncodeJob"/> or a <see cref="RestageJob"/>; null at the end of the input.</summary>
    public static object? ReadRequest(BinaryReader reader)
    {
        var kind = reader.BaseStream.ReadByte();
        switch (kind)
        {
            case -1:
                return null;
            case Encode:
            {
                var (staging, video) = (reader.ReadString(), reader.ReadString());
                var (width, height, quality) = (reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32());
                var frames = new (FramePlace, bool)[reader.ReadInt32()];
                for (var i = 0; i < frames.Length; i++)
                    frames[i] = (new FramePlace(reader.ReadInt64(), reader.ReadInt32()), reader.ReadBoolean());
                return new EncodeJob(staging, video, width, height, quality, frames);
            }
            case Restage:
            {
                var (video, staging) = (reader.ReadString(), reader.ReadString());
                var (width, height) = (reader.ReadInt32(), reader.ReadInt32());
                var frames = new (int, FramePlace, bool)[reader.ReadInt32()];
                for (var i = 0; i < frames.Length; i++)
                    frames[i] = (reader.ReadInt32(), new FramePlace(reader.ReadInt64(), reader.ReadInt32()), reader.ReadBoolean());
                return new RestageJob(video, staging, width, height, frames);
            }
            default:
                throw new InvalidDataException($"Unknown encoder request {kind}.");
        }
    }

    public static void WriteResult(BinaryWriter writer, List<(FramePlace Place, bool IsKey)> encoded)
    {
        writer.Write(Succeeded);
        writer.Write(encoded.Count);
        foreach (var (place, isKey) in encoded)
        {
            writer.Write(place.Offset);
            writer.Write(place.Length);
            writer.Write(isKey);
        }
    }

    public static void WriteResult(BinaryWriter writer, List<FramePlace> staged)
    {
        writer.Write(Succeeded);
        writer.Write(staged.Count);
        foreach (var place in staged)
        {
            writer.Write(place.Offset);
            writer.Write(place.Length);
        }
    }

    public static void WriteFailure(BinaryWriter writer, Exception error)
    {
        writer.Write(Failed);
        writer.Write(error.Message);
        writer.Write(error.ToString());
    }

    public static List<(FramePlace Place, bool IsKey)> ReadEncodeResult(BinaryReader reader)
    {
        var count = reader.ReadInt32();
        var encoded = new List<(FramePlace, bool)>(count);
        for (var i = 0; i < count; i++)
            encoded.Add((new FramePlace(reader.ReadInt64(), reader.ReadInt32()), reader.ReadBoolean()));
        return encoded;
    }

    public static List<FramePlace> ReadRestageResult(BinaryReader reader)
    {
        var count = reader.ReadInt32();
        var staged = new List<FramePlace>(count);
        for (var i = 0; i < count; i++)
            staged.Add(new FramePlace(reader.ReadInt64(), reader.ReadInt32()));
        return staged;
    }
}
