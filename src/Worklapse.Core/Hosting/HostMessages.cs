using Worklapse.Core.Platform;
using Worklapse.Core.Recording;

namespace Worklapse.Core.Hosting;

/// <summary>Who connects to the host: the window process, or a second start of Worklapse asking for the window.</summary>
public enum ClientRole : byte
{
    Window = 1,
    Launcher = 2,
}

/// <summary>What the window process is asked to show.</summary>
public enum ShowRequest : byte
{
    /// <summary>The main window, as it was if it's open (the tray's Show Worklapse, a second start).</summary>
    MainWindow = 1,

    /// <summary>Settings, over the main window.</summary>
    Settings = 2,

    /// <summary>A normal start: the main window on the Overview, and the welcome window if it hasn't been seen.</summary>
    Start = 3,
}

/// <summary>What Read Past Days is told to do from its window.</summary>
public enum PastReadingAction : byte
{
    Start = 1,
    Stop = 2,
    SetThreads = 3,
}

/// <summary>
/// A message between the host (the tray, the recorder) and the window process, or a second start. See
/// <see cref="HostProtocol"/> for how each is written.
/// </summary>
public abstract record HostMessage;

/// <summary>A reply to a request, matched to it by <see cref="RequestId"/>.</summary>
public interface IHostReply
{
    int RequestId { get; }
}

// The handshake: the client's first message, and the host's answer.

public sealed record Hello(int Version, ClientRole Role, int ProcessId) : HostMessage;

/// <param name="KnowsPrimaryMonitor">See <see cref="PlatformServices.KnowsPrimaryMonitor"/>.</param>
/// <param name="CanPreview">The host can capture the primary monitor for Settings' recording preview.</param>
/// <param name="CanReadScreens">The host has Read Past Days (the platform reads text off screens).</param>
public sealed record Welcome(int Version, int ProcessId, bool KnowsPrimaryMonitor, bool CanPreview, bool CanReadScreens) : HostMessage;

// Either way.

/// <summary>To the host from a second start (or the tray's own), and from the host to the window process.</summary>
/// <param name="ActivationToken">The desktop's permission to take the focus (Wayland's XDG activation), if one came.</param>
public sealed record Show(ShowRequest What, string? ActivationToken) : HostMessage;

/// <summary>The sender saved settings.json: the other reads it again.</summary>
public sealed record SettingsSaved : HostMessage;

/// <summary>From the window: quit Worklapse. From the host: close the windows and exit.</summary>
public sealed record Quit : HostMessage;

// From the host to the window process.

public sealed record RecordingChanged(RecordingSnapshot Recording) : HostMessage;

/// <param name="ReadyVersion">The update downloaded and waiting to be installed; null while there's none.</param>
/// <param name="IsUpToDate">The releases were read and none is newer.</param>
public sealed record UpdatesChanged(string? ReadyVersion, bool IsUpToDate) : HostMessage;

/// <summary>Read Past Days as it stands. <paramref name="State"/> is a <c>PastReadingState</c> value.</summary>
public sealed record PastReadingChanged(int State, int TrainingDone, int TrainingTotal, int Done, int Total, string? Problem, int Threads)
    : HostMessage;

public sealed record ShowError(string Heading, string Message, string Explanation) : HostMessage;

public sealed record MonitorsReply(int RequestId, IReadOnlyList<MonitorInfo> Monitors) : HostMessage, IHostReply
{
    public bool Equals(MonitorsReply? other) => other is not null && RequestId == other.RequestId && Monitors.SequenceEqual(other.Monitors);
    public override int GetHashCode() => RequestId;
}

/// <param name="Screen">Null when the screen can't be read now.</param>
public sealed record ScreenReply(int RequestId, CapturedScreen? Screen) : HostMessage, IHostReply;

// From the window process to the host.

/// <summary>The developer paused or resumed recording.</summary>
public sealed record SetPaused(bool Paused) : HostMessage;

/// <summary>Install the downloaded update now: quit, install, start again.</summary>
public sealed record UpdateNow : HostMessage;

/// <summary>Captures were deleted for good: the encoder removes their video, and closes the segments being recorded if needed.</summary>
public sealed record CapturesDeleted(bool StagedSegmentsAffected) : HostMessage;

/// <summary>The main window closed (not because Worklapse is quitting); other windows may still be open.</summary>
public sealed record MainWindowClosed : HostMessage;

/// <summary>The window process is exiting: what's asked of it from now on needs a new one.</summary>
public sealed record Closing : HostMessage;

public sealed record PastReadingCommand(PastReadingAction Action, int Threads) : HostMessage;

public sealed record GetMonitors(int RequestId) : HostMessage;

/// <summary>A capture of the primary monitor, for the recording preview.</summary>
public sealed record CapturePrimary(int RequestId) : HostMessage;

/// <summary>The recording preview closed: the host lets go of the screen source it used for it.</summary>
public sealed record PreviewDone : HostMessage;
