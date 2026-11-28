using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Worklapse.App.Theming;
using Worklapse.App.Updates;
using Worklapse.App.ViewModels;
using Worklapse.App.Views;
using Worklapse.Capture.Linux;
using Worklapse.Capture.Windows;
using Worklapse.Core.Diagnostics;
using Worklapse.Core.History;
using Worklapse.Core.Platform;
using Worklapse.Core.Recording;
using Worklapse.Core.Settings;
using Worklapse.Core.Storage;
using Worklapse.Core.Suggestions;
using Worklapse.Core.Tray;
using Worklapse.Video;

namespace Worklapse.App;

public partial class App : Application
{
    private SettingsStore? _settings;

    // One for the app: Day review and the Overview share its trained classifier.
    private readonly SuggestionEngine _suggestionEngine = new();
    private PlatformServices? _platform;
    private Recorder? _recorder;
    private BackgroundScreenReading? _pastReading; // null where the platform can't read screens
    private PastReadingWindow? _pastReadingWindow;
    private volatile FrameSink? _sink; // the recorder's current one, created on its thread
    private RecordingViewModel? _recording;
    private MainWindow? _mainWindow;
    private WelcomeWindow? _welcomeWindow;
    private Hints? _hints;
    private IAppTray? _tray;
    private AppUpdates? _updates;
    private IClassicDesktopStyleApplicationLifetime? _desktop;
    private ErrorWindow? _errorWindow;
    private string? _lastWindowError;
    private bool _announceRecording; // recording started by itself at startup, and nobody has been told yet
    private bool _toldInTray;        // the "still running in the tray" notification was shown in this run
    private bool _quitting;
    private readonly List<PosixSignalRegistration> _signals = []; // kept, or they would be unregistered when collected

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        // The desktop's own UI font size: 9 pt Segoe UI on Windows (the resources' 12 px), 10 pt Noto Sans on KDE.
        if (!OperatingSystem.IsWindows())
            Resources["ControlContentThemeFontSize"] = 13.0;
        ThemeManager.Start(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        Dispatcher.UIThread.UnhandledException += OnWindowError;
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // Closing windows hides them; the app keeps recording until Quit is chosen from the tray.
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            QuitOnTerminationSignals(desktop);
            desktop.ShutdownRequested += OnShutdownRequested;
            StartOrReportSettingsError(desktop);
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>
    /// On Linux, logging out or shutting down stops Worklapse with SIGTERM (systemd runs it as a unit of the session). By
    /// default .NET exits at once, and the database was left open: its WAL not folded back in, the -wal and -shm files left
    /// behind on a data folder Windows then opens. Quitting as the tray's Quit does closes it properly; systemd waits for that.
    /// </summary>
    private void QuitOnTerminationSignals(IClassicDesktopStyleApplicationLifetime desktop)
    {
        if (OperatingSystem.IsWindows())
            return;
        foreach (var signal in new[] { PosixSignal.SIGTERM, PosixSignal.SIGINT, PosixSignal.SIGHUP })
            _signals.Add(PosixSignalRegistration.Create(signal, context =>
            {
                context.Cancel = true; // the process ends once QuitAsync shuts the app down
                Log.Info($"Quitting on {context.Signal}.");
                Dispatcher.UIThread.Post(() =>
                {
                    if (_desktop is null)
                        desktop.Shutdown(); // not started (the settings error is showing): nothing to close
                    else
                        _ = QuitAsync();
                });
            }));
    }

    /// <summary>
    /// The desktop session ending: on Windows, signing out or shutting down (WM_QUERYENDSESSION, which Avalonia turns into
    /// this). Avalonia then shuts the app
    /// down without going through <see cref="QuitAsync"/>, and Windows ends the process soon after, the database still open.
    /// So Worklapse closes down here, before saying yes: the UI thread keeps running what that waits for in the meantime.
    /// </summary>
    private void OnShutdownRequested(object? sender, ShutdownRequestedEventArgs e)
    {
        if (_quitting || _desktop is null) // QuitAsync's own Shutdown, or not started (nothing to close)
            return;
        Log.Info("Quitting as the session ends.");
        var frame = new DispatcherFrame();
        var closing = CloseDownAsync();
        closing.ContinueWith(_ => Dispatcher.UIThread.Post(() => frame.Continue = false), TaskScheduler.Default);
        Dispatcher.UIThread.PushFrame(frame);
        if (closing.Exception is { } ex)
            Log.Error("Closing down for the end of the session failed.", ex);
    }

    /// <summary>
    /// Starts recording, unless the settings file can't be read: then the developer chooses between fixing
    /// it by hand (quit) and starting from defaults, rather than Worklapse quietly recording somewhere else.
    /// </summary>
    private void StartOrReportSettingsError(IClassicDesktopStyleApplicationLifetime desktop)
    {
        SettingsStore settings;
        try
        {
            settings = new SettingsStore();
        }
        catch (SettingsFileException ex)
        {
            Log.Error("The settings file can't be read.", ex);
            var dialog = new SettingsErrorWindow(ex);
            dialog.Closed += (_, _) =>
            {
                if (dialog.StartWithDefaults)
                    StartOrReportSettingsError(desktop);
                else
                    desktop.Shutdown(1);
            };
            dialog.Show();
            return;
        }
        Start(desktop, settings);
    }

    private void Start(IClassicDesktopStyleApplicationLifetime desktop, SettingsStore settingsStore)
    {
        _settings = settingsStore;
        ThemeManager.Use(_settings.Current);
        _settings.Changed += (_, settings) => Dispatcher.UIThread.Post(() => ThemeManager.Use(settings));
        _platform = CreatePlatform();
        // A Read Past Days left running goes on now, quietly.
        if (_platform.TextReader is { } reader)
        {
            _pastReading = new BackgroundScreenReading(_settings, reader, action => Dispatcher.UIThread.Post(action));
            // Its threads' pictures and OCR engines leave hundreds of MB behind (more with many threads).
            _pastReading.Ended += (_, _) => ReleaseMemory();
        }
        _recorder = new Recorder(_settings, _platform, CreateSink);
        if (!_settings.Current.RecordAtStartup)
            _recorder.IsPaused = true;
        _announceRecording = _settings.Current.RecordAtStartup;

        _desktop = desktop;
        _hints = new Hints(_settings);
        var recording = _recording = new RecordingViewModel(_recorder, _settings);
        recording.PropertyChanged += (_, _) => UpdateTray();
        recording.PauseToggled += () => _announceRecording = false; // the developer's own doing needs no notice

        _recorder.StatusChanged += (_, s) => Dispatcher.UIThread.Post(() =>
        {
            recording.Update(s);
            AnnounceRecording(s);
        });
        _settings.Changed += (_, _) => Dispatcher.UIThread.Post(() => recording.Update(_recorder.Status));

        CreateTray();
        _updates = new AppUpdates(() => QuitAsync(restartForUpdate: true));
        _recorder.Start();
        // Started at login, it stays in the tray (the "recording" notification says it's there).
        if (desktop.Args?.Contains(LoginStartup.Argument) != true)
        {
            ShowMainWindow(MainView.Overview);
            // The first start (or the first since an update brought it): what Worklapse records and how a day goes.
            if (!_settings.Current.WelcomeShown)
                ShowWelcomeAtStart();
        }
        ReportLastCrash();
        _updates.Start();
    }

    /// <summary>The first time recording is under way after starting by itself, says so (if the settings want that).</summary>
    private void AnnounceRecording(RecorderStatus status)
    {
        if (!_announceRecording || status.State != RecorderState.Recording)
            return;
        _announceRecording = false;
        var settings = _settings!.Current;
        if (settings.NotifyWhenRecordingStarts)
            _tray?.Notify("Worklapse is recording", $"{_recording!.DetailText}, every {settings.IntervalSeconds} seconds. Pause it from the tray icon.");
    }

    /// <summary>Says so if the last run ended in a crash (the log has the details).</summary>
    private void ReportLastCrash()
    {
        if (Log.TakeCrashReport() is not { } crash)
            return;
        var recording = _settings!.Current.RecordAtStartup ? "Recording has started again." : "Worklapse started paused, as set.";
        ShowError("Worklapse closed unexpectedly", crash.Message, $"It stopped at {crash.At.LocalDateTime:yyyy-MM-dd HH:mm}. {recording}");
    }

    /// <summary>
    /// An exception in a window's code (a bug): logged and shown, and Worklapse carries on, since recording doesn't
    /// depend on the windows. One during startup ends the process instead (half started, it would run with no window
    /// or tray icon); the log keeps it and the next start reports it.
    /// </summary>
    private void OnWindowError(object? sender, DispatcherUnhandledExceptionEventArgs e)
    {
        if (_tray is null)
            return;
        e.Handled = true;
        var message = e.Exception.Message;
        // One that repeats (at every layout pass, say) is logged and shown once.
        if (_errorWindow is not null && message == _lastWindowError)
            return;
        _lastWindowError = message;
        Log.Error("Unexpected error in a window.", e.Exception);
        ShowError("Something went wrong", message, "Recording isn't affected.");
    }

    private void ShowError(string heading, string message, string explanation)
    {
        if (_errorWindow is not null)
            return; // logged; one error window at a time
        _errorWindow = new ErrorWindow(heading, message, explanation);
        _errorWindow.Closed += (_, _) => _errorWindow = null;
        _errorWindow.Show();
    }

    /// <summary>
    /// The recorder's sink, made on the recorder's thread (again after an error or a change of data folder). Its
    /// batch encoder also removes deleted captures' video and images; the main window says when it can't.
    /// </summary>
    private FrameSink CreateSink(RecordingStore store)
    {
        var settings = _settings!;
        // Encoded in a process of its own, which exits after each burst, so libaom's memory doesn't stay with the tray.
        var sink = new FrameSink(store, () => settings.Current.FrameStorage(), EncoderCommand.ThisExecutable());
        var encoder = sink.Encoder;
        // Reads the encoder's current state rather than taking it from the event, so subscribing after the
        // encoder has started (it begins working in its constructor) loses nothing.
        void Report() => Dispatcher.UIThread.Post(() =>
        {
            if (_sink != sink)
                return;
            _recording!.DeletedContentLeft = encoder.DeletedContentLeft;
            _recording.EncodingProblem = encoder.EncodingProblem;
        });
        encoder.DeletedContentLeftChanged += (_, _) => Report();
        encoder.EncodingProblemChanged += (_, _) => Report();
        // Recording allocates too little to trigger collections, so while no window is open what each burst of encodes
        // leaves behind stays committed for hours unless it is given back here.
        encoder.Idle += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            if (_sink == sink && !_quitting && _mainWindow is null)
                ReleaseMemory(afterWindow: false);
        });
        _sink = sink;
        Report();
        return sink;
    }

    /// <summary>
    /// The platform's capture services; when they can't start (a desktop Worklapse can't record on yet, KWin missing),
    /// one that records nothing and says why, so the rest of the app still works.
    /// </summary>
    private static PlatformServices CreatePlatform()
    {
        try
        {
            if (OperatingSystem.IsWindows())
                return WindowsPlatform.Create();
            if (OperatingSystem.IsLinux())
            {
                return KdePlatform.Create(LinuxIconPath());
            }
            return PlatformServices.Unavailable("Worklapse can't record on this operating system yet.");
        }
        catch (Exception ex)
        {
            Log.Error("Recording can't start on this desktop.", ex);
            return PlatformServices.Unavailable(ex.Message);
        }
    }

    /// <summary>
    /// The tray icon, which has a thread of its own (or a D-Bus connection's): its commands are run on the UI thread from
    /// here. None on other operating systems.
    /// </summary>
    private void CreateTray()
    {
        static Action OnUiThread(Action action) => () => Dispatcher.UIThread.Post(action);
        var commands = new TrayCommands(
            Show: OnUiThread(() => ShowMainWindow()),
            TogglePause: OnUiThread(() => _recording!.TogglePauseCommand.Execute(null)),
            Settings: OnUiThread(() => _ = ShowSettingsAsync()),
            Quit: OnUiThread(() => _ = QuitAsync()));
        if (OperatingSystem.IsWindows())
            _tray = new Win32Tray(commands);
        else if (OperatingSystem.IsLinux())
            _tray = new StatusNotifierTray(commands, new DesktopNotifications(LinuxIconPath()));
        UpdateTray();
    }

    /// <summary>The tray says whether Worklapse is recording, and offers to pause or resume.</summary>
    private void UpdateTray()
    {
        if (_tray is null || _recording is null)
            return;
        var badge = _recording.HasError ? TrayBadge.Error
            : _recording.IsPaused ? TrayBadge.Paused
            : _recorder!.Status.State == RecorderState.Recording ? TrayBadge.Recording
            : TrayBadge.None;
        _tray.Update(badge, _recording.TrayText, _recording.PauseText);
    }

    /// <summary>
    /// Shows the main window, making it if it was closed (closing it lets its views and their memory go; recording
    /// carries on).
    /// </summary>
    private MainWindow ShowMainWindow(MainView? view = null)
    {
        if (_mainWindow is null)
        {
            var viewModel = new MainViewModel(_recording!, _updates!, CreateDayReview, () => ShowSettingsAsync(), ShowWelcomeAsync, _hints!,
                _settings!, _suggestionEngine, view ?? MainView.Overview);
            _mainWindow = new MainWindow(viewModel, _settings!, () => QuitAsync());
            _mainWindow.Closed += (_, _) =>
            {
                _mainWindow = null;
                // Reviewing leaves a large heap behind (the views, frame buffers, the trained classifier).
                if (!_quitting)
                    _ = ForgetAndReleaseMemoryAsync();
                TellStillInTray();
            };
            _mainWindow.Show();
        }
        else if (view is { } shown)
        {
            ((MainViewModel)_mainWindow.DataContext!).View = shown;
        }
        if (_mainWindow.WindowState == WindowState.Minimized)
            _mainWindow.WindowState = WindowState.Normal;
        _mainWindow.Activate();
        return _mainWindow;
    }

    /// <summary>The picture Linux desktops show for Worklapse (its menu entry, notifications); null if it's missing.</summary>
    internal static string? LinuxIconPath()
    {
        var icon = Path.Combine(AppContext.BaseDirectory, "worklapse.png");
        return File.Exists(icon) ? icon : null;
    }

    /// <summary>
    /// Day review on a day (or the latest recorded), reading the history in the data folder the settings name now, with
    /// days starting when they say now.
    /// </summary>
    private DayReviewViewModel CreateDayReview(DateOnly? day)
    {
        var settings = _settings!.Current;
        var history = new HistoryStore(WorklapseDatabase.Open(settings.DataFolder), settings.DayStart);
        // The recorder's batch encoder (open even while paused or locked) removes the deleted video and images from
        // disk. Frames in the segments still being recorded go once those are closed and encoded.
        return new DayReviewViewModel(history, _settings, _suggestionEngine, result =>
        {
            _sink?.Encoder.RequestReclaim();
            if (result.StagedSegmentsAffected)
                _recorder!.CloseSegmentsSoon();
        }, day);
    }

    /// <summary>The settings as Settings shows them; the welcome window shows its Recording tab.</summary>
    private SettingsViewModel CreateSettingsViewModel()
    {
        var monitors = _platform!.Screen.GetMonitors();
        // The recording preview captures the primary monitor with a source of its own.
        var sampler = _platform.CreateScreenSource is { } createSource ? new PrimaryScreenSampler(createSource()) : null;
        return new SettingsViewModel(_settings!, monitors, _updates!, sampler, _platform.KnowsPrimaryMonitor, _pastReading, ShowPastReading);
    }

    private async Task ShowSettingsAsync(int tab = SettingsViewModel.RecordingTab)
    {
        // The welcome window shows settings too, and applies them as it closes: one place to change them at a time.
        if (_welcomeWindow is not null)
        {
            _welcomeWindow.Activate();
            return;
        }
        var settings = CreateSettingsViewModel();
        settings.SelectedTab = tab;
        var dialog = new SettingsWindow { DataContext = settings };
        var owner = ShowMainWindow();
        await dialog.ShowDialog(owner);
        // Projects and links may have changed (they live in the history, not the settings file).
        owner.RefreshView();
        // The recording preview held a few screens of pixels.
        ReleaseMemory();
    }

    /// <summary>
    /// The welcome window over the main window: what Worklapse does, its Recording settings and how a day goes. Seen once,
    /// it no longer opens by itself.
    /// </summary>
    private async Task ShowWelcomeAsync()
    {
        if (_welcomeWindow is not null)
        {
            _welcomeWindow.Activate();
            return;
        }
        var owner = ShowMainWindow();
        var welcome = _welcomeWindow = new WelcomeWindow(CreateSettingsViewModel(), _hints!);
        try
        {
            await welcome.ShowDialog(owner);
        }
        finally
        {
            _welcomeWindow = null;
        }
        if (!_settings!.Current.WelcomeShown)
            _settings.Save(_settings.Current with { WelcomeShown = true });
        // The recording preview held a few screens of pixels.
        ReleaseMemory();
        if (welcome.SetUpProjects)
            await ShowSettingsAsync(SettingsViewModel.ProjectsTab);
    }

    /// <summary>The welcome window at the first start; an error in it is shown, as one in any window is (async void).</summary>
    private async void ShowWelcomeAtStart() => await ShowWelcomeAsync();

    /// <summary>Shows Read Past Days' progress, making its window if it isn't open (closing it leaves the reading going).</summary>
    private void ShowPastReading()
    {
        if (_pastReading is null)
            return;
        if (_pastReadingWindow is null)
        {
            _pastReadingWindow = new PastReadingWindow { DataContext = new PastReadingViewModel(_pastReading) };
            _pastReadingWindow.Closed += (_, _) => _pastReadingWindow = null;
            _pastReadingWindow.Show();
        }
        if (_pastReadingWindow.WindowState == WindowState.Minimized)
            _pastReadingWindow.WindowState = WindowState.Normal;
        _pastReadingWindow.Activate();
    }

    /// <summary>
    /// Collects once a window is torn down (or Read Past Days ends) and gives the memory back to the OS. Otherwise the GC
    /// keeps what was left behind committed for a long time, since recording allocates too little to trigger collections.
    /// Finalizers run in between, so what they release (COM objects such as OCR engines) goes in the second collection.
    /// Then native memory the window's drawing freed is handed back too (on Linux; see <see cref="NativeHeap"/>).
    /// </summary>
    /// <param name="afterWindow">
    /// False after an encode, with no window open: nothing is left for finalizers to release, so one collection does.
    /// </param>
    private static void ReleaseMemory(bool afterWindow = true) => Dispatcher.UIThread.Post(() =>
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        if (afterWindow)
        {
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        }
        NativeHeap.Trim();
    }, DispatcherPriority.Background);

    /// <summary>
    /// Once the main window has closed: lets go of the trained classifier (nothing uses it until a window opens again),
    /// after any training under way, then gives back the memory the window and the classifier held.
    /// </summary>
    private async Task ForgetAndReleaseMemoryAsync()
    {
        try
        {
            await _suggestionEngine.ForgetAsync();
            ReleaseMemory();
        }
        catch (Exception ex)
        {
            Log.Error("Couldn't release memory after the main window closed.", ex);
        }
    }

    /// <summary>Once per run, when closing the main window leaves Worklapse running in the tray (if the settings want that).</summary>
    private void TellStillInTray()
    {
        if (_quitting || _toldInTray || !_settings!.Current.NotifyWhenInTray)
            return;
        _toldInTray = true;
        _tray?.Notify("Worklapse is still running",
            _recording!.IsPaused
                ? "Recording is paused. Open Worklapse or quit it from its tray icon."
                : "It keeps recording in the tray. Open Worklapse or quit it from its tray icon.");
    }

    /// <param name="restartForUpdate">Starts Worklapse again once the downloaded update is installed.</param>
    private async Task QuitAsync(bool restartForUpdate = false)
    {
        if (_quitting)
            return;
        await CloseDownAsync();
        // A downloaded update installs once this process has gone.
        _updates?.InstallAfterExit(restartForUpdate);
        _desktop?.Shutdown();
    }

    /// <summary>Stops recording and lets go of everything that holds the database open, then the tray icon.</summary>
    private async Task CloseDownAsync()
    {
        _quitting = true;
        _pastReadingWindow?.Close();
        _mainWindow?.Close();
        // A run under way stops here and goes on at the next start.
        _pastReading?.Dispose();
        if (_recorder is not null)
            await _recorder.DisposeAsync();
        _platform?.Dispose();
        _tray?.Dispose();
        _signals.ForEach(signal => signal.Dispose());
        Log.Info("Worklapse quit.");
    }
}
