using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using Worklapse.Core.Platform;

namespace Worklapse.Video;

/// <summary>
/// Reads text in processes of their own, each Worklapse started with <see cref="ScreenReaderWorker.Argument"/> and
/// reading with <see cref="TesseractReader"/>: Tesseract's language data and working memory (tens of MB while it reads,
/// much of which a long-lived process keeps) go back to the system when the process exits, and a crash in it ends only
/// that process. A process is started when a picture comes and nothing idle can take it, and exits once it has had
/// nothing to read for <see cref="IdleExit"/>, so recording's queue, which reads a capture every few seconds at
/// most, starts one now and then, and Read Past Days keeps one per thread busy. Thread-safe: each call gets a process
/// to itself.
/// </summary>
public sealed class ScreenReaderProcesses : IScreenTextReader, IDisposable
{
    /// <summary>
    /// How long a process waits for another picture before it's told to exit. Longer than reading one takes, so a burst
    /// of them (Read Past Days, catching up) is read by the same process; shorter than the capture interval, so
    /// recording doesn't keep one all day.
    /// </summary>
    public static readonly TimeSpan IdleExit = TimeSpan.FromSeconds(5);

    private readonly EncoderCommand _command;
    private readonly TimeSpan _idleExit;
    private readonly Lock _gate = new();
    private readonly Stack<(ScreenReaderProcess Process, long IdleSince)> _idle = new(); // most recently used on top
    private readonly Timer _tidy;
    private bool _disposed;

    /// <param name="command">How to start a reading process: Worklapse with <see cref="ScreenReaderWorker.Argument"/>.</param>
    public ScreenReaderProcesses(EncoderCommand command, TimeSpan? idleExit = null)
    {
        _command = command;
        _idleExit = idleExit ?? IdleExit;
        _tidy = new Timer(_ => EndIdle());
    }

    /// <summary>
    /// Reading in processes of this executable, or null when it has no language data to read with (or isn't on Linux,
    /// where Windows' own OCR reads instead).
    /// </summary>
    public static ScreenReaderProcesses? ForThisExecutable()
    {
        if (!OperatingSystem.IsLinux() || !TesseractReader.IsAvailable())
            return null;
        return new ScreenReaderProcesses(EncoderCommand.ThisExecutable(ScreenReaderWorker.Argument));
    }

    /// <summary>Processes running now, idle or reading (for tests).</summary>
    internal int Running { get; private set; }

    public string Read(byte[] gray, int width, int height)
    {
        var process = Take();
        var keep = false;
        try
        {
            return process.Read(gray, width, height, out keep);
        }
        finally
        {
            Give(process, keep);
        }
    }

    /// <summary>Tells every process to exit, and waits for the idle ones; one still reading exits when it's done.</summary>
    public void Dispose()
    {
        List<ScreenReaderProcess> idle;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            idle = [.. _idle.Select(i => i.Process)];
            _idle.Clear();
            Running -= idle.Count;
        }
        _tidy.Dispose();
        foreach (var process in idle)
            process.Dispose();
    }

    private ScreenReaderProcess Take()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_idle.TryPop(out var idle))
                return idle.Process;
            Running++;
        }
        try
        {
            return ScreenReaderProcess.Start(_command);
        }
        catch
        {
            lock (_gate)
                Running--;
            throw;
        }
    }

    /// <summary>Back to the idle ones, or ended when it can't read any more (it stopped) or reading is over.</summary>
    private void Give(ScreenReaderProcess process, bool keep)
    {
        lock (_gate)
        {
            if (keep && !_disposed)
            {
                _idle.Push((process, Environment.TickCount64));
                _tidy.Change(_idleExit, Timeout.InfiniteTimeSpan);
                return;
            }
            Running--;
        }
        process.Dispose();
    }

    /// <summary>Ends the processes idle for <see cref="IdleExit"/>, and looks again when the next one will have been.</summary>
    private void EndIdle()
    {
        var ending = new List<ScreenReaderProcess>();
        lock (_gate)
        {
            if (_disposed)
                return;
            var now = Environment.TickCount64;
            var exitAfter = (long)_idleExit.TotalMilliseconds;
            // The oldest are at the bottom: take the stack apart, keep the recent ones in their order.
            var all = _idle.Reverse().ToList();
            _idle.Clear();
            foreach (var (process, since) in all)
            {
                if (now - since >= exitAfter)
                    ending.Add(process);
                else
                    _idle.Push((process, since));
            }
            Running -= ending.Count;
            if (_idle.Count > 0)
            {
                var next = _idle.Min(i => i.IdleSince) + exitAfter - now;
                _tidy.Change(TimeSpan.FromMilliseconds(Math.Max(next, 1)), Timeout.InfiniteTimeSpan);
            }
        }
        foreach (var process in ending)
            process.Dispose();
    }
}

