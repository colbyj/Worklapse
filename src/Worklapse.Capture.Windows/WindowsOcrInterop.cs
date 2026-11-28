using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace Worklapse.Capture.Windows;

// The few parts of Windows' OCR (Windows.Media.Ocr, a WinRT API) that reading a picture needs, called through COM as
// UiAutomationInterop.cs calls UI Automation (source-generated COM, which works compiled ahead of time): reaching WinRT
// the usual way needs a Windows-only target framework, which moves the build to another folder. Interface IDs and
// method order are from the Windows SDK headers (windows.media.ocr.h, windows.graphics.imaging.h,
// windows.security.cryptography.h, windows.foundation.h).
//
// WinRT interfaces derive from IInspectable, so each starts with its three methods (placeholders here, never called)
// before its own; delegates derive from IUnknown alone. COM vtables are positional: every method up to the last one
// used is declared, in order.

[GeneratedComInterface, Guid(Iid)]
internal partial interface IOcrEngineStatics
{
    public const string Iid = "5bffa85a-3384-3540-9940-699120d428a8";

    void GetIids();
    void GetRuntimeClassName();
    void GetTrustLevel();

    uint GetMaxImageDimension();
    void GetAvailableRecognizerLanguages();
    void IsLanguageSupported();
    void TryCreateFromLanguage();

    /// <summary>An engine for the first of the user's languages that can be read, or null when none can.</summary>
    IOcrEngine? TryCreateFromUserProfileLanguages();
}

[GeneratedComInterface, Guid("5a14bc41-5b76-3140-b680-8825562683ac")]
internal partial interface IOcrEngine
{
    void GetIids();
    void GetRuntimeClassName();
    void GetTrustLevel();

    IOcrResultOperation RecognizeAsync(ISoftwareBitmap bitmap);
}

/// <summary>IAsyncOperation&lt;OcrResult&gt;: the reading of one picture, under way.</summary>
[GeneratedComInterface, Guid("c7d7118e-ae36-59c0-ac76-7badee711c8b")]
internal partial interface IOcrResultOperation
{
    void GetIids();
    void GetRuntimeClassName();
    void GetTrustLevel();

    /// <summary>Called once the reading ends; at once if it already has.</summary>
    void SetCompleted(IOcrResultCompletedHandler handler);

    void GetCompleted();

    /// <summary>The result; throws the reading's error if it failed.</summary>
    IOcrResult GetResults();
}

/// <summary>AsyncOperationCompletedHandler&lt;OcrResult&gt;, implemented here (a delegate: IUnknown only).</summary>
[GeneratedComInterface, Guid("989c1371-444a-5e7e-b197-9eaaf9d2829a")]
internal partial interface IOcrResultCompletedHandler
{
    /// <summary>The operation is passed as a bare pointer: it's already in hand, so no wrapper is made for it.</summary>
    void Invoke(nint operation, int status);
}

/// <summary>
/// Marks an object as callable from any thread, so Windows calls the handler directly rather than through the
/// apartment it was given in (the built-in COM interop's objects said so too).
/// </summary>
[GeneratedComInterface, Guid("94ea2b94-e9cc-49e0-c0ff-ee64ca8f5b90")]
internal partial interface IAgileObject;

[GeneratedComInterface, Guid("9bd235b2-175b-3d6a-92e2-388c206e2f63")]
internal partial interface IOcrResult
{
    void GetIids();
    void GetRuntimeClassName();
    void GetTrustLevel();

    void GetLines();
    void GetTextAngle();

    /// <summary>All the text read, as an HSTRING the caller deletes.</summary>
    nint GetText();
}

[GeneratedComInterface, Guid(Iid)]
internal partial interface ISoftwareBitmapStatics
{
    public const string Iid = "df0385db-672f-4a9d-806e-c2442f343e86";

    void GetIids();
    void GetRuntimeClassName();
    void GetTrustLevel();

    void Copy();
    void Convert();
    void ConvertWithAlpha();
    ISoftwareBitmap CreateCopyFromBuffer(IBuffer source, int format, int width, int height);
}

[GeneratedComInterface, Guid("689e0708-7eef-483f-963f-da938818e073")]
internal partial interface ISoftwareBitmap;

[GeneratedComInterface, Guid(Iid)]
internal unsafe partial interface ICryptographicBufferStatics
{
    public const string Iid = "320b7e22-3cb0-4cdf-8663-1d28910065eb";

    void GetIids();
    void GetRuntimeClassName();
    void GetTrustLevel();

    void Compare();
    void GenerateRandom();
    void GenerateRandomNumber();

    /// <summary>A WinRT buffer holding a copy of the bytes.</summary>
    IBuffer CreateFromByteArray(uint length, byte* value);
}

[GeneratedComInterface, Guid("905a0fe0-bc53-11df-8c49-001e4fc686da")]
internal partial interface IBuffer;

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal static partial class WinRT
{
    public const string OcrEngineClass = "Windows.Media.Ocr.OcrEngine";
    public const string SoftwareBitmapClass = "Windows.Graphics.Imaging.SoftwareBitmap";
    public const string CryptographicBufferClass = "Windows.Security.Cryptography.CryptographicBuffer";

    /// <summary>BitmapPixelFormat.Gray8: one byte per pixel.</summary>
    public const int Gray8PixelFormat = 62;

    private const int InitMultithreaded = 1;
    private const int ChangedMode = unchecked((int)0x80010106);   // RPC_E_CHANGED_MODE: the thread is already in an STA

    /// <summary>The activation factory (the statics) of a WinRT class, as the interface asked for (its IID).</summary>
    public static unsafe T Factory<T>(string className, string iid) where T : class
    {
        var classId = CreateString(className);
        try
        {
            Marshal.ThrowExceptionForHR(RoGetActivationFactory(classId, new Guid(iid), out var factory));
            try
            {
                return ComInterfaceMarshaller<T>.ConvertToManaged((void*)factory)!;
            }
            finally
            {
                Marshal.Release(factory);
            }
        }
        finally
        {
            WindowsDeleteString(classId);
        }
    }

    /// <summary>
    /// Readies the calling thread for WinRT: the multithreaded apartment, unless it's in a single-threaded one already
    /// (the UI thread), which works too.
    /// </summary>
    public static void InitializeThread()
    {
        var result = RoInitialize(InitMultithreaded);
        if (result != ChangedMode)
            Marshal.ThrowExceptionForHR(result);
    }

    /// <summary>An HSTRING's text, deleting the HSTRING.</summary>
    public static unsafe string TakeString(nint hstring)
    {
        try
        {
            var chars = WindowsGetStringRawBuffer(hstring, out var length);
            return new string(chars, 0, (int)length);
        }
        finally
        {
            WindowsDeleteString(hstring);
        }
    }

    private static nint CreateString(string text)
    {
        Marshal.ThrowExceptionForHR(WindowsCreateString(text, (uint)text.Length, out var hstring));
        return hstring;
    }

    [LibraryImport("combase.dll")]
    private static partial int RoInitialize(int initType);

    [LibraryImport("combase.dll")]
    private static partial int RoGetActivationFactory(nint activatableClassId, in Guid iid, out nint factory);

    [LibraryImport("combase.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int WindowsCreateString(string sourceString, uint length, out nint hstring);

    [LibraryImport("combase.dll")]
    private static partial int WindowsDeleteString(nint hstring);

    [LibraryImport("combase.dll")]
    private static unsafe partial char* WindowsGetStringRawBuffer(nint hstring, out uint length);
}
