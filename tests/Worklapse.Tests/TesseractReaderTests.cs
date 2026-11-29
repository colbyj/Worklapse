using System.Runtime.Versioning;
using System.Text;
using Worklapse.Core.Platform;
using Worklapse.Core.Suggestions;
using Worklapse.Video;

namespace Worklapse.Tests;

/// <summary>
/// Reading screens on Linux: Tesseract on a picture of screen text, in this process and in reading processes, and the
/// messages to those processes. The ones that read need Linux and the language data the build downloads (tessdata), and
/// are skipped elsewhere.
/// </summary>
[SupportedOSPlatform("linux")]
public class TesseractReaderTests
{
    /// <summary>
    /// A fixture, Fixtures/&lt;name&gt;.pgm (520x60): window-text, a line of interface text (DejaVu Sans, 13 px, dark on
    /// light); terminal-text, a command in a terminal (DejaVu Sans Mono, 13 px, light on dark).
    /// </summary>
    private static (byte[] Gray, int Width, int Height) Fixture(string name)
    {
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", name + ".pgm"));
        // "P5\n520 60\n255\n" and the pixels.
        var header = Encoding.ASCII.GetString(bytes, 0, 32).Split((char[])[' ', '\n'], 5);
        var (width, height) = (int.Parse(header[1]), int.Parse(header[2]));
        return (bytes[^(width * height)..], width, height);
    }

    private static (byte[] Gray, int Width, int Height) ScreenText() => Fixture("window-text");

    private static void SkipUnlessTesseract()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Skip("Tesseract reads screens on Linux only.");
        if (!TesseractReader.IsAvailable())
            Assert.Skip("No Tesseract language data beside the tests (tessdata/eng.traineddata).");
    }

    [Theory]
    [InlineData("window-text", new[] { "worklapse", "suggests", "projects", "from", "the", "screen" })]
    [InlineData("terminal-text", new[] { "dotnet", "test", "filter", "direct_thermal_preset" })]
    public void TesseractReadsTheWordsOnAScreen(string fixture, string[] expected)
    {
        SkipUnlessTesseract();
        var (gray, width, height) = Fixture(fixture);
        using var reader = new TesseractReader();

        Assert.Equal(expected, ScreenWords.Of(reader.Read(gray, width, height)));
    }

    [Fact]
    public void EachThreadReadsWithItsOwnEngineAndGetsTheSameWords()
    {
        SkipUnlessTesseract();
        var (gray, width, height) = ScreenText();
        using var reader = new TesseractReader();

        var texts = Enumerable.Range(0, 3).AsParallel().WithDegreeOfParallelism(3).Select(_ => reader.Read(gray, width, height)).ToList();

        Assert.All(texts, text => Assert.Equal(texts[0], text));
    }

    [Fact]
    public void ABlankPictureHasNoText()
    {
        SkipUnlessTesseract();
        using var reader = new TesseractReader();

        Assert.Equal("", reader.Read(Enumerable.Repeat((byte)240, 200 * 100).ToArray(), 200, 100).Trim());
    }

    [Fact]
    public void AReadingProcessReadsWhatThisProcessReadsAndExitsWhenIdle()
    {
        SkipUnlessTesseract();
        var (gray, width, height) = ScreenText();
        using var here = new TesseractReader();
        using var processes = new ScreenReaderProcesses(TestEncoderProcess.ScreenReader, idleExit: TimeSpan.FromMilliseconds(300));

        Assert.Equal(here.Read(gray, width, height), processes.Read(gray, width, height));
        Assert.Equal(here.Read(gray, width, height), processes.Read(gray, width, height)); // the same process, again
        Assert.Equal(1, processes.Running);

        Assert.True(SpinWait.SpinUntil(() => processes.Running == 0, TimeSpan.FromSeconds(10)));
        Assert.Equal(here.Read(gray, width, height), processes.Read(gray, width, height)); // a new one
    }

    [Fact]
    public void ReadingOnSeveralThreadsStartsAProcessForEach()
    {
        SkipUnlessTesseract();
        var (gray, width, height) = ScreenText();
        using var processes = new ScreenReaderProcesses(TestEncoderProcess.ScreenReader, idleExit: TimeSpan.FromMinutes(1));
        using var reading = new Barrier(3);

        var reads = Enumerable.Range(0, 3).Select(_ => Task.Run(() =>
        {
            reading.SignalAndWait();
            return processes.Read(gray, width, height);
        })).ToList();
        var texts = reads.Select(t => t.Result).ToList();

        Assert.All(texts, text => Assert.Equal(texts[0], text));
        Assert.InRange(processes.Running, 1, 3);
        processes.Dispose();
        Assert.Equal(0, processes.Running);
    }

    [Fact]
    public void AProcessThatIsntAReaderIsRefusedAndTheNextReadTriesAgain()
    {
        // The encoder process answers with another greeting.
        using var processes = new ScreenReaderProcesses(TestEncoderProcess.Working);

        Assert.Throws<InvalidDataException>(() => processes.Read(new byte[32 * 32], 32, 32));
        Assert.Equal(0, processes.Running);
        Assert.Throws<InvalidDataException>(() => processes.Read(new byte[32 * 32], 32, 32));
    }

    [Fact]
    public void TheWorkerAnswersEachPictureInTurnAndReportsAFailureWithoutStopping()
    {
        var reader = new ScriptedReader();
        using var requests = new MemoryStream();
        using (var writer = new BinaryWriter(requests, ScreenReaderProtocol.Text, leaveOpen: true))
        {
            ScreenReaderProtocol.WriteRequest(writer, [1, 2, 3, 4, 5, 6], 3, 2);
            ScreenReaderProtocol.WriteRequest(writer, [9], 1, 1); // the reader fails on this one
            ScreenReaderProtocol.WriteRequest(writer, [7, 8], 2, 1);
        }
        requests.Position = 0;
        using var responses = new MemoryStream();

        Assert.Equal(0, ScreenReaderWorker.Run(requests, responses, reader));

        responses.Position = 0;
        using var read = new BinaryReader(responses, ScreenReaderProtocol.Text);
        Assert.Equal(ScreenReaderProtocol.Magic, read.ReadInt32());
        Assert.Equal(ScreenReaderProtocol.Version, read.ReadInt32());
        Assert.Equal(ScreenReaderProtocol.Succeeded, read.ReadByte());
        Assert.Equal("3x2: 1 2 3 4 5 6", read.ReadString());
        Assert.Equal(ScreenReaderProtocol.Failed, read.ReadByte());
        Assert.Equal("can't read 1x1", read.ReadString());
        Assert.Contains("can't read 1x1", read.ReadString());
        Assert.Equal(ScreenReaderProtocol.Succeeded, read.ReadByte());
        Assert.Equal("2x1: 7 8", read.ReadString());
        Assert.Equal(responses.Length, responses.Position);
    }

    /// <summary>Answers with the picture's size and pixels; fails on a 1x1 picture.</summary>
    private sealed class ScriptedReader : IScreenTextReader
    {
        public string Read(byte[] gray, int width, int height) => width == 1
            ? throw new InvalidOperationException($"can't read {width}x{height}")
            : $"{width}x{height}: {string.Join(' ', gray.Take(width * height))}";
    }
}
