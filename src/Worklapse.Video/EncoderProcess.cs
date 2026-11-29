using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Worklapse.Video;

/// <summary>
/// How to start the encoder process: an executable, and the arguments that make it one (<see cref="EncoderWorker"/>). The
/// screen reading processes are started the same way (<see cref="ScreenReaderWorker"/>).
/// </summary>
public sealed record EncoderCommand(string FileName, IReadOnlyList<string> Arguments)
{
    /// <summary>
    /// The running executable started with <paramref name="argument"/> (by default <see cref="EncoderWorker.Argument"/>):
    /// Worklapse itself (compiled ahead of time when published), or the dotnet host and the app's assembly when it runs
    /// through that (dotnet Worklapse.dll, dotnet run).
    /// </summary>
    public static EncoderCommand ThisExecutable(string argument = EncoderWorker.Argument)
    {
        var path = Environment.ProcessPath ?? throw new InvalidOperationException("The running executable is unknown.");
        return Path.GetFileNameWithoutExtension(path) == "dotnet"
            ? new EncoderCommand(path, [Environment.GetCommandLineArgs()[0], argument])
            : new EncoderCommand(path, [argument]);
    }
}

/// <summary>
/// A running encoder process, from the parent's side: it sends jobs and reads their results, one at a time (see
/// <see cref="EncoderProtocol"/>). libaom runs there, so its memory (a few hundred MB while it works, most of which a
/// long-lived process keeps) goes back to the OS when the process exits, and a crash in it ends only that process.
/// Used from one thread.
/// </summary>
internal sealed class EncoderProcess : IDisposable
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

    private EncoderProcess(Process process)
    {
        _process = process;
        _requests = new BinaryWriter(process.StandardInput.BaseStream, EncoderProtocol.Text);
        _responses = new BinaryReader(process.StandardOutput.BaseStream, EncoderProtocol.Text);
    }

    /// <summary>Starts the process and checks that it speaks this build's protocol.</summary>
    public static EncoderProcess Start(EncoderCommand command)
    {
        var info = new ProcessStartInfo(command.FileName)
        {
            UseShellExecute = false,
            // Worklapse.exe is a GUI executable, so no console is made for it anyway; this makes sure.
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in command.Arguments)
            info.ArgumentList.Add(argument);

        var process = Process.Start(info) ?? throw new InvalidOperationException($"Couldn't start {command.FileName}.");
        var child = new EncoderProcess(process);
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
            if (magic != EncoderProtocol.Magic || version != EncoderProtocol.Version)
                throw new InvalidDataException($"{command.FileName} isn't an encoder of this Worklapse version.");
        }
        catch
        {
            child.Dispose();
            throw;
        }
        return child;
    }

    /// <summary>True once the process has stopped without being told to; it can take no more jobs.</summary>
    public bool HasStopped { get; private set; }

    public List<(FramePlace Place, bool IsKey)> Run(EncodeJob job, CancellationToken cancel) =>
        Call(writer => EncoderProtocol.Write(writer, job), EncoderProtocol.ReadEncodeResult, cancel);

    public List<FramePlace> Run(RestageJob job, CancellationToken cancel) =>
        Call(writer => EncoderProtocol.Write(writer, job), EncoderProtocol.ReadRestageResult, cancel);

    /// <summary>
    /// Sends a job and waits for its result. A cancel kills the process (the job's file is left half written, for the
    /// caller to delete). Throws <see cref="EncoderProcessException"/> when the job failed in the process, or the
    /// process stopped.
    /// </summary>
    private T Call<T>(Action<BinaryWriter> request, Func<BinaryReader, T> result, CancellationToken cancel)
    {
        ObjectDisposedException.ThrowIf(_disposed || HasStopped, this);
        using (cancel.Register(Kill))
        {
            try
            {
                request(_requests);
                _requests.Flush();
                var status = _responses.ReadByte();
                if (status == EncoderProtocol.Succeeded)
                    return result(_responses);
                var (message, details) = (_responses.ReadString(), _responses.ReadString());
                throw new EncoderProcessException(message, details);
            }
            catch (Exception ex) when (ex is IOException or EndOfStreamException or ObjectDisposedException)
            {
                cancel.ThrowIfCancellationRequested();
                HasStopped = true;
                throw Stopped(ex);
            }
        }
    }

    /// <summary>What to report when the process ended (or broke its pipes) without being told to.</summary>
    private EncoderProcessException Stopped(Exception ex)
    {
        if (!_process.WaitForExit(ExitTimeout))
            Kill();
        _process.WaitForExit(); // and for the rest of its error output
        string[] lines;
        lock (_errorLines)
            lines = [.. _errorLines];
        // .NET writes an exception that ended a process as "Unhandled exception. System.…: message".
        var reason = lines.FirstOrDefault(l => l.StartsWith("Unhandled exception.", StringComparison.Ordinal))
            ?? lines.LastOrDefault(l => l.Length > 0);
        var message = $"The encoder process stopped unexpectedly (exit code {_process.ExitCode})"
            + (reason is null ? "." : $": {reason}");
        return new EncoderProcessException(message, string.Join(Environment.NewLine, lines), ex);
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

/// <summary>A job that failed in the encoder process, or the process stopping; <see cref="Details"/> has what it said.</summary>
public sealed class EncoderProcessException(string message, string details, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>The error as the process gave it (with its stack trace), or the end of its error output.</summary>
    public string Details { get; } = details;

    public override string ToString() => Details.Length == 0 ? base.ToString() : $"{base.ToString()}{Environment.NewLine}In the encoder process:{Environment.NewLine}{Details}";
}

/// <summary>
/// The encoder process itself: Worklapse started with <see cref="Argument"/>. It runs the jobs it is sent one after
/// another (<see cref="EncoderProtocol"/>) and exits when its input closes: when Worklapse has nothing more for it, or
/// has itself ended. It opens no database, window or log; errors go back as responses, and anything that ends the
/// process early goes to its error output, which Worklapse reports.
/// </summary>
public static partial class EncoderWorker
{
    public const string Argument = "--encode";

    /// <summary>Runs on the process's standard input and output; returns its exit code.</summary>
    public static int Run()
    {
        if (OperatingSystem.IsWindows())
        {
            // A crash here must not put up Windows' "stopped working" dialog; Worklapse reports it.
            SetErrorMode(SemFailCriticalErrors | SemNoGpFaultErrorBox);
        }
        try
        {
            // Below the user's programs, as the encoder thread used to be. Set before libaom starts its threads, which
            // take it over on Linux, where the niceness belongs to each thread.
            using var self = Process.GetCurrentProcess();
            self.PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or PlatformNotSupportedException)
        {
        }
        // Only the protocol may reach standard output.
        Console.SetOut(Console.Error);
        return Run(Console.OpenStandardInput(), Console.OpenStandardOutput());
    }

    /// <summary>
    /// Runs the jobs read from <paramref name="input"/>. Its end means Worklapse is done, or gone: a job under way then
    /// stops at its next frame, since nothing would read its result.
    /// </summary>
    internal static int Run(Stream input, Stream output)
    {
        using var writer = new BinaryWriter(output, EncoderProtocol.Text);
        using var reader = new BinaryReader(input, EncoderProtocol.Text);
        using var ended = new CancellationTokenSource();
        using var jobs = new System.Collections.Concurrent.BlockingCollection<object>();
        writer.Write(EncoderProtocol.Magic);
        writer.Write(EncoderProtocol.Version);
        writer.Flush();

        // Read on a thread of its own, so the end of the input is noticed during a job too.
        var reading = new Thread(() =>
        {
            try
            {
                while (EncoderProtocol.ReadRequest(reader) is { } job)
                    jobs.Add(job);
            }
            catch (Exception ex) when (ex is IOException or EndOfStreamException or InvalidDataException)
            {
            }
            finally
            {
                try
                {
                    ended.Cancel();
                    jobs.CompleteAdding();
                }
                catch (ObjectDisposedException)
                {
                    // Run has returned already (writing failed: Worklapse had gone).
                }
            }
        }) { IsBackground = true, Name = "Encoder requests" };
        reading.Start();

        try
        {
            foreach (var job in jobs.GetConsumingEnumerable())
            {
                try
                {
                    if (job is EncodeJob encode)
                        EncoderProtocol.WriteResult(writer, encode.Run(ended.Token));
                    else
                        EncoderProtocol.WriteResult(writer, ((RestageJob)job).Run(ended.Token));
                }
                catch (OperationCanceledException)
                {
                    return 0;
                }
                catch (Exception ex) when (ex is not IOException || !ended.IsCancellationRequested)
                {
                    EncoderProtocol.WriteFailure(writer, ex);
                }
                writer.Flush();
            }
        }
        catch (IOException)
        {
            // Worklapse has gone; nobody reads the results.
            return 0;
        }
        return 0;
    }

    private const uint SemFailCriticalErrors = 0x0001;
    private const uint SemNoGpFaultErrorBox = 0x0002;

    [LibraryImport("kernel32.dll")]
    private static partial uint SetErrorMode(uint mode);
}
