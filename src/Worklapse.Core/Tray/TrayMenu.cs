namespace Worklapse.Core.Tray;

/// <summary>
/// The tray icon's menu, the same on both platforms: Show Worklapse, Pause or Resume Recording, Settings…, a
/// separator, Quit Worklapse. The ids are the Windows menu's command ids and the D-Bus menu's item ids.
/// </summary>
public static class TrayMenu
{
    public const int ShowId = 1, TogglePauseId = 2, SettingsId = 3, SeparatorId = 4, QuitId = 5;

    /// <summary>One entry; a null label is a separator.</summary>
    public readonly record struct Item(int Id, string? Label)
    {
        public bool IsSeparator => Label is null;
    }

    public static IReadOnlyList<Item> Items(string pauseHeader) =>
    [
        new(ShowId, "Show Worklapse"),
        new(TogglePauseId, pauseHeader),
        new(SettingsId, "Settings…"),
        new(SeparatorId, null),
        new(QuitId, "Quit Worklapse"),
    ];

    /// <summary>Runs the command an item stands for; false for the separator or an id that isn't an item.</summary>
    public static bool Invoke(TrayCommands commands, int id)
    {
        Action? command = id switch
        {
            ShowId => commands.Show,
            TogglePauseId => commands.TogglePause,
            SettingsId => commands.Settings,
            QuitId => commands.Quit,
            _ => null,
        };
        command?.Invoke();
        return command is not null;
    }
}
