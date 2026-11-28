using Worklapse.Core.Settings;
using Worklapse.Core.Tray;

namespace Worklapse.Core.Recording;

/// <summary>
/// Whether Worklapse is recording, as the host knows it: the recorder's status, the pause, and what the batch encoder
/// couldn't do. The host shows it in the tray and sends it to the window process, which shows it in every view; the
/// words are worked out here so both say the same.
/// </summary>
/// <param name="DeletedContentLeft">Why video or images of deleted captures are still on disk; see BatchEncoder.DeletedContentLeft.</param>
/// <param name="EncodingProblem">The last recording that couldn't be encoded and why; see BatchEncoder.EncodingProblem.</param>
public sealed record RecordingSnapshot(RecorderStatus Status, bool IsPaused, string? DeletedContentLeft = null, string? EncodingProblem = null)
{
    public bool HasError => Status.State == RecorderState.Error;

    /// <summary>
    /// Resumed, and the recorder hasn't ticked since: it says so until it does. (Pausing changes the recorder's state at
    /// once.)
    /// </summary>
    public bool IsResuming => !IsPaused && Status.State == RecorderState.Paused;

    /// <summary>"Recording", "Paused", "Idle"… for the status bar and the tray's tooltip.</summary>
    public string StateText => IsResuming ? "Resuming" : Status.State switch
    {
        RecorderState.Starting => "Starting",
        RecorderState.Recording => "Recording",
        RecorderState.Paused => "Paused",
        RecorderState.Idle => "Idle",
        RecorderState.Locked => "Screen locked",
        RecorderState.Excluded => "Excluded",
        RecorderState.Error => "Not recording",
        _ => Status.State.ToString(),
    };

    /// <summary>What is captured, or since when nothing has been, next to the state.</summary>
    public string DetailText(WorklapseSettings settings) => IsResuming ? "" : Status.State switch
    {
        RecorderState.Starting or RecorderState.Recording => DescribeMode(settings),
        RecorderState.Paused => Status.LastCapture is { } at ? $"since {at.LocalDateTime:HH:mm}" : "",
        RecorderState.Idle => $"no input for {settings.IdleMinutes}+ minutes",
        RecorderState.Excluded => "an excluded app or site has the focus",
        _ => "",
    };

    /// <summary>The menu's pause item, in the tray and on the rail.</summary>
    public string PauseText => IsPaused ? "Resume Recording" : "Pause Recording";

    /// <summary>For the tray icon's tooltip.</summary>
    public string TrayText => $"Worklapse — {StateText}";

    public TrayBadge Badge => HasError ? TrayBadge.Error
        : IsPaused ? TrayBadge.Paused
        : Status.State == RecorderState.Recording ? TrayBadge.Recording
        : TrayBadge.None;

    private static string DescribeMode(WorklapseSettings settings) => settings.CaptureMode switch
    {
        CaptureMode.ActiveApplication => "Active application",
        CaptureMode.PrimaryMonitor => "Primary monitor",
        CaptureMode.SelectedMonitors => settings.SelectedMonitors.Count == 1 ? "1 selected monitor" : $"{settings.SelectedMonitors.Count} selected monitors",
        CaptureMode.AllMonitors => "All monitors",
        _ => settings.CaptureMode.ToString(),
    };
}