/// <summary>
/// One reading process, from Worklapse's side (see <see cref="ScreenReaderProtocol"/>): a picture sent, its text read
/// back. Used by one thread at a time.
/// </summary>
internal sealed class ScreenReaderProcess : IDisposable
{
    /// <summary>How long a process told to finish (its input closed) has to exit before it is killed.</summary>
    private static readonly TimeSpan ExitTimeout = TimeSpan.FromSeconds(10);

    /// <summary>The end of the child's error output is kept for the report when it stops unexpectedly.</summary>
    private const int ErrorLinesKept = 20;

    private readonly Process _process;
    private readonly BinaryWriter _requests;
    private readonly BinaryReader _responses;
    private readonly Queue<string> _errorLines = []; // under itself
    private bool _disposed;

    private ScreenReaderProcess(Process process)
    {
        _process = process;
        _requests = new BinaryWriter(process.StandardInput.BaseStream, ScreenReaderProtocol.Text);
        _responses = new BinaryReader(process.StandardOutput.BaseStream, ScreenReaderProtocol.Text);
    }

    public static ScreenReaderProcess Start(EncoderCommand command)
    {
        var info = new ProcessStartInfo(command.FileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in command.Arguments)
            info.ArgumentList.Add(argument);

        var process = Process.Start(info) ?? throw new InvalidOperationException($"Couldn't start {command.FileName}.");
        var child = new ScreenReaderProcess(process);
        process.ErrorDataReceived += (_, e) => child.KeepErrorLine(e.Data);
        process.BeginErrorReadLine();
        try
        {
            int magic, version;
            try
            {
                (magic, version) = (child._responses.ReadInt32(), child._responses.ReadInt32());
            }
            catch (EndOfStreamException ex)
            {
                throw child.Stopped(ex);
            }
            if (magic != ScreenReaderProtocol.Magic || version != ScreenReaderProtocol.Version)
                throw new InvalidDataException($"{command.FileName} isn't a screen reader of this Worklapse version.");
        }
        catch
        {
            child.Dispose();
            throw;
        }
        return child;
    }

    /// <summary>
    /// The text in a picture. Throws <see cref="ScreenReaderException"/> when reading failed in the process
    /// (<paramref name="usable"/> true: it reads on), or the process stopped (false).
    /// </summary>
    public string Read(byte[] gray, int width, int height, out bool usable)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        usable = false;
        try
        {
            ScreenReaderProtocol.WriteRequest(_requests, gray, width, height);
            _requests.Flush();
            var status = _responses.ReadByte();
            if (status == ScreenReaderProtocol.Succeeded)
            {
                var text = _responses.ReadString();
                usable = true;
                return text;
            }
            var (message, details) = (_responses.ReadString(), _responses.ReadString());
            usable = true;
            throw new ScreenReaderException(message, details);
        }
        catch (Exception ex) when (ex is IOException or EndOfStreamException or ObjectDisposedException)
        {
            throw Stopped(ex);
        }
    }

    /// <summary>What to report when the process ended (or broke its pipes) without being told to.</summary>
    private ScreenReaderException Stopped(Exception ex)
    {
        if (!_process.WaitForExit(ExitTimeout))
            Kill();
        _process.WaitForExit(); // and for the rest of its error output
        string[] lines;
        lock (_errorLines)
            lines = [.. _errorLines];
        var reason = lines.FirstOrDefault(l => l.StartsWith("Unhandled exception.", StringComparison.Ordinal))
            ?? lines.LastOrDefault(l => l.Length > 0);
        var message = $"The screen reading process stopped unexpectedly (exit code {_process.ExitCode})"
            + (reason is null ? "." : $": {reason}");
        return new ScreenReaderException(message, string.Join(Environment.NewLine, lines), ex);
    }

    private void KeepErrorLine(string? line)
    {
        if (line is null)
            return;
        lock (_errorLines)
        {
            _errorLines.Enqueue(line);
            if (_errorLines.Count > ErrorLinesKept)
                _errorLines.Dequeue();
        }
    }

    private void Kill()
    {
        try
        {
            _process.Kill();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Already exited.
        }
    }

    /// <summary>Lets the process finish: closes its input, which ends it, and waits for it to exit (killed if it doesn't).</summary>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        try
        {
            _requests.Dispose();
        }
        catch (IOException)
        {
            // It has gone already.
        }
        if (!_process.WaitForExit(ExitTimeout))
            Kill();
        _process.WaitForExit();
        _responses.Dispose();
        _process.Dispose();
    }
}

