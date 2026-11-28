using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Worklapse.App.Host;
using Worklapse.App.Theming;
using Worklapse.App.ViewModels;
using Worklapse.App.Views;
using Worklapse.Core.Diagnostics;
using Worklapse.Core.History;
using Worklapse.Core.Hosting;
using Worklapse.Core.Recording;
using Worklapse.Core.Settings;
using Worklapse.Core.Storage;
using Worklapse.Core.Suggestions;
using Worklapse.Video;

namespace Worklapse.App;

/// <summary>
/// The window process: Worklapse's windows, started by the host when one is wanted (see <see cref="HostApp"/>). It
/// connects to the host, shows what the host asks for (the main window, Settings, an error), and exits when its last
/// window closes, giving back everything the windows used. The recorder, the tray and the rest run in the host, which
/// keeps this process up to date and does what it asks (pause, quit, update).
/// </summary>
public partial class App : Application
{
    /// <summary>
    /// How long the process waits for something to show before it exits (the host asks as soon as it's connected; this
    /// is for when what it asked was lost).
    /// </summary>
    private static readonly TimeSpan NothingToShowTimeout = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan MonitorsTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CaptureTimeout = TimeSpan.FromSeconds(15);

    private SettingsStore? _settings;

    // One for the process: Day review and the Overview share its trained classifier.
    private readonly SuggestionEngine _suggestionEngine = new();
    private HostClient? _host;
    private RemotePastReading? _pastReading; // null where the host can't read screens
    private PastReadingWindow? _pastReadingWindow;
    private RecordingViewModel? _recording;
    private UpdatesViewModel? _updates;
    private MainWindow? _mainWindow;
    private WelcomeWindow? _welcomeWindow;
    private Hints? _hints;
    private IClassicDesktopStyleApplicationLifetime? _desktop;
    private ErrorWindow? _errorWindow;
    private string? _lastWindowError;
    private bool _started;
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
            _desktop = desktop;
            // The process is for its windows: it ends with the last.
            desktop.ShutdownMode = ShutdownMode.OnLastWindowClose;
            ExitOnTerminationSignals(desktop);
            // Windows signing out or shutting down: the windows close, and the host closes down by itself.
            desktop.ShutdownRequested += (_, _) => _quitting = true;
            desktop.Exit += (_, _) => _host?.Send(new Closing());
            if (desktop.Args?.Contains(WindowProcess.SettingsErrorArgument) == true)
                AskAboutSettingsFile(desktop);
            else
                Start(desktop);
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>
    /// Logging out stops the session's processes with SIGTERM; .NET's default would end this one at once, its database
    /// connections open. Closing the windows closes them.
    /// </summary>
    private void ExitOnTerminationSignals(IClassicDesktopStyleApplicationLifetime desktop)
    {
        if (OperatingSystem.IsWindows())
            return;
        foreach (var signal in new[] { PosixSignal.SIGTERM, PosixSignal.SIGINT, PosixSignal.SIGHUP })
            _signals.Add(PosixSignalRegistration.Create(signal, context =>
            {
                context.Cancel = true;
                Dispatcher.UIThread.Post(() => Exit(desktop));
            }));
    }

    /// <summary>
    /// The host couldn't read the settings file: the developer chooses between fixing it by hand (quit, exit code 1) and
    /// starting from defaults (0, once the file is set aside). The host waits for the answer.
    /// </summary>
    private static void AskAboutSettingsFile(IClassicDesktopStyleApplicationLifetime desktop)
    {
        SettingsFileException error;
        try
        {
            _ = new SettingsStore();
            desktop.Shutdown(0); // fixed meanwhile
            return;
        }
        catch (SettingsFileException ex)
        {
            error = ex;
        }
        var dialog = new SettingsErrorWindow(error);
        dialog.Closed += (_, _) => desktop.Shutdown(dialog.StartWithDefaults ? 0 : 1);
        dialog.Show();
    }

    private void Start(IClassicDesktopStyleApplicationLifetime desktop)
    {
        try
        {
            _settings = new SettingsStore();
        }
        catch (SettingsFileException ex)
        {
            Log.Error("The settings file can't be read; the windows can't open.", ex);
            desktop.Shutdown(1);
            return;
        }
        if (HostClient.Connect(HostEndpoint.SocketPath, ClientRole.Window, ConnectTimeout) is not { } host)
        {
            Log.Error("The host process didn't answer; the windows can't open.");
            desktop.Shutdown(1);
            return;
        }
        _host = host;

        var settings = _settings;
        ThemeManager.Use(settings.Current);
        settings.Changed += (_, current) => Dispatcher.UIThread.Post(() =>
        {
            ThemeManager.Use(current);
            _recording?.Refresh();
        });
        // The host reads them again (the recorder and the rest use them).
        settings.Saved += (_, _) => host.Send(new SettingsSaved());

        _hints = new Hints(settings);
        var starting = new RecordingSnapshot(new RecorderStatus(RecorderState.Starting, null, 0, null), IsPaused: false);
        _recording = new RecordingViewModel(starting, settings, paused => host.Send(new SetPaused(paused)));
        _updates = new UpdatesViewModel(() => host.Send(new UpdateNow()));
        if (host.Welcome.CanReadScreens)
            _pastReading = new RemotePastReading(command => host.Send(command));

        host.Start(message => Dispatcher.UIThread.Post(() => OnHostMessage(message)),
            () => Dispatcher.UIThread.Post(OnHostGone));
        _started = true;
        DispatcherTimer.RunOnce(() =>
        {
            if (desktop.Windows.Count == 0)
            {
                Log.Info("Nothing was asked of the window process; it exits.");
                desktop.Shutdown();
            }
        }, NothingToShowTimeout);
    }

