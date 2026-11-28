using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Worklapse.Capture.Windows;

/// <summary>Windows lets only the process the user just used bring a window to the front.</summary>
[SupportedOSPlatform("windows")]
public static partial class ForegroundPermission
{
    /// <summary>
    /// Passes this process's permission on to any process, until the next input: a second start of Worklapse has it (the
    /// user just started it), and the window it asks for opens in the window process.
    /// </summary>
    public static void PassOn() => AllowSetForegroundWindow(unchecked((uint)-1));

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AllowSetForegroundWindow(uint processId);
}
