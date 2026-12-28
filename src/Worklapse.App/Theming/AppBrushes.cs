using Avalonia.Media;
using Windsock;

namespace Worklapse.App.Theming;

/// <summary>
/// Brushes that code draws with or hands to views (the timeline, the status dots). <see cref="App"/>
/// recolours these same instances when the OS theme changes, so whatever holds them follows.
/// </summary>
public static class AppBrushes
{
    // What time was spent on: the same colours on every desktop (the meaning shouldn't change with the accent),
    // softer or lighter variants on dark backgrounds.
    public static SolidColorBrush OnTask { get; } = new();
    public static SolidColorBrush OffTask { get; } = new();

    /// <summary>Active time whose app or site is neither on-task nor off-task, and that isn't marked either way.</summary>
    public static SolidColorBrush Unclassified { get; } = new();

    public static SolidColorBrush Idle { get; } = new();
    public static SolidColorBrush Marked { get; } = new();
    public static SolidColorBrush NotRecorded { get; } = new();
    public static SolidColorBrush Recording { get; } = new();
    public static SolidColorBrush Inactive { get; } = new();
    public static SolidColorBrush Error { get; } = new();
    public static SolidColorBrush Paused { get; } = new();

    // Message bars under a view's tool bar (recording paused, not recording, deleted video still on disk), in the
    // colours Windows 11 gives its info bars.
    public static SolidColorBrush WarningBar { get; } = new();
    public static SolidColorBrush WarningBarFrame { get; } = new();
    public static SolidColorBrush WarningIcon { get; } = new();
    public static SolidColorBrush ErrorBar { get; } = new();
    public static SolidColorBrush ErrorBarFrame { get; } = new();
    public static SolidColorBrush ErrorIcon { get; } = new();

    // The timeline's own parts, from the desktop's palette.
    public static SolidColorBrush TimelineTrack { get; } = new();
    public static SolidColorBrush TimelineFrame { get; } = new();
    public static SolidColorBrush TimelineHourLine { get; } = new();
    public static SolidColorBrush TimelineLabel { get; } = new();
    public static SolidColorBrush MarkedFill { get; } = new();
    public static SolidColorBrush SelectionFill { get; } = new();
    public static SolidColorBrush SelectionEdge { get; } = new();

    /// <summary>Laid over the time a control in Day review's side panel doesn't reach, while it's pointed at.</summary>
    public static SolidColorBrush ReachVeil { get; } = new();

    /// <summary>Drawn under the time it does reach.</summary>
    public static SolidColorBrush ReachBar { get; } = new();

    static AppBrushes() => Apply(ThemeManager.Current);

    internal static void Apply(UiPalette palette)
    {
        var dark = palette.IsDark;
        OnTask.Color = dark ? Color.Parse("#3A91D0") : Color.Parse("#2980B9");
        OffTask.Color = Color.Parse("#F39C1F");
        Unclassified.Color = dark ? Color.Parse("#7E7596") : Color.Parse("#9A8FB0");
        Idle.Color = dark ? Color.Parse("#5C6166") : Color.Parse("#BDC3C7");
        Marked.Color = dark ? Color.Parse("#E35D6A") : Color.Parse("#DA4453");
        NotRecorded.Color = dark ? Color.Parse("#6E757C") : Color.Parse("#A0A4A8");
        Recording.Color = Marked.Color;
        Inactive.Color = NotRecorded.Color;
        Error.Color = Marked.Color;
        Paused.Color = dark ? Color.Parse("#FCE100") : Color.Parse("#9D5D00");

        WarningBar.Color = dark ? Color.Parse("#433519") : Color.Parse("#FFF4CE");
        WarningBarFrame.Color = dark ? Color.Parse("#6B5420") : Color.Parse("#E8D48A");
        WarningIcon.Color = Paused.Color;
        ErrorBar.Color = dark ? Color.Parse("#442726") : Color.Parse("#FDE7E9");
        ErrorBarFrame.Color = dark ? Color.Parse("#6E3030") : Color.Parse("#F1BBBF");
        ErrorIcon.Color = dark ? Color.Parse("#FF99A4") : Color.Parse("#C42B1C");

        TimelineTrack.Color = palette.View;
        TimelineFrame.Color = palette.Frame;
        TimelineHourLine.Color = UiPalette.Mix(palette.View, palette.Text, 0.08);
        TimelineLabel.Color = palette.SecondaryText;
        MarkedFill.Color = UiPalette.WithAlpha(Marked.Color, 56);
        SelectionFill.Color = UiPalette.WithAlpha(palette.Accent, 46);
        SelectionEdge.Color = palette.Accent;
        ReachVeil.Color = UiPalette.WithAlpha(palette.View, 190);
        ReachBar.Color = palette.Accent;
    }
}
