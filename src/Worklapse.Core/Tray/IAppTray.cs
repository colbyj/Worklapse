namespace Worklapse.Core.Tray;

/// <summary>The dot on the tray icon: whether Worklapse is recording.</summary>
public enum TrayBadge
{
    /// <summary>Not capturing, and nothing to act on: idle, locked, an excluded app, starting.</summary>
    None,
    Recording,
    Paused,
    Error,
}

/// <summary>
/// What the tray icon does. Each runs on the tray's own thread (Windows: its message loop; Linux: a D-Bus thread), so
/// they should hand the work to the app's own thread and return.
/// </summary>
/// <param name="Show">The menu's Show Worklapse, clicking the icon, and clicking a notification the tray showed.</param>
public sealed record TrayCommands(Action Show, Action TogglePause, Action Settings, Action Quit);

/// <summary>
/// The tray icon: shows whether Worklapse is recording, offers its menu, and shows desktop notifications. Has a thread
/// of its own, or works on a D-Bus connection's; its methods may be called from any thread. Neither implementation uses
/// Avalonia, so a process that never starts it can have one.
/// </summary>
public interface IAppTray : IDisposable
{
    /// <param name="pauseHeader">The menu's pause item: "Pause Recording" or "Resume Recording".</param>
    void Update(TrayBadge badge, string toolTip, string pauseHeader);

    void Notify(string title, string text);

    /// <summary>
    /// The desktop's permission to take the focus that came with the last click (Wayland's XDG activation token, which
    /// Plasma hands the tray before Activate), once: it's cleared. Null when none came, and always on Windows.
    /// </summary>
    string? TakeActivationToken();
}
