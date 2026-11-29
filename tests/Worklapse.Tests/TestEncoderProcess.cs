using System.Diagnostics;
using System.Runtime.CompilerServices;
using Worklapse.Video;

namespace Worklapse.Tests;

/// <summary>
/// The test executable stands in for Worklapse.exe as the encoder process and the screen reading process: started with
/// one of these arguments, it runs the encoder (or a broken one) or the reader instead of the tests. Checked in a module initializer, which runs before xunit's Main.
/// </summary>
internal static class TestEncoderProcess
{
    /// <summary>Answers the handshake, takes a job, then is killed in the middle of it.</summary>
    private const string CrashArgument = "--encode-crash";

    /// <summary>Answers the handshake, takes a job, writes its process id to the file given, and never answers.</summary>
    private const string HangArgument = "--encode-hang";

    private static string Executable => Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "Worklapse.Tests.exe" : "Worklapse.Tests");

    public static EncoderCommand Working => new(Executable, [EncoderWorker.Argument]);

    /// <summary>A screen reading process (Linux), as Worklapse starts one.</summary>
    public static EncoderCommand ScreenReader => new(Executable, [ScreenReaderWorker.Argument]);

    public static EncoderCommand Crashing => new(Executable, [CrashArgument]);

    public static EncoderCommand Hanging(string pidFile) => new(Executable, [HangArgument, pidFile]);

    [ModuleInitializer]
    internal static void RunIfStartedAsOne()
    {
        switch (Environment.GetCommandLineArgs())
        {
            case [_, EncoderWorker.Argument]:
                Environment.Exit(EncoderWorker.Run());
                break;
            case [_, ScreenReaderWorker.Argument] when OperatingSystem.IsLinux():
                Environment.Exit(ScreenReaderWorker.Run());
                break;
            case [_, CrashArgument]:
                TakeAJob();
                Console.Error.WriteLine("Unhandled exception. System.AccessViolationException: test crash");
                Process.GetCurrentProcess().Kill();
                break;
            case [_, HangArgument, var pidFile]:
                TakeAJob();
                File.WriteAllText(pidFile, Environment.ProcessId.ToString());
                Thread.Sleep(Timeout.Infinite);
                break;
        }
    }

    private static void TakeAJob()
    {
        using var output = Console.OpenStandardOutput();
        using (var writer = new BinaryWriter(output, EncoderProtocol.Text, leaveOpen: true))
        {
            writer.Write(EncoderProtocol.Magic);
            writer.Write(EncoderProtocol.Version);
        }
        Console.OpenStandardInput().ReadByte();
    }
}