    private void OnHostMessage(HostMessage message)
    {
        if (_quitting)
            return;
        switch (message)
        {
            case RecordingChanged changed:
                _recording!.Update(changed.Recording);
                break;
            case UpdatesChanged updates:
                _updates!.ReadyVersion = updates.ReadyVersion;
                _updates.IsUpToDate = updates.IsUpToDate;
                break;
            case PastReadingChanged reading:
                _pastReading?.Update(reading);
                break;
            case Show show:
                Show(show.What);
                break;
            case ShowError error:
                ShowError(error.Heading, error.Message, error.Explanation);
                break;
            case SettingsSaved:
                try
                {
                    _settings!.Reload();
                }
                catch (SettingsFileException ex)
                {
                    Log.Error("The settings the host saved can't be read.", ex);
                }
                break;
            case Quit:
                Exit(_desktop!);
                break;
            default:
                Log.Error($"The window process was sent a {message.GetType().Name} it has no use for.");
                break;
        }
    }

    private void Show(ShowRequest request)
    {
        switch (request)
        {
            case ShowRequest.MainWindow:
                ShowMainWindow();
                break;
            case ShowRequest.Settings:
                _ = ShowSettingsAsync();
                break;
            case ShowRequest.Start:
                ShowMainWindow(MainView.Overview);
                // The first start (or the first since an update brought it): what Worklapse records and how a day goes.
                if (!_settings!.Current.WelcomeShown)
                    ShowWelcomeAtStart();
                break;
        }
    }

    /// <summary>The host quit or crashed: nothing here works without it.</summary>
    private void OnHostGone()
    {
        if (_quitting)
            return;
        Log.Error("The host process went away; the windows close.");
        Exit(_desktop!);
    }

    /// <summary>Closes every window and exits (the host quits, or asked this process to).</summary>
    private void Exit(IClassicDesktopStyleApplicationLifetime desktop)
    {
        _quitting = true;
        desktop.Shutdown();
    }

    /// <summary>Quits Worklapse: the host closes this process first, then itself.</summary>
    private Task QuitAsync()
    {
        if (_host?.Send(new Quit()) != true)
            Exit(_desktop!); // no host to do it
        return Task.CompletedTask;
    }

    /// <summary>
    /// An exception in a window's code (a bug): logged and shown, and Worklapse carries on, since recording doesn't
    /// depend on the windows. One during startup ends the process instead (half started, it would run with no window);
    /// the log keeps it and the host reports it.
    /// </summary>
    private void OnWindowError(object? sender, DispatcherUnhandledExceptionEventArgs e)
    {
        if (!_started)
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

    /// <summary>Shows the main window, making it if it isn't open.</summary>
    private MainWindow ShowMainWindow(MainView? view = null)
    {
        if (_mainWindow is null)
        {
            var viewModel = new MainViewModel(_recording!, _updates!, CreateDayReview, () => ShowSettingsAsync(), ShowWelcomeAsync, _hints!,
                _settings!, _suggestionEngine, view ?? MainView.Overview);
            _mainWindow = new MainWindow(viewModel, _settings!, QuitAsync);
            _mainWindow.Closed += (_, _) =>
            {
                _mainWindow = null;
                // The host may say Worklapse is still running in the tray. Its memory goes when this process exits, with
                // its last window.
                if (!_quitting)
                    _host?.Send(new MainWindowClosed());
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

    /// <summary>
    /// Day review on a day (or the latest recorded), reading the history in the data folder the settings name now, with
    /// days starting when they say now.
    /// </summary>
    private DayReviewViewModel CreateDayReview(DateOnly? day)
    {
        var settings = _settings!.Current;
        var history = new HistoryStore(WorklapseDatabase.Open(settings.DataFolder), settings.DayStart);
        // The host's batch encoder (open even while paused or locked) removes the deleted video and images from disk.
        // Frames in the segments still being recorded go once those are closed and encoded.
        return new DayReviewViewModel(history, _settings, _suggestionEngine,
            result => _host?.Send(new CapturesDeleted(result.StagedSegmentsAffected)), day);
    }

    /// <summary>The settings as Settings shows them; the welcome window shows its Recording tab.</summary>
    private SettingsViewModel CreateSettingsViewModel()
    {
        var host = _host!;
        var monitors = host.Request(id => new GetMonitors(id), MonitorsTimeout) is MonitorsReply reply ? reply.Monitors : [];
        // The recording preview's captures of the primary monitor are taken by the host.
        var sampler = host.Welcome.CanPreview
            ? new PrimaryScreenSampler(() => (host.Request(id => new CapturePrimary(id), CaptureTimeout) as ScreenReply)?.Screen,
                () => host.Send(new PreviewDone()))
            : null;
        return new SettingsViewModel(_settings!, monitors, _updates!, sampler, host.Welcome.KnowsPrimaryMonitor, _pastReading, ShowPastReading);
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
        if (_mainWindow == owner)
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
        if (welcome.SetUpProjects && !_quitting)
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
    /// Collects once a dialog with a recording preview is torn down and gives the memory back to the OS, while the main
    /// window stays open. (Everything else goes back when this process exits.) Finalizers run in between, so what they
    /// release goes in the second collection; then native memory the drawing freed is handed back too (on Linux; see
    /// <see cref="NativeHeap"/>).
    /// </summary>
    private static void ReleaseMemory() => Dispatcher.UIThread.Post(() =>
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        NativeHeap.Trim();
    }, DispatcherPriority.Background);
}