/// <summary>Reading failed in a reading process, or the process stopped; <see cref="Details"/> has what it said.</summary>
public sealed class ScreenReaderException(string message, string details, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>The error as the process gave it (with its stack trace), or the end of its error output.</summary>
    public string Details { get; } = details;

    public override string ToString() => Details.Length == 0 ? base.ToString() : $"{base.ToString()}{Environment.NewLine}In the screen reading process:{Environment.NewLine}{Details}";
}

/// <summary>
/// The messages between Worklapse and a reading process, over the child's standard input and output, as the encoder's
/// (<see cref="EncoderProtocol"/>). The child starts with <see cref="Magic"/> and <see cref="Version"/>; then each
/// picture (width, height, its grayscale pixels) gets one response: <see cref="Succeeded"/> and the text, or
/// <see cref="Failed"/>, the error's message and its full text.
/// </summary>
internal static class ScreenReaderProtocol
{
    public const int Magic = 0x524F4C57; // "WLOR"
    /// <summary>Increased whenever a message changes, so a child from another build is noticed.</summary>
    public const int Version = 1;

    public const byte Succeeded = 0;
    public const byte Failed = 1;

    public static readonly Encoding Text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    public static void WriteRequest(BinaryWriter writer, byte[] gray, int width, int height)
    {
        writer.Write(width);
        writer.Write(height);
        writer.Write(gray, 0, width * height);
    }

    /// <summary>The next picture, or null at the end of the input. Its pixels go in <paramref name="buffer"/>, grown as needed.</summary>
    public static (int Width, int Height)? ReadRequest(BinaryReader reader, ref byte[] buffer)
    {
        Span<byte> header = stackalloc byte[8];
        var first = reader.BaseStream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
        if (first == 0)
            return null;
        if (first < header.Length)
            throw new EndOfStreamException();
        var width = BitConverter.ToInt32(header);
        var height = BitConverter.ToInt32(header[4..]);
        if (width <= 0 || height <= 0 || (long)width * height > Array.MaxLength)
            throw new InvalidDataException($"A {width}x{height} picture can't be read.");
        if (buffer.Length < width * height)
            buffer = new byte[width * height];
        reader.BaseStream.ReadExactly(buffer, 0, width * height);
        return (width, height);
    }
}

/// <summary>
/// The reading process itself: Worklapse started with <see cref="Argument"/>. It reads the pictures it's sent one after
/// another with <see cref="TesseractReader"/> and exits when its input closes. Below the user's programs in priority,
/// as the encoder process is. It opens no database, window or log; errors go back as responses.
/// </summary>
public static class ScreenReaderWorker
{
    public const string Argument = "--read-screens";

    /// <summary>Runs on the process's standard input and output; returns its exit code.</summary>
    [SupportedOSPlatform("linux")]
    public static int Run()
    {
        try
        {
            using var self = Process.GetCurrentProcess();
            self.PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or PlatformNotSupportedException)
        {
        }
        // Only the protocol may reach standard output.
        Console.SetOut(Console.Error);
        using var reader = new TesseractReader();
        return Run(Console.OpenStandardInput(), Console.OpenStandardOutput(), reader);
    }

    internal static int Run(Stream input, Stream output, IScreenTextReader reader)
    {
        using var writer = new BinaryWriter(output, ScreenReaderProtocol.Text, leaveOpen: true);
        using var requests = new BinaryReader(input, ScreenReaderProtocol.Text, leaveOpen: true);
        writer.Write(ScreenReaderProtocol.Magic);
        writer.Write(ScreenReaderProtocol.Version);
        writer.Flush();
        var buffer = Array.Empty<byte>();
        try
        {
            while (ScreenReaderProtocol.ReadRequest(requests, ref buffer) is var (width, height))
            {
                try
                {
                    var text = reader.Read(buffer, width, height);
                    writer.Write(ScreenReaderProtocol.Succeeded);
                    writer.Write(text);
                }
                catch (Exception ex) when (ex is not IOException)
                {
                    writer.Write(ScreenReaderProtocol.Failed);
                    writer.Write(ex.Message);
                    writer.Write(ex.ToString());
                }
                writer.Flush();
            }
        }
        catch (Exception ex) when (ex is IOException or EndOfStreamException)
        {
            // Worklapse has gone.
        }
        return 0;
    }
}
