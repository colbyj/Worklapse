using System.Diagnostics;
using System.Runtime.InteropServices;
using Worklapse.App.Updates;
using Worklapse.Capture.Linux;
using Worklapse.Capture.Windows;
using Worklapse.Core.Diagnostics;
using Worklapse.Core.Hosting;
using Worklapse.Core.Platform;
using Worklapse.Core.Recording;
using Worklapse.Core.Settings;
using Worklapse.Core.Tray;
using Worklapse.Video;

namespace Worklapse.App.Host;

/// <summary>
/// The host: what a normal start of Worklapse runs. It owns everything that keeps running with no window open: the
/// recorder and its sink and encoder, the platform's services, the tray icon, Read Past Days, update checks and installs.
/// It never starts Avalonia. Windows are shown by the window process (<see cref="WindowProcess"/>), started when one is
/// wanted, which talks to the host over its socket (<see cref="HostServer"/>) and exits when its last window closes, so
/// what the windows used (their code, fonts, caches) goes back to the OS with it. Everything here runs on the host's
/// <see cref="CommandLoop"/>, on the main thread.
/// </summary>
internal sealed class HostApp
{
    /// <summary>How often a window process is told how far Read Past Days has got, while it runs.</summary>
    private static readonly TimeSpan PastReadingProgressEvery = TimeSpan.FromSeconds(1);

    /// <summary>How long the session's end may take to close Worklapse down (Windows waits about 5 s, then asks the user).</summary>
    private static readonly TimeSpan SessionEndTimeout = TimeSpan.FromSeconds(20);

    private readonly CommandLoop _loop = new();
    private readonly bool _startedAtLogin;
    private readonly WindowProcess _window;
    private readonly List<PosixSignalRegistration> _signals = []; // kept, or they would be unregistered when collected
    private SettingsStore _settings = null!;
    private PlatformServices _platform = null!;
    private Recorder _recorder = null!;
    private BackgroundScreenReading? _pastReading; // null where the platform can't read screens
    private volatile FrameSink? _sink;             // the recorder's current one, created on its thread
    private string? _deletedContentLeft;
    private string? _encodingProblem;
    private IAppTray? _tray;
    private AppUpdates? _updates;
    private HostServer? _server;
    private IScreenSource? _previewSource; // Settings' recording preview's, while it's open
    private Timer? _pastReadingProgress;
    private DateTimeOffset _lastWindowCrash = DateTimeOffset.MinValue;
    private bool _announceRecording; // recording started by itself at startup, and nobody has been told yet
    private bool _toldInTray;        // the "still running in the tray" notification was shown in this run
    private bool _quitting;
    private bool _restartForUpdate;

    private HostApp(bool startedAtLogin)
    {
        _startedAtLogin = startedAtLogin;
        _window = new WindowProcess(action => _loop.Post(action), OnWindowExited);
    }

    /// <summary>Runs Worklapse until it quits; returns the exit code. The caller holds the single-instance mutex.</summary>
    public static int Run(string[] args)
    {
        if (OpenSettings() is not { } settings)
            return 1;
        var host = new HostApp(args.Contains(LoginStartup.Argument));
        var started = false;
        host._loop.Post(() =>
        {
            try
            {
                host.Start(settings);
                started = true;
            }
            catch (Exception ex)
            {
                // Half started, it would run with no tray icon or no recorder: it ends, and the next start reports it.
                Log.Crash(ex);
                host._loop.Exit();
            }
        });
        host._loop.Run();
        if (!started)
            return 1;
        // After the loop: Velopack's updater waits for this process to exit, and nothing may run after it starts.
        host._updates?.InstallAfterExit(host._restartForUpdate);
        return 0;
    }

    /// <summary>
    /// The settings, unless the file can't be read: then the window process asks the developer to fix it by hand (quit,
    /// null) or start from defaults, rather than Worklapse quietly recording somewhere else.
    /// </summary>
    private static SettingsStore? OpenSettings()
    {
        while (true)
        {
            try
            {
                return new SettingsStore();
            }
            catch (SettingsFileException ex)
            {
                Log.Error("The settings file can't be read.", ex);
                if (!AskAboutSettingsFile())
                    return null;
            }
        }
    }

