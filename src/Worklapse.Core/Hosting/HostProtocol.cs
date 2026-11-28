using System.Buffers.Binary;
using System.Text;
using Worklapse.Core.Platform;
using Worklapse.Core.Recording;

namespace Worklapse.Core.Hosting;

/// <summary>
/// How <see cref="HostMessage"/>s are written on the host's socket: hand-written binary, no reflection. Each message is
/// its length (4 bytes, little-endian) and then its body: a byte saying which message it is, then its fields in order
/// (BinaryWriter's encoding: strings length-prefixed UTF-8, a nullable value as a bool and then the value if true). The
/// client's first message is a <see cref="Hello"/>, the host's a <see cref="Welcome"/>; each names
/// <see cref="Version"/>, and a client that finds another version gives up (a Worklapse updated while the old one runs).
/// </summary>
public static class HostProtocol
{
    /// <summary>Increased whenever a message changes.</summary>
    public const int Version = 1;

    /// <summary>The largest message accepted: a screen capture of an 8K monitor is ~50 MB.</summary>
    public const int MaxMessageBytes = 256 * 1024 * 1024;

    private static readonly Encoding Text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private enum Kind : byte
    {
        Hello = 1,
        Welcome = 2,
        Show = 3,
        SettingsSaved = 4,
        Quit = 5,
        RecordingChanged = 6,
        UpdatesChanged = 7,
        PastReadingChanged = 8,
        ShowError = 9,
        MonitorsReply = 10,
        ScreenReply = 11,
        SetPaused = 12,
        UpdateNow = 13,
        CapturesDeleted = 14,
        MainWindowClosed = 15,
        Closing = 16,
        PastReadingCommand = 17,
        GetMonitors = 18,
        CapturePrimary = 19,
        PreviewDone = 20,
    }

    /// <summary>Writes one message. Not thread-safe: the caller writes one message at a time.</summary>
    public static void Write(Stream stream, HostMessage message)
    {
        using var body = new MemoryStream();
        using (var writer = new BinaryWriter(body, Text, leaveOpen: true))
        {
            writer.Write(new byte[4]); // the length, filled in below
            WriteBody(writer, message);
        }
        var length = checked((int)body.Length - 4);
        if (length > MaxMessageBytes)
            throw new InvalidDataException($"A {message.GetType().Name} message is too large ({length} bytes).");
        var buffer = body.GetBuffer();
        BinaryPrimitives.WriteInt32LittleEndian(buffer, length);
        stream.Write(buffer, 0, (int)body.Length);
        stream.Flush();
    }

