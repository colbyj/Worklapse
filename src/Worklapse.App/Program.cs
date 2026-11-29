using System.Runtime.CompilerServices;
using Avalonia;
using Velopack;
using Worklapse.App.Host;
using Worklapse.App.Updates;
using Worklapse.Capture.Windows;
using Worklapse.Core.Diagnostics;
using Worklapse.Core.Hosting;
using Worklapse.Core.Settings;
using Worklapse.Video;

namespace Worklapse.App;

/// <summary>
/// One executable, four kinds of process: the host (a normal start: the tray, the recorder, everything that runs with no
/// window; see <see cref="HostApp"/>), the window process it starts when a window is wanted (<see cref="WindowProcess.Argument"/>;
/// Avalonia runs only there), the batch encoder's process (<see cref="EncoderWorker.Argument"/>), and on Linux the screen
/// reading processes (<see cref="ScreenReaderWorker.Argument"/>).
/// </summary>
internal static class Program
{
    /// <summary>How long a second start waits for the host to answer (it may be starting itself).</summary>
    private static readonly TimeSpan LauncherTimeout = TimeSpan.FromSeconds(10);

    [STAThread]
    public static int Main(string[] args)
    {
        // The batch encoder's own process (see BatchEncoder): before anything else, so it never loads the UI, takes the
        // single-instance mutex or lets Velopack install an update.
        if (args is [EncoderWorker.Argument])
            return EncoderWorker.Run();
        // Likewise a screen reading process (see ScreenReaderProcesses; Linux only).
        if (args is [ScreenReaderWorker.Argument] && OperatingSystem.IsLinux())
            return ScreenReaderWorker.Run();
        return RunApp(args);
    }

    // Not inlined, so the encoder process doesn't load the assemblies this refers to.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunApp(string[] args)
    {
        var isWindowProcess = args is [WindowProcess.Argument, ..];

        // The installer and updater start Worklapse.exe to run their hooks, and Velopack exits once they're done; before
        // anything else runs, though after the mutex is tried, so they run even while another Worklapse holds it. In the
        // first host it also installs an update downloaded by a run that ended without quitting; never in the window
        // process or a second start, which run while a host does and would replace its files under it. Uninstalling
        // stops Worklapse starting at login (the Run key would name a deleted exe).
        var velopack = VelopackApp.Build();
        if (OperatingSystem.IsWindows())
            velopack.OnBeforeUninstallFastCallback(_ => LoginStartup.Disable());
        if (isWindowProcess)
        {
            velopack.SetAutoApplyOnStartup(false);
            velopack.Run();
            return RunWindows(args);
        }

        // Two recorders would write the same database and video folders; only one host may run. A second start asks the
        // one running for its window instead. For the user's whole login on Linux: .NET's default is the process's
        // session id, which differs between processes started by the desktop's autostart, its menu and a terminal.
        var scope = new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = OperatingSystem.IsWindows() };
        using var instance = new Mutex(initiallyOwned: true, HostEndpoint.InstanceName, scope, out var isFirst);
        if (!isFirst)
            velopack.SetAutoApplyOnStartup(false);
        velopack.Run();
        if (!isFirst)
            return args.Contains(LoginStartup.Argument) ? 1 : AskForWindow();

        StartLog(windowProcess: false);
        return HostApp.Run(args);
    }

    /// <summary>The window process: Avalonia and the windows (see <see cref="App"/>), until the last window closes.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunWindows(string[] args)
    {
        StartLog(windowProcess: true);
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    /// <summary>
    /// A second start of Worklapse while one runs: the running one shows its main window (in its window process), as the
    /// tray's Show Worklapse does. Exits at once.
    /// </summary>
    private static int AskForWindow()
    {
        // The user just started this process, so it may bring a window to the front; the window process needs that.
        if (OperatingSystem.IsWindows())
            ForegroundPermission.PassOn();
        using var host = HostClient.Connect(HostEndpoint.SocketPath, ClientRole.Launcher, LauncherTimeout);
        if (host is null)
            return 1;
        var token = Environment.GetEnvironmentVariable("XDG_ACTIVATION_TOKEN") is { Length: > 0 } wayland ? wayland
            : Environment.GetEnvironmentVariable("DESKTOP_STARTUP_ID") is { Length: > 0 } x11 ? x11
            : null;
        return host.Send(new Show(ShowRequest.MainWindow, token)) ? 0 : 1;
    }

    private static void StartLog(bool windowProcess)
    {
        if (windowProcess)
            Log.StartInWindowProcess(AppUpdates.CurrentVersion);
        else
            Log.Start(AppUpdates.CurrentVersion);
        // An exception on any other thread ends the process; the log keeps it and the next start says so. (The window
        // process's UI thread's are caught by App.)
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Log.Crash(e.ExceptionObject as Exception ?? new Exception(e.ExceptionObject.ToString()));
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log.Error("A background task failed and nothing was waiting for it.", e.Exception);
            e.SetObserved();
        };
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
            return false; // the window process is showing the broken file
        }
    }
}
