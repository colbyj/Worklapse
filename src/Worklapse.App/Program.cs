using System.Runtime.CompilerServices;
using Avalonia;
using Velopack;
using Worklapse.App.Updates;
using Worklapse.Core.Diagnostics;
using Worklapse.Core.Settings;
using Worklapse.Video;

namespace Worklapse.App;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // The batch encoder's own process (see BatchEncoder): before anything else, so it never loads the UI, takes the
        // single-instance mutex or lets Velopack install an update.
        if (args is [EncoderWorker.Argument])
            return EncoderWorker.Run();
        return RunApp(args);
    }

    // Not inlined, so the encoder process doesn't load the assemblies this refers to.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunApp(string[] args)
    {
        // The installer and updater start Worklapse.exe to run their hooks, and Velopack exits once they're done; first,
        // so they run even while another Worklapse holds the mutex. It also installs an update downloaded by a run that
        // ended without quitting. Uninstalling stops Worklapse starting at login (the Run key would name a deleted exe).
        var velopack = VelopackApp.Build();
        if (OperatingSystem.IsWindows())
            velopack.OnBeforeUninstallFastCallback(_ => LoginStartup.Disable());
        velopack.Run();

        // Two recorders would write the same database and video folders; only one instance may run.
        using var instance = new Mutex(initiallyOwned: true, $"Worklapse-{Environment.UserName}", out var isFirst);
        if (!isFirst)
            return 1;

        Log.Start(AppUpdates.CurrentVersion);
        // An exception on any other thread ends the process; the log keeps it and the next start says so. (The UI
        // thread's are caught by App.)
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Log.Crash(e.ExceptionObject as Exception ?? new Exception(e.ExceptionObject.ToString()));
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log.Error("A background task failed and nothing was waiting for it.", e.Exception);
            e.SetObserved();
        };

        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            // Software rendering on Windows unless the settings ask for the GPU: GPU rendering (ANGLE on
            // Direct3D 11) cost ~80 MB more while recording and ~450 MB more while reviewing four monitors
            // (texture copies of each frame), and kept ~200 MB after the Day review closed.
            .With(new Win32PlatformOptions
            {
                RenderingMode = UseGpuRendering() ? [Win32RenderingMode.AngleEgl, Win32RenderingMode.Software] : [Win32RenderingMode.Software],
            })
            // The same choice on Linux (X11, through XWayland on a Wayland desktop); not measured there yet.
            .With(new X11PlatformOptions
            {
                RenderingMode = UseGpuRendering() ? [X11RenderingMode.Glx, X11RenderingMode.Egl, X11RenderingMode.Software] : [X11RenderingMode.Software],
            })
            .LogToTrace();

    private static bool UseGpuRendering()
    {
        try
        {
            return new SettingsStore().Current.UseGpuRendering;
        }
        catch (SettingsFileException)
        {
            return false; // the app reports the broken file once it starts
        }
    }
}
