namespace Worklapse.App;

/// <summary>Files Worklapse ships beside its executable.</summary>
internal static class AppFiles
{
    /// <summary>The picture Linux desktops show for Worklapse (its menu entry, notifications); null if it's missing.</summary>
    public static string? LinuxIconPath()
    {
        var icon = Path.Combine(AppContext.BaseDirectory, "worklapse.png");
        return File.Exists(icon) ? icon : null;
    }
}
