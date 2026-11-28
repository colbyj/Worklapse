using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Worklapse.App.Theming;
using Worklapse.Core.Recording;
using Worklapse.Core.Settings;

namespace Worklapse.App.ViewModels;

/// <summary>
/// Whether Worklapse is recording, for every view's status bar, the message bars under the tool bars and the rail's
/// recording button. Recording state has to be obvious wherever the developer looks. The host owns the recorder and
/// sends its state (<see cref="RecordingSnapshot"/>), which says it in the same words as the tray.
/// </summary>
public sealed partial class RecordingViewModel : ObservableObject
{
    private readonly SettingsStore _settings;
    private readonly Action<bool> _setPaused;
    private RecordingSnapshot _snapshot;

    /// <param name="setPaused">Asks the host to pause (true) or resume recording.</param>
    public RecordingViewModel(RecordingSnapshot snapshot, SettingsStore settings, Action<bool> setPaused)
    {
        _settings = settings;
        _setPaused = setPaused;
        _snapshot = snapshot;
        Update(snapshot);
    }

    /// <summary>"Recording", "Paused", "Idle"… for the status bar.</summary>
    [ObservableProperty] private string _stateText = "";

    /// <summary>What is captured, or since when nothing has been, next to the state.</summary>
    [ObservableProperty] private string _detailText = "";

    [ObservableProperty] private IBrush _dotBrush = AppBrushes.Inactive;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsDot), nameof(PauseText), nameof(RailTip))]
    private bool _isPaused;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsDot), nameof(RailTip))]
    private bool _hasError;

    /// <summary>The recording error, for the red message bar.</summary>
    [ObservableProperty] private string _errorText = "";

    /// <summary>"Nothing has been captured since 14:20.", for the paused message bar.</summary>
    [ObservableProperty] private string _pausedText = "";

    /// <summary>Why video or images of deleted captures are still on disk, if they are; see BatchEncoder.DeletedContentLeft.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DeletedContentText), nameof(HasDeletedContentLeft))]
    private string? _deletedContentLeft;

    public bool HasDeletedContentLeft => DeletedContentLeft is not null;
    public string DeletedContentText => $"Some deleted recordings are still on disk: {DeletedContentLeft}.";

    /// <summary>The last recording that couldn't be encoded and why, if one couldn't; see BatchEncoder.EncodingProblem.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EncodingProblemText), nameof(HasEncodingProblem))]
    private string? _encodingProblem;

    public bool HasEncodingProblem => EncodingProblem is not null;
    public string EncodingProblemText => $"A recording couldn't be encoded. It's kept and tried again when Worklapse next starts. {EncodingProblem}";

    /// <summary>The status bar shows a dot, except while paused (a pause sign instead).</summary>
    public bool ShowsDot => !IsPaused;

    public string PauseText => IsPaused ? "Resume Recording" : "Pause Recording";
    public string RailTip => IsPaused ? "Paused — click to resume" : HasError ? "Not recording — click to pause" : $"{StateText} — click to pause";

    /// <summary>What the host says now (or, until it does, what a pause or resume asked for will make it).</summary>
    public void Update(RecordingSnapshot snapshot)
    {
        _snapshot = snapshot;
        var status = snapshot.Status;
        IsPaused = snapshot.IsPaused;
        HasError = snapshot.HasError;
        ErrorText = status.Error ?? "Unknown error";
        PausedText = status.LastCapture is { } last
            ? $"Nothing has been captured since {last.LocalDateTime:HH:mm}."
            : "Nothing has been captured yet.";
        DeletedContentLeft = snapshot.DeletedContentLeft;
        EncodingProblem = snapshot.EncodingProblem;
        StateText = snapshot.StateText;
        DetailText = snapshot.DetailText(_settings.Current);
        DotBrush = snapshot.IsResuming ? AppBrushes.Inactive : status.State switch
        {
            RecorderState.Recording => AppBrushes.Recording,
            RecorderState.Paused => AppBrushes.Paused,
            RecorderState.Error => AppBrushes.Error,
            _ => AppBrushes.Inactive,
        };
        OnPropertyChanged(nameof(RailTip));
    }

    /// <summary>The settings changed: the words for the capture mode may have.</summary>
    public void Refresh() => Update(_snapshot);

    [RelayCommand]
    private void TogglePause()
    {
        var paused = !IsPaused;
        _setPaused(paused);
        // Shown at once; the host's word follows.
        Update(_snapshot with
        {
            IsPaused = paused,
            Status = paused ? _snapshot.Status with { State = RecorderState.Paused } : _snapshot.Status,
        });
    }
}