    /// <summary>True when the developer chose to start from defaults (the window process has set the file aside).</summary>
    private static bool AskAboutSettingsFile()
    {
        try
        {
            var executable = Environment.ProcessPath ?? throw new InvalidOperationException("The running executable is unknown.");
            var info = new ProcessStartInfo(executable) { UseShellExecute = false };
            if (Path.GetFileNameWithoutExtension(executable) == "dotnet")
                info.ArgumentList.Add(Environment.GetCommandLineArgs()[0]);
            info.ArgumentList.Add(WindowProcess.Argument);
            info.ArgumentList.Add(WindowProcess.SettingsErrorArgument);
            using var process = Process.Start(info) ?? throw new InvalidOperationException($"Couldn't start {executable}.");
            process.WaitForExit();
            return process.ExitCode == 0;
        }
        catch (Exception ex)
        {
            Log.Error("The settings file's error couldn't be shown.", ex);
            return false;
        }
    }

    private void Start(SettingsStore settings)
    {
        _settings = settings;
        _settings.Changed += (_, _) => _loop.Post(StatusChanged); // the words describe the capture mode
        _settings.Saved += (_, _) => _loop.Post(() => _window.Tell(new SettingsSaved()));
        QuitOnTerminationSignals();
        // First, so a second start that comes now finds the host.
        StartServer();

        _platform = CreatePlatform();
        // A Read Past Days left running goes on now, quietly.
        if (_platform.TextReader is { } reader)
        {
            _pastReading = new BackgroundScreenReading(_settings, reader, action => _loop.Post(action));
            _pastReading.Changed += (_, _) => SendPastReading();
            // Its threads' pictures and OCR engines leave hundreds of MB behind (more with many threads).
            _pastReading.Ended += (_, _) => ReleaseMemory(withFinalizers: true);
        }
        _recorder = new Recorder(_settings, _platform, CreateSink);
        if (!_settings.Current.RecordAtStartup)
            _recorder.IsPaused = true;
        _announceRecording = _settings.Current.RecordAtStartup;
        _recorder.StatusChanged += (_, _) => _loop.Post(StatusChanged);

        CreateTray();
        _updates = new AppUpdates(action => _loop.Post(action));
        _updates.Changed += () => _window.Tell(UpdatesMessage());
        _recorder.Start();
        // Started at login, it stays in the tray (the "recording" notification says it's there). Otherwise the main
        // window opens, with the welcome window at the first start; the click that started Worklapse may have given
        // it the focus to take.
        if (!_startedAtLogin)
            _window.Ask(new Show(ShowRequest.Start, null), TakeOwnActivationToken());
        ReportLastCrash();
        _updates.Start();
        Log.Info($"Worklapse is running (host process {Environment.ProcessId}).");
    }

    private void StartServer()
    {
        try
        {
            _server = new HostServer(HostEndpoint.SocketPath, MakeWelcome, action => _loop.Post(action),
                OnConnected, OnReceived, OnDisconnected);
        }
        catch (Exception ex)
        {
            // No window can be opened, but recording goes on; the tray's Quit still works.
            Log.Error($"The host's socket ({HostEndpoint.SocketPath}) couldn't be opened; Worklapse's windows can't be shown.", ex);
        }
    }

    /// <summary>Made on the connection's thread when a client says hello.</summary>
    private Welcome MakeWelcome() => new(HostProtocol.Version, Environment.ProcessId,
        KnowsPrimaryMonitor: _platform?.KnowsPrimaryMonitor ?? true,
        CanPreview: _platform?.CreateScreenSource is not null,
        CanReadScreens: _pastReading is not null);

    /// <summary>The token a Wayland launcher gave this process for its first window; the window process gets it.</summary>
    private static string? TakeOwnActivationToken()
    {
        var token = Environment.GetEnvironmentVariable("XDG_ACTIVATION_TOKEN") is { Length: > 0 } wayland ? wayland
            : Environment.GetEnvironmentVariable("DESKTOP_STARTUP_ID") is { Length: > 0 } x11 ? x11
            : null;
        Environment.SetEnvironmentVariable("XDG_ACTIVATION_TOKEN", null);
        Environment.SetEnvironmentVariable("DESKTOP_STARTUP_ID", null);
        return token;
    }

    /// <summary>
    /// On Linux, logging out or shutting down stops Worklapse with SIGTERM (systemd runs it as a unit of the session). By
    /// default .NET exits at once, and the database was left open: its WAL not folded back in, the -wal and -shm files
    /// left behind on a data folder Windows then opens. Quitting as the tray's Quit does closes it properly; systemd waits
    /// for that.
    /// </summary>
    private void QuitOnTerminationSignals()
    {
        if (OperatingSystem.IsWindows())
            return;
        foreach (var signal in new[] { PosixSignal.SIGTERM, PosixSignal.SIGINT, PosixSignal.SIGHUP })
            _signals.Add(PosixSignalRegistration.Create(signal, context =>
            {
                context.Cancel = true; // the process ends once QuitAsync has closed everything
                Log.Info($"Quitting on {context.Signal}.");
                _loop.Post(() => _ = QuitAsync());
            }));
    }