    /// <summary>Reads the next message; null at the end of the stream (the other side closed it between messages).</summary>
    /// <exception cref="EndOfStreamException">The stream ended inside a message.</exception>
    /// <exception cref="InvalidDataException">What was read isn't a message.</exception>
    public static HostMessage? Read(Stream stream)
    {
        Span<byte> header = stackalloc byte[4];
        var got = ReadAtMost(stream, header);
        if (got == 0)
            return null;
        if (got < header.Length)
            throw new EndOfStreamException("The connection ended inside a message.");
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is < 1 or > MaxMessageBytes)
            throw new InvalidDataException($"A message can't be {length} bytes long.");
        var body = new byte[length];
        stream.ReadExactly(body);
        using var reader = new BinaryReader(new MemoryStream(body, writable: false), Text);
        var message = ReadBody(reader);
        if (reader.BaseStream.Position != length)
            throw new InvalidDataException($"A {message.GetType().Name} message has {length - reader.BaseStream.Position} bytes too many.");
        return message;
    }

    private static int ReadAtMost(Stream stream, Span<byte> buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = stream.Read(buffer[total..]);
            if (read == 0)
                break;
            total += read;
        }
        return total;
    }

    private static void WriteBody(BinaryWriter w, HostMessage message)
    {
        switch (message)
        {
            case Hello m:
                w.Write((byte)Kind.Hello);
                w.Write(m.Version);
                w.Write((byte)m.Role);
                w.Write(m.ProcessId);
                break;
            case Welcome m:
                w.Write((byte)Kind.Welcome);
                w.Write(m.Version);
                w.Write(m.ProcessId);
                w.Write(m.KnowsPrimaryMonitor);
                w.Write(m.CanPreview);
                w.Write(m.CanReadScreens);
                break;
            case Show m:
                w.Write((byte)Kind.Show);
                w.Write((byte)m.What);
                WriteNullable(w, m.ActivationToken);
                break;
            case SettingsSaved:
                w.Write((byte)Kind.SettingsSaved);
                break;
            case Quit:
                w.Write((byte)Kind.Quit);
                break;
            case RecordingChanged m:
                w.Write((byte)Kind.RecordingChanged);
                WriteRecording(w, m.Recording);
                break;
            case UpdatesChanged m:
                w.Write((byte)Kind.UpdatesChanged);
                WriteNullable(w, m.ReadyVersion);
                w.Write(m.IsUpToDate);
                break;
            case PastReadingChanged m:
                w.Write((byte)Kind.PastReadingChanged);
                w.Write(m.State);
                w.Write(m.TrainingDone);
                w.Write(m.TrainingTotal);
                w.Write(m.Done);
                w.Write(m.Total);
                WriteNullable(w, m.Problem);
                w.Write(m.Threads);
                break;
            case ShowError m:
                w.Write((byte)Kind.ShowError);
                w.Write(m.Heading);
                w.Write(m.Message);
                w.Write(m.Explanation);
                break;
            case MonitorsReply m:
                w.Write((byte)Kind.MonitorsReply);
                w.Write(m.RequestId);
                w.Write(m.Monitors.Count);
                foreach (var monitor in m.Monitors)
                {
                    w.Write(monitor.DeviceName);
                    w.Write(monitor.Bounds.X);
                    w.Write(monitor.Bounds.Y);
                    w.Write(monitor.Bounds.Width);
                    w.Write(monitor.Bounds.Height);
                    w.Write(monitor.IsPrimary);
                    w.Write(monitor.StableId);
                }
                break;
            case ScreenReply m:
                w.Write((byte)Kind.ScreenReply);
                w.Write(m.RequestId);
                w.Write(m.Screen is not null);
                if (m.Screen is { } screen)
                {
                    w.Write(screen.Width);
                    w.Write(screen.Height);
                    w.Write(screen.Hash);
                    w.Write(screen.I420.Length);
                    w.Write(screen.I420);
                }
                break;
            case SetPaused m:
                w.Write((byte)Kind.SetPaused);
                w.Write(m.Paused);
                break;
            case UpdateNow:
                w.Write((byte)Kind.UpdateNow);
                break;
            case CapturesDeleted m:
                w.Write((byte)Kind.CapturesDeleted);
                w.Write(m.StagedSegmentsAffected);
                break;
            case MainWindowClosed:
                w.Write((byte)Kind.MainWindowClosed);
                break;
            case Closing:
                w.Write((byte)Kind.Closing);
                break;
            case PastReadingCommand m:
                w.Write((byte)Kind.PastReadingCommand);
                w.Write((byte)m.Action);
                w.Write(m.Threads);
                break;
            case GetMonitors m:
                w.Write((byte)Kind.GetMonitors);
                w.Write(m.RequestId);
                break;
            case CapturePrimary m:
                w.Write((byte)Kind.CapturePrimary);
                w.Write(m.RequestId);
                break;
            case PreviewDone:
                w.Write((byte)Kind.PreviewDone);
                break;
            default:
                throw new ArgumentException($"{message.GetType().Name} isn't a message the host protocol knows.", nameof(message));
        }
    }

    private static HostMessage ReadBody(BinaryReader r)
    {
        var kind = (Kind)r.ReadByte();
        switch (kind)
        {
            case Kind.Hello:
                return new Hello(r.ReadInt32(), (ClientRole)ReadEnum(r, (int)ClientRole.Window, (int)ClientRole.Launcher, nameof(ClientRole)), r.ReadInt32());
            case Kind.Welcome:
                return new Welcome(r.ReadInt32(), r.ReadInt32(), r.ReadBoolean(), r.ReadBoolean(), r.ReadBoolean());
            case Kind.Show:
                return new Show((ShowRequest)ReadEnum(r, (int)ShowRequest.MainWindow, (int)ShowRequest.Start, nameof(ShowRequest)), ReadNullable(r));
            case Kind.SettingsSaved:
                return new SettingsSaved();
            case Kind.Quit:
                return new Quit();
            case Kind.RecordingChanged:
                return new RecordingChanged(ReadRecording(r));
            case Kind.UpdatesChanged:
                return new UpdatesChanged(ReadNullable(r), r.ReadBoolean());
            case Kind.PastReadingChanged:
                return new PastReadingChanged(r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), ReadNullable(r), r.ReadInt32());
            case Kind.ShowError:
                return new ShowError(r.ReadString(), r.ReadString(), r.ReadString());
            case Kind.MonitorsReply:
            {
                var id = r.ReadInt32();
                var monitors = new MonitorInfo[ReadCount(r)];
                for (var i = 0; i < monitors.Length; i++)
                {
                    var name = r.ReadString();
                    var bounds = new PixelRect(r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32());
                    var primary = r.ReadBoolean();
                    monitors[i] = new MonitorInfo(name, bounds, primary) { StableId = r.ReadString() };
                }
                return new MonitorsReply(id, monitors);
            }
            case Kind.ScreenReply:
            {
                var id = r.ReadInt32();
                if (!r.ReadBoolean())
                    return new ScreenReply(id, null);
                var (width, height, hash) = (r.ReadInt32(), r.ReadInt32(), r.ReadUInt64());
                var pixels = r.ReadBytes(ReadCount(r));
                return new ScreenReply(id, new CapturedScreen(pixels, width, height, hash));
            }
            case Kind.SetPaused:
                return new SetPaused(r.ReadBoolean());
            case Kind.UpdateNow:
                return new UpdateNow();
            case Kind.CapturesDeleted:
                return new CapturesDeleted(r.ReadBoolean());
            case Kind.MainWindowClosed:
                return new MainWindowClosed();
            case Kind.Closing:
                return new Closing();
            case Kind.PastReadingCommand:
                return new PastReadingCommand((PastReadingAction)ReadEnum(r, (int)PastReadingAction.Start, (int)PastReadingAction.SetThreads, nameof(PastReadingAction)), r.ReadInt32());
            case Kind.GetMonitors:
                return new GetMonitors(r.ReadInt32());
            case Kind.CapturePrimary:
                return new CapturePrimary(r.ReadInt32());
            case Kind.PreviewDone:
                return new PreviewDone();
            default:
                throw new InvalidDataException($"{(byte)kind} isn't a message the host protocol knows.");
        }
    }

    private static void WriteRecording(BinaryWriter w, RecordingSnapshot recording)
    {
        var status = recording.Status;
        w.Write((byte)status.State);
        w.Write(status.LastCapture is not null);
        if (status.LastCapture is { } last)
        {
            w.Write(last.UtcTicks);
            w.Write((short)last.Offset.TotalMinutes);
        }
        w.Write(status.MonitorsCaptured);
        WriteNullable(w, status.Error);
        w.Write(recording.IsPaused);
        WriteNullable(w, recording.DeletedContentLeft);
        WriteNullable(w, recording.EncodingProblem);
    }

    private static RecordingSnapshot ReadRecording(BinaryReader r)
    {
        var state = (RecorderState)ReadEnum(r, (int)RecorderState.Starting, (int)RecorderState.Error, nameof(RecorderState));
        DateTimeOffset? last = null;
        if (r.ReadBoolean())
        {
            var (utcTicks, offset) = (r.ReadInt64(), TimeSpan.FromMinutes(r.ReadInt16()));
            last = new DateTimeOffset(utcTicks + offset.Ticks, offset);
        }
        var status = new RecorderStatus(state, last, r.ReadInt32(), ReadNullable(r));
        return new RecordingSnapshot(status, r.ReadBoolean(), ReadNullable(r), ReadNullable(r));
    }

    private static void WriteNullable(BinaryWriter w, string? text)
    {
        w.Write(text is not null);
        if (text is not null)
            w.Write(text);
    }

    private static string? ReadNullable(BinaryReader r) => r.ReadBoolean() ? r.ReadString() : null;

    /// <summary>An enum's value written as a byte, checked against the values it can have (first to last).</summary>
    private static byte ReadEnum(BinaryReader r, int first, int last, string name)
    {
        var value = r.ReadByte();
        return value >= first && value <= last ? value : throw new InvalidDataException($"{value} isn't a {name}.");
    }

    private static int ReadCount(BinaryReader r)
    {
        var count = r.ReadInt32();
        return count >= 0 && count <= r.BaseStream.Length - r.BaseStream.Position
            ? count
            : throw new InvalidDataException($"A count of {count} doesn't fit the message.");
    }
}
