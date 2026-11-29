using System.Runtime.Versioning;
using Worklapse.Core.Platform;

namespace Worklapse.Video;

/// <summary>
/// Reads text with Tesseract (in worklapse_native) and the English language data shipped beside the executable
/// (tessdata/eng.traineddata, from tessdata_fast). Linux's reader: Windows has its own OCR. Each thread that reads gets
/// its own engine. Worklapse runs this in a process of its own (<see cref="ScreenReaderProcesses"/>), so its memory
/// doesn't stay with the host.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed unsafe class TesseractReader : IScreenTextReader, IDisposable
{
    public const string Language = "eng";

    /// <summary>
    /// Tesseract's page segmentation mode 11, sparse text: as much text as it can find, in no particular order. Windows
    /// spread over a screen (panels, tool bars, a terminal beside a list) read better so than as one page of columns (3):
    /// on the developer's screens 4 more of every 100 words Windows' OCR read, at about the same cost.
    /// </summary>
    public const int SparseText = 11;

    /// <summary>
    /// Screen text is small next to the print Tesseract was trained on: read half as large again, it finds 3 more of
    /// every 100 words, for about a fifth more time.
    /// </summary>
    public const int DefaultScalePercent = 150;

    /// <summary>
    /// Words Tesseract is less sure of than this (percent) are left out: mostly noise from icons, lines and pictures.
    /// What's left is about as many words as Windows' OCR reads off the same screens.
    /// </summary>
    public const int DefaultMinConfidence = 60;

    private readonly string _dataFolder;
    private readonly int _pageMode;
    private readonly int _scalePercent;
    private readonly int _minConfidence;
    private readonly ThreadLocal<Engine> _engines;

    public TesseractReader(string? dataFolder = null, int pageMode = SparseText, int scalePercent = DefaultScalePercent,
        int minConfidence = DefaultMinConfidence)
    {
        _dataFolder = dataFolder ?? DefaultDataFolder;
        _pageMode = pageMode;
        _scalePercent = scalePercent;
        _minConfidence = minConfidence;
        _engines = new ThreadLocal<Engine>(() => new Engine(_dataFolder, _pageMode), trackAllValues: true);
    }

    /// <summary>Where the language data is: tessdata beside the executable.</summary>
    public static string DefaultDataFolder => Path.Combine(AppContext.BaseDirectory, "tessdata");

    /// <summary>Whether the language data is there to read with (a build or package without it reads nothing).</summary>
    public static bool IsAvailable(string? dataFolder = null) =>
        File.Exists(Path.Combine(dataFolder ?? DefaultDataFolder, Language + ".traineddata"));

    /// <summary>Tesseract's version, as linked into worklapse_native.</summary>
    public static string Version => WorklapseNative.Utf8(WorklapseNative.OcrVersion());

    public string Read(byte[] gray, int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(gray.Length, width * height);
        var engine = _engines.Value!;
        var error = stackalloc byte[WorklapseNative.ErrorBufferLength];
        byte* text;
        fixed (byte* pixels = gray)
        {
            if (WorklapseNative.OcrRead(engine.Handle, pixels, width, height, _scalePercent, _minConfidence, out text, error) != 0)
                throw new InvalidOperationException(WorklapseNative.Utf8(error));
        }
        try
        {
            return WorklapseNative.Utf8(text);
        }
        finally
        {
            WorklapseNative.OcrFreeText(text);
        }
    }

    /// <summary>Frees every thread's engine; call it once no thread reads any more.</summary>
    public void Dispose()
    {
        foreach (var engine in _engines.Values)
            engine.Dispose();
        _engines.Dispose();
    }

    /// <summary>One thread's Tesseract, with its own copy of the language data (about 10 MB).</summary>
    private sealed class Engine : IDisposable
    {
        public Engine(string dataFolder, int pageMode)
        {
            WorklapseNative.EnsureCompatible();
            var error = stackalloc byte[WorklapseNative.ErrorBufferLength];
            Handle = WorklapseNative.OcrCreate(dataFolder, Language, pageMode, error);
            if (Handle == 0)
                throw new InvalidOperationException(WorklapseNative.Utf8(error));
        }

        public nint Handle { get; private set; }

        public void Dispose()
        {
            WorklapseNative.OcrDestroy(Handle);
            Handle = 0;
        }
    }
}