    /// <summary>
    /// Windows signing out or shutting down, on the tray's thread: Worklapse closes down before the session may end, or
    /// Windows would end the process with the database still open. (Without a window of its own, the host hears of it
    /// through the tray's hidden window.)
    /// </summary>
    private void OnSessionEnding()
    {
        Log.Info("Quitting as the session ends.");
        var closed = _loop.InvokeAsync(() => QuitAsync(endingSession: true));
        try
        {
            if (!closed.Wait(SessionEndTimeout))
                Log.Error("Closing down for the end of the session took too long.");
        }
        catch (AggregateException ex)
        {
            Log.Error("Closing down for the end of the session failed.", ex);
        }
    }

    /// <summary>
    /// The recorder's sink, made on the recorder's thread (again after an error or a change of data folder). Its
    /// batch encoder also removes deleted captures' video and images; the main window says when it can't.
    /// </summary>
    private FrameSink CreateSink(Core.Storage.RecordingStore store)
    {
        var settings = _settings;
        // Encoded in a process of its own, which exits after each burst, so libaom's memory doesn't stay with the host.
        var sink = new FrameSink(store, () => settings.Current.FrameStorage(), EncoderCommand.ThisExecutable());
        var encoder = sink.Encoder;
        // Reads the encoder's current state rather than taking it from the event, so subscribing after the
        // encoder has started (it begins working in its constructor) loses nothing.
        void Report() => _loop.Post(() =>
        {
            if (_sink != sink)
                return;
            (_deletedContentLeft, _encodingProblem) = (encoder.DeletedContentLeft, encoder.EncodingProblem);
            StatusChanged();
        });
        encoder.DeletedContentLeftChanged += (_, _) => Report();
        encoder.EncodingProblemChanged += (_, _) => Report();
        // Recording allocates too little to trigger collections, so what each burst of encodes leaves behind would stay
        // committed for hours unless it is given back here.
        encoder.Idle += (_, _) => _loop.Post(() =>
        {
            if (_sink == sink && !_quitting)
                ReleaseMemory(withFinalizers: false);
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
                // Text is read with Tesseract, in processes of their own (Worklapse.Video), when the language data is there.
                return KdePlatform.Create(AppFiles.LinuxIconPath()) with { TextReader = ScreenReaderProcesses.ForThisExecutable() };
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
    /// The tray icon, which has a thread of its own (or a D-Bus connection's): its commands are run on the loop from
    /// here. None on other operating systems.
    /// </summary>
    private void CreateTray()
    {
        // The token is taken on the tray's thread, as the click it came with is handled.
        Action Showing(ShowRequest request) => () =>
        {
            var token = _tray?.TakeActivationToken();
            _loop.Post(() => ShowWindow(request, token));
        };
        var commands = new TrayCommands(
            Show: Showing(ShowRequest.MainWindow),
            TogglePause: () => _loop.Post(() => SetPaused(!_recorder.IsPaused)),
            Settings: Showing(ShowRequest.Settings),
            Quit: () => _loop.Post(() => _ = QuitAsync()));
        if (OperatingSystem.IsWindows())
            _tray = new Win32Tray(commands, OnSessionEnding);
        else if (OperatingSystem.IsLinux())
            _tray = new StatusNotifierTray(commands, new DesktopNotifications(AppFiles.LinuxIconPath()));
        StatusChanged();
    }

    private RecordingSnapshot Snapshot() =>
        new(_recorder.Status, _recorder.IsPaused, _deletedContentLeft, _encodingProblem);

    /// <summary>The recorder, the encoder or the settings changed: the tray and the windows say so.</summary>
    private void StatusChanged()
    {
        if (_recorder is null)
            return;
        var snapshot = Snapshot();
        _tray?.Update(snapshot.Badge, snapshot.TrayText, snapshot.PauseText);
        _window.Tell(new RecordingChanged(snapshot));
        AnnounceRecording(snapshot);
    }

    /// <summary>The developer paused or resumed, from the tray or a window.</summary>
    private void SetPaused(bool paused)
    {
        _recorder.IsPaused = paused;
        _announceRecording = false; // the developer's own doing needs no notice
        StatusChanged();
    }

    /// <summary>The first time recording is under way after starting by itself, says so (if the settings want that).</summary>
    private void AnnounceRecording(RecordingSnapshot snapshot)
    {
        if (!_announceRecording || snapshot.Status.State != RecorderState.Recording)
            return;
        _announceRecording = false;
        var settings = _settings.Current;
        if (settings.NotifyWhenRecordingStarts)
            _tray?.Notify("Worklapse is recording", $"{snapshot.DetailText(settings)}, every {settings.IntervalSeconds} seconds. Pause it from the tray icon.");
    }

    /// <summary>Says so if the last run ended in a crash (the log has the details).</summary>
    private void ReportLastCrash()
    {
        if (Log.TakeCrashReport() is not { } crash)
            return;
        var recording = _settings.Current.RecordAtStartup ? "Recording has started again." : "Worklapse started paused, as set.";
        ShowError("Worklapse closed unexpectedly", crash.Message, $"It stopped at {crash.At.LocalDateTime:yyyy-MM-dd HH:mm}. {recording}");
    }

    private void ShowError(string heading, string message, string explanation)
    {
        if (!_quitting)
            _window.Ask(new ShowError(heading, message, explanation));
    }

    private void ShowWindow(ShowRequest request, string? activationToken)
    {
        if (!_quitting)
            _window.Ask(new Show(request, activationToken), activationToken);
    }

    /// <summary>
    /// The window process exited. Its windows' memory went with it. One that crashed (an exception on another thread
    /// than its UI thread) left a crash report: recording goes on, and it's shown as the whole app's was, unless the window
    /// that showed the last one crashed as well.
    /// </summary>
    private void OnWindowExited(int exitCode)
    {
        StopPastReadingProgress();
        ReleasePreview();
        if (exitCode == 0 || _quitting)
            return;
        Log.Error($"The window process stopped unexpectedly (exit code {exitCode}); recording goes on.");
        if (Log.TakeCrashReport() is not { } crash)
            return;
        var now = DateTimeOffset.Now;
        var again = now - _lastWindowCrash < TimeSpan.FromMinutes(1);
        _lastWindowCrash = now;
        if (!again)
            ShowError("Worklapse's window closed unexpectedly", crash.Message, "Recording isn't affected.");
    }

    private void OnConnected(HostPeer peer)
    {
        if (peer.Role != ClientRole.Window)
            return; // a second start: its Show follows
        if (_quitting || !_window.Accept(peer, Greet))
            return;
        StopPastReadingProgress();
        if (_pastReading is not null)
            _pastReadingProgress = new Timer(_ => _loop.Post(SendPastReadingProgress), null, PastReadingProgressEvery, PastReadingProgressEvery);
    }

    /// <summary>A new window process is told where things stand before anything is asked of it.</summary>
    private void Greet(HostPeer peer)
    {
        peer.Send(new RecordingChanged(Snapshot()));
        peer.Send(UpdatesMessage());
        if (_pastReading is not null)
            peer.Send(PastReadingMessage(_pastReading));
    }

    private void OnDisconnected(HostPeer peer)
    {
        if (peer.Role == ClientRole.Window)
            _window.Closing(peer);
    }

    private void OnReceived(HostPeer peer, HostMessage message)
    {
        switch (message)
        {
            case Show show when peer.Role == ClientRole.Launcher:
                // A second start asking for the window; it has nothing more to say.
                ShowWindow(show.What, show.ActivationToken);
                peer.Close();
                break;
            case SetPaused pause:
                SetPaused(pause.Paused);
                break;
            case Quit:
                _ = QuitAsync();
                break;
            case UpdateNow:
                _ = QuitAsync(restartForUpdate: true);
                break;
            case SettingsSaved:
                ReloadSettings();
                break;
            case CapturesDeleted deleted:
                // The recorder's batch encoder (open even while paused or locked) removes the deleted video and images
                // from disk. Frames in the segments still being recorded go once those are closed and encoded.
                _sink?.Encoder.RequestReclaim();
                if (deleted.StagedSegmentsAffected)
                    _recorder.CloseSegmentsSoon();
                break;
            case MainWindowClosed:
                TellStillInTray();
                break;
            case Closing:
                _window.Closing(peer);
                break;
            case PastReadingCommand command when _pastReading is { } reading:
                switch (command.Action)
                {
                    case PastReadingAction.Start:
                        reading.Start();
                        break;
                    case PastReadingAction.Stop:
                        reading.Stop();
                        break;
                    case PastReadingAction.SetThreads:
                        reading.SetThreads(command.Threads);
                        break;
                }
                break;
            case GetMonitors request:
                peer.Send(new MonitorsReply(request.RequestId, _platform.Screen.GetMonitors()));
                break;
            case CapturePrimary request:
                // A source of its own: the recorder's reuses its buffer for every capture, on the recorder's thread.
                _previewSource ??= _platform.CreateScreenSource?.Invoke();
                peer.Send(new ScreenReply(request.RequestId, _previewSource is { } source ? CapturedScreen.OfPrimary(source) : null));
                break;
            case PreviewDone:
                ReleasePreview();
                break;
            default:
                Log.Error($"The host was sent a {message.GetType().Name} it has no use for.");
                break;
        }
    }

    /// <summary>The window process saved the settings: the recorder and the rest read them from here on.</summary>
    private void ReloadSettings()
    {
        try
        {
            _settings.Reload();
        }
        catch (SettingsFileException ex)
        {
            Log.Error("The settings the window saved can't be read; recording goes on with the ones before.", ex);
        }
    }

    /// <summary>The recording preview held a few screens of pixels, and on Linux a screen source of its own.</summary>
    private void ReleasePreview()
    {
        if (_previewSource is null)
            return;
        _previewSource.Dispose();
        _previewSource = null;
        ReleaseMemory(withFinalizers: false);
    }

    private UpdatesChanged UpdatesMessage() => new(_updates?.ReadyVersion, _updates?.IsUpToDate ?? false);

    private static PastReadingChanged PastReadingMessage(BackgroundScreenReading reading)
    {
        var progress = reading.Progress;
        return new PastReadingChanged((int)reading.State, progress.TrainingDone, progress.TrainingTotal, progress.Done, progress.Total,
            reading.Problem, reading.Threads);
    }

    private void SendPastReading()
    {
        if (_pastReading is not null)
            _window.Tell(PastReadingMessage(_pastReading));
    }

    private void SendPastReadingProgress()
    {
        if (_pastReading is { State: PastReadingState.Running })
            SendPastReading();
    }

    private void StopPastReadingProgress()
    {
        _pastReadingProgress?.Dispose();
        _pastReadingProgress = null;
    }

    /// <summary>Once per run, when closing the main window leaves Worklapse running in the tray (if the settings want that).</summary>
    private void TellStillInTray()
    {
        if (_quitting || _toldInTray || !_settings.Current.NotifyWhenInTray)
            return;
        _toldInTray = true;
        _tray?.Notify("Worklapse is still running",
            _recorder.IsPaused
                ? "Recording is paused. Open Worklapse or quit it from its tray icon."
                : "It keeps recording in the tray. Open Worklapse or quit it from its tray icon.");
    }

    /// <summary>
    /// Collects and gives the memory back to the OS: recording allocates too little to trigger collections, so the GC
    /// would keep what an encode, the recording preview or Read Past Days left behind committed for a long time. Then
    /// native memory freed meanwhile is handed back too (on Linux; see <see cref="NativeHeap"/>). Posted, so a burst of
    /// encodes or the moment's other work goes first.
    /// </summary>
    /// <param name="withFinalizers">
    /// Collects again after the finalizers have run, for what they release (COM objects such as OCR engines).
    /// </param>
    private void ReleaseMemory(bool withFinalizers) => _loop.Post(() =>
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        if (withFinalizers)
        {
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        }
        NativeHeap.Trim();
    });

    /// <summary>
    /// Closes the window process (it closes its windows), then stops recording and lets go of everything that holds the
    /// database open, then the tray icon; the loop then ends, and with it the process.
    /// </summary>
    /// <param name="restartForUpdate">Starts Worklapse again once the downloaded update is installed.</param>
    /// <param name="endingSession">Leaves the tray alone: its thread is waiting for this (see <see cref="OnSessionEnding"/>).</param>
    private async Task QuitAsync(bool restartForUpdate = false, bool endingSession = false)
    {
        if (_quitting)
            return;
        _quitting = true;
        _restartForUpdate = restartForUpdate;
        await _window.CloseAsync();
        StopPastReadingProgress();
        ReleasePreview();
        _server?.Dispose();
        // A run under way stops here and goes on at the next start.
        _pastReading?.Dispose();
        await _recorder.DisposeAsync();
        _platform.Dispose();
        _updates?.Dispose();
        if (!endingSession)
            _tray?.Dispose();
        _signals.ForEach(signal => signal.Dispose());
        Log.Info("Worklapse quit.");
        _loop.Exit();
    }
}
