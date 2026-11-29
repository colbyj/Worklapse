using System.IO.Hashing;
using System.Text;
using Worklapse.Core.Diagnostics;

namespace Worklapse.Core.Suggestions;

/// <summary>
/// The trained classifier, saved in the data folder beside the database with the key it was trained under
/// (<see cref="SuggestionEngine"/>), so that a new window process reads it instead of training again. A file of its own
/// rather than a row: the host's recorder writes the database every few seconds, and a 10–20 MB blob written again after
/// each change of the labels would grow the write-ahead log by as much each time and hold the write lock meanwhile.
/// Written to a temporary file and renamed over the old one, so a reader sees the old file or the new, never half of one.
/// The same bytes on Windows and Linux (little-endian, written by hand), so a data folder shared by both reads either's.
/// </summary>
internal static class ClassifierFile
{
    public const string FileName = "classifier.bin";

    /// <summary>What a classifier file starts with.</summary>
    private static ReadOnlySpan<byte> Magic => "WLCF"u8;

    public static string PathIn(string dataFolder) => Path.Combine(dataFolder, FileName);

    /// <summary>
    /// Deletes the classifier saved in <paramref name="dataFolder"/>, and any temporary file a write left: they hold words
    /// read off screens and window titles, so they go when those are deleted for good. Called inside the write
    /// transaction that deletes them, so that no window process can be saving one meanwhile (the engine saves only while
    /// holding the database's write lock, <see cref="SuggestionEngine"/>). The next window process trains again. A file
    /// that can't be deleted is logged, and the deletion that asked for it goes on: the next training writes over it.
    /// </summary>
    public static void Delete(string dataFolder)
    {
        try
        {
            File.Delete(PathIn(dataFolder));
            foreach (var temporary in Directory.EnumerateFiles(dataFolder, FileName + ".*.tmp"))
                File.Delete(temporary);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Error($"The saved suggestion classifier in '{dataFolder}' couldn't be deleted; it's replaced when it's trained again.", e);
        }
    }

    /// <summary>
    /// The classifier saved at <paramref name="path"/> under <paramref name="key"/>; null when there is none, or it was
    /// saved by another version (<see cref="ProjectClassifier.Version"/>) or under another key.
    /// </summary>
    /// <exception cref="InvalidDataException">The file isn't a whole classifier file (cut short, damaged).</exception>
    /// <exception cref="IOException">It can't be read.</exception>
    public static ProjectClassifier? Read(string path, string key)
    {
        FileStream stream;
        try
        {
            stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        using (stream)
        using (var reader = new BinaryReader(stream, Encoding.UTF8))
        {
            if (!reader.ReadBytes(Magic.Length).AsSpan().SequenceEqual(Magic))
                throw new InvalidDataException("Not a classifier file.");
            if (reader.ReadInt32() != ProjectClassifier.Version || reader.ReadString() != key)
                return null;
            var length = reader.ReadInt64();
            if (length < 0 || length > stream.Length - stream.Position - sizeof(ulong))
                throw new InvalidDataException("The classifier file is cut short.");
            var payload = reader.ReadBytes((int)length);
            if (reader.ReadUInt64() != XxHash64.HashToUInt64(payload))
                throw new InvalidDataException("The classifier file is damaged.");
            using var payloadReader = new BinaryReader(new MemoryStream(payload, writable: false), Encoding.UTF8);
            var classifier = ProjectClassifier.Read(payloadReader);
            if (payloadReader.BaseStream.Position != length)
                throw new InvalidDataException("The classifier file has more than a classifier.");
            return classifier;
        }
    }

    /// <summary>Saves <paramref name="classifier"/> at <paramref name="path"/> under <paramref name="key"/>, replacing what was there.</summary>
    /// <param name="version">What it's saved as; another than <see cref="ProjectClassifier.Version"/> only in tests.</param>
    public static void Write(string path, string key, ProjectClassifier classifier, int version = ProjectClassifier.Version)
    {
        using var payload = new MemoryStream();
        using (var writer = new BinaryWriter(payload, Encoding.UTF8, leaveOpen: true))
            classifier.Write(writer);
        var bytes = payload.GetBuffer().AsSpan(0, (int)payload.Length);

        // Named by process, so two window processes (one closing as the next starts) never write the same one.
        var temporary = $"{path}.{Environment.ProcessId}.tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
                {
                    writer.Write(Magic);
                    writer.Write(version);
                    writer.Write(key);
                    writer.Write((long)bytes.Length);
                    writer.Write(bytes);
                    writer.Write(XxHash64.HashToUInt64(bytes));
                }
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        catch
        {
            try
            {
                File.Delete(temporary);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
            throw;
        }
    }
}
