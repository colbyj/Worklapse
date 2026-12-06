using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Worklapse.App.Controls;
using Worklapse.App.Playback;
using Worklapse.App.ViewModels;
using Worklapse.Core.Diagnostics;
using Worklapse.Core.History;
using Worklapse.Core.Storage;
using Worklapse.Video;
using PixelRect = Worklapse.Core.Platform.PixelRect;

namespace Worklapse.App.Views;

/// <summary>
/// Day review inside the main window: the day's timeline, the picture of the current capture, and playback. The
/// main window forwards keys to it while it's shown, and calls <see cref="Close"/> when letting it go.
/// </summary>
public partial class DayReviewView : UserControl
{
    private readonly DayReviewViewModel _viewModel;
    private readonly DayReviewMenus _menus = null!;
    private readonly FrameRenderer _renderer = null!;
    private readonly Dictionary<long, WriteableBitmap> _bitmaps = [];
    private int _requestVersion;
    private PlannedFrame? _plan;
    private (IReadOnlyList<FrameTile> Tiles, PixelRect? Focus) _shown = ([], null);
    private bool _updatingBars;
    private bool _updatingTimelineBar;
    private DateOnly? _timelineDay;            // the day the timeline's zoom is for
    private FrameRef? _reloadedFor;
    private bool _closed;
    private (double X, double Width)? _resizingFrom;   // where a drag of the panel's edge started
    private double _exportLabelWidth;                  // what showing the Export buttons' labels adds to the tool bar
    private double _reviewHeight = 320;                // Review's height while open, set by its splitter

    /// <summary>The gap between a tool button's icon and label (Breeze.axaml).</summary>
    private const double ToolButtonSpacing = 5;

    // Needed by the XAML loader; the app always uses the other constructor.
    public DayReviewView() : this(null!, null!, null!, null!) { }

    public DayReviewView(DayReviewViewModel viewModel, string dataFolder, RecordingViewModel recording, Hint hint)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        if (viewModel is null)
            return; // designer
        Messages.DataContext = recording;
        Tip.DataContext = hint;
        Indicator.DataContext = recording;

        Timeline.Clicked += viewModel.Click;
        Timeline.Dragged += viewModel.DragSelect;
        Timeline.EdgeDragged += viewModel.DragEdge;
        Timeline.DoubleClicked += viewModel.DoubleClick;
        Timeline.ShownChanged += UpdateTimelineBar;
        // The zoomed strip moves only the playhead, but its selection's edges drag as the timeline's do.
        ZoomStrip.Clicked += (seconds, _) => viewModel.Seek(seconds);
        ZoomStrip.Dragged += (_, seconds, _) => viewModel.Seek(seconds);
        ZoomStrip.EdgeDragged += viewModel.DragEdge;
        TimelineBar.Margin = new Thickness(TimelineControl.Gutter, 0, 0, TimelineBar.Margin.Bottom);
        TimelineBar.ValueChanged += (_, _) =>
        {
            if (!_updatingTimelineBar)
                Timeline.ScrollTo(Timeline.ViewStart + TimelineBar.Value);
        };
        Frames.ViewChanged += UpdateView;
        ToolBarPanel.SizeChanged += (_, _) => FitToolBar();
        ViewTools.SizeChanged += (_, _) => FitToolBar();
        HorizontalBar.ValueChanged += (_, _) => OnBarScrolled();
        VerticalBar.ValueChanged += (_, _) => OnBarScrolled();
        _menus = new DayReviewMenus(viewModel, Timeline);
        DayReviewMenus.FillWhenOpening((MenuFlyout)MonitorButton.Flyout!, _menus.MonitorItems);
        DayReviewMenus.FillWhenOpening((MenuFlyout)SetProjectButton.Flyout!, _menus.SetProjectButtonItems);
        DayCalendar.AddHandler(PointerReleasedEvent, OnDayCalendarPointerReleased, handledEventsToo: true);
        DayCalendar.AddHandler(KeyDownEvent, OnDayCalendarKeyDown, RoutingStrategies.Tunnel);

        Frames.ContextMenu = _menus.ClassificationMenu(forSelection: false);
        Timeline.ContextMenu = _menus.ClassificationMenu(forSelection: true);

        _renderer = new FrameRenderer(dataFolder);
        _renderer.Rendered += result => Dispatcher.UIThread.Post(() => ShowFrames(result));

        viewModel.TimelineChanged += UpdateTimeline;
        viewModel.FrameChanged += RequestFrames;
        viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(DayReviewViewModel.SelectedMonitor) or nameof(DayReviewViewModel.FocusOnApplication))
                UpdateView();
            else if (e.PropertyName is nameof(DayReviewViewModel.IsReviewOpen))
                ShowReview();
            else if (e.PropertyName is nameof(DayReviewViewModel.StripLength))
                ZoomStrip.FollowPlayhead(viewModel.StripLength);
            else if (e.PropertyName is nameof(DayReviewViewModel.PanelTab))
                Dispatcher.UIThread.Post(ScrollToPlayheadSegment, DispatcherPriority.Loaded);
        };
        viewModel.PlayheadSegmentChanged += OnPlayheadSegmentChanged;

        UpdateTimeline();
        RequestFrames();
        UpdateView();
    }

    /// <summary>Lets go of the renderer and the pictures; the view model is the main window's to dispose.</summary>
    public void Close()
    {
        if (_viewModel is null || _closed)
            return;
        _closed = true;
        _viewModel.TimelineChanged -= UpdateTimeline;
        _viewModel.FrameChanged -= RequestFrames;
        _viewModel.PlayheadSegmentChanged -= OnPlayheadSegmentChanged;
        _renderer.Dispose();

        // The bitmaps hold a full-size copy of each monitor; don't leave them to the finalizer.
        _plan = null;
        _shown = ([], null);
        Frames.SetContent([], null);
        foreach (var bitmap in _bitmaps.Values)
            bitmap.Dispose();
        _bitmaps.Clear();
    }

    /// <summary>
    /// F5 refreshes; Ctrl+Z undoes the last edit and arrow keys step through frames wherever the focus is, except in
    /// text, open lists and the day calendar.
    /// </summary>
    public void HandleKey(KeyEventArgs e)
    {
        if (e.Key == Key.F5)
        {
            _viewModel.RefreshCommand.Execute(null);
            e.Handled = true;
            return;
        }
        if (e.Source is ComboBox { IsDropDownOpen: true } or ComboBoxItem or TextBox
            || (e.Source as Visual)?.FindAncestorOfType<Calendar>(includeSelf: true) is not null)
            return;
        // In text, Ctrl+Z undoes the typing instead.
        if (e.Key == Key.Z && e.KeyModifiers == KeyModifiers.Control)
        {
            if (_viewModel.UndoCommand.CanExecute(null))
                _viewModel.UndoCommand.Execute(null);
            e.Handled = true;
            return;
        }

        switch (e.Key)
        {
            case Key.Left:
            case Key.Right:
                _viewModel.Step(e.Key == Key.Right ? 1 : -1, extendSelection: e.KeyModifiers.HasFlag(KeyModifiers.Shift));
                e.Handled = true;
                break;
            case Key.Escape:
                _viewModel.ClearSelection();
                e.Handled = true;
                break;
        }
    }

    // --- going to a day -----------------------------------------------------------------------------------------

    /// <summary>
    /// Opens the calendar at the day shown, from the first day recorded to the last, with the days in between that
    /// have no captures greyed out: the day arrows skip them too.
    /// </summary>
    private void OnDayFlyoutOpening(object? sender, EventArgs e)
    {
        var shown = _viewModel.Day.Day;
        var recorded = _viewModel.Days.ToHashSet();
        recorded.Add(shown);
        var first = recorded.Min();
        var last = recorded.Max();

        // The calendar throws if its selected day falls outside its range or on a greyed-out day, so it has none
        // while those change.
        DayCalendar.SelectedDate = null;
        DayCalendar.BlackoutDates.Clear();
        DayCalendar.DisplayDateStart = null;
        DayCalendar.DisplayDateEnd = null;
        DayCalendar.DisplayDateStart = ToDateTime(first);
        DayCalendar.DisplayDateEnd = ToDateTime(last);
        DateOnly? gapStart = null;
        for (var day = first; day <= last; day = day.AddDays(1))
        {
            if (!recorded.Contains(day))
                gapStart ??= day;
            else if (gapStart is { } start)
            {
                DayCalendar.BlackoutDates.Add(new CalendarDateRange(ToDateTime(start), ToDateTime(day.AddDays(-1))));
                gapStart = null;
            }
        }
        DayCalendar.DisplayMode = CalendarMode.Month;
        DayCalendar.DisplayDate = ToDateTime(shown);
        DayCalendar.SelectedDate = ToDateTime(shown);
    }

    // So the arrow keys move around the calendar straight away.
    private void OnDayFlyoutOpened(object? sender, EventArgs e) => DayCalendar.Focus();

    // A click on a day goes to it (the calendar has selected it by then). The arrow keys only move the selection.
    private void OnDayCalendarPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if ((e.Source as Visual)?.FindAncestorOfType<CalendarDayButton>(includeSelf: true) is { IsEnabled: true } dayButton
            && !dayButton.Classes.Contains(":blackout"))
            GoToCalendarDay();
    }

    // Enter goes to the selected day. Seen before the calendar's own handling, which turns Enter on a month (in the
    // year view) into showing that month.
    private void OnDayCalendarKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DayCalendar.DisplayMode == CalendarMode.Month)
        {
            GoToCalendarDay();
            e.Handled = true;
        }
    }

    private void GoToCalendarDay()
    {
        DayButton.Flyout!.Hide();
        if (DayCalendar.SelectedDate is { } picked && DateOnly.FromDateTime(picked) != _viewModel.Day.Day)
            _viewModel.GoToDay(DateOnly.FromDateTime(picked));
    }

    private static DateTime ToDateTime(DateOnly day) => day.ToDateTime(TimeOnly.MinValue);

    private void OnPlayheadSegmentChanged(SegmentRow row) => ScrollToPlayheadSegment();

    /// <summary>Keeps the Segments row the playhead is in scrolled into view.</summary>
    private void ScrollToPlayheadSegment()
    {
        if (_viewModel.DaySegments.FirstOrDefault(r => r.IsAtPlayhead) is { } row)
            SegmentList.ScrollIntoView(row);
    }

    /// <summary>
    /// Opens Review at the height it last had (its splitter sets it), or folds it to its bar, remembering that height.
    /// </summary>
    private void ShowReview()
    {
        var row = PanelGrid.RowDefinitions[2];
        if (_viewModel.IsReviewOpen)
            row.Height = new GridLength(_reviewHeight);
        else
        {
            if (row.Height.IsAbsolute)
                _reviewHeight = row.ActualHeight;
            row.Height = GridLength.Auto;
        }
    }

    /// <summary>After a step through the unsure suggestions, scrolls the Suggestions tab to the one stepped to.</summary>
    private void OnUnsureStepped(object? sender, RoutedEventArgs e) => Dispatcher.UIThread.Post(() =>
    {
        if (_viewModel.SuggestionRows.OfType<SuggestionRow>().FirstOrDefault(r => r.IsCurrent) is { } row)
            SuggestionList.ContainerFromItem(row)?.BringIntoView();
    }, DispatcherPriority.Loaded);

    private void UpdateTimeline()
    {
        Timeline.SetData(_viewModel.Spans, _viewModel.View.Start, _viewModel.View.End);
        ZoomStrip.SetData(_viewModel.Spans, _viewModel.View.Start, _viewModel.View.End);
        Timeline.SetProjects(_viewModel.ProjectLane);
        ZoomStrip.SetProjects(_viewModel.ProjectLane);
        Timeline.SetMarkers(_viewModel.SelectionSeconds, _viewModel.PlayheadSeconds);
        ZoomStrip.SetMarkers(_viewModel.SelectionSeconds, _viewModel.PlayheadSeconds);
        // Another day starts zoomed out, its strip around its playhead; the same day read again keeps its zoom.
        if (_viewModel.Day.Day != _timelineDay)
        {
            _timelineDay = _viewModel.Day.Day;
            Timeline.ShowAll();
            ZoomStrip.FollowPlayhead(_viewModel.StripLength);
        }
        Timeline.SetReach(_viewModel.ReachSeconds);
        ZoomStrip.SetReach(_viewModel.ReachSeconds);
        UpdateTimelineBar();
    }

    /// <summary>The timeline's scroll bar, in seconds from the start of the time it covers; full while zoomed out.</summary>
    private void UpdateTimelineBar()
    {
        var shown = Timeline.ShownEnd - Timeline.ShownStart;
        _updatingTimelineBar = true;
        try
        {
            TimelineBar.Maximum = Timeline.ViewEnd - Timeline.ViewStart - shown;
            TimelineBar.Value = Timeline.ShownStart - Timeline.ViewStart;
            TimelineBar.ViewportSize = shown;
            TimelineBar.SmallChange = shown / 10;
            TimelineBar.LargeChange = shown * 0.9;
        }
        finally
        {
            _updatingTimelineBar = false;
        }
    }

    // --- the side panel ---------------------------------------------------------------------------

    // Pointing at a row's mark (or tabbing to it) shows on the timeline the time it decides; the control's Tag says
    // which mark ("onTask", "project"), or "row" for the whole row.
    private void OnReachEnter(object? sender, PointerEventArgs e)
    {
        if (sender is Control control)
            _viewModel.ShowReach(ReachSource.Pointer, control.DataContext, control.Tag as string);
    }

    private void OnReachExit(object? sender, PointerEventArgs e)
    {
        // Choosing in its list moves the pointer off the combo box; it's still the one being changed.
        if (sender is ComboBox { IsDropDownOpen: true })
            return;
        ShowReachUnderPointer(sender as Control);
    }

    private void OnReachDropDownClosed(object? sender, EventArgs e)
    {
        if (sender is ComboBox { IsPointerOver: false } comboBox)
            ShowReachUnderPointer(comboBox);
    }

    // Leaving a mark for the rest of its row shows the row's time again (the row has no enter of its own then).
    private void ShowReachUnderPointer(Control? left)
    {
        var row = left?.GetVisualAncestors().OfType<Control>().FirstOrDefault(c => c is { IsPointerOver: true, Tag: "row" });
        _viewModel.ShowReach(ReachSource.Pointer, row?.DataContext, row?.Tag as string);
    }

    private void OnReachFocus(object? sender, FocusChangedEventArgs e)
    {
        // Only from the keyboard: a click focuses too, and its highlight would outstay the pointer.
        if (sender is Control control && e.NavigationMethod is NavigationMethod.Tab or NavigationMethod.Directional)
            _viewModel.ShowReach(ReachSource.Keyboard, control.DataContext, control.Tag as string);
    }

    private void OnReachBlur(object? sender, RoutedEventArgs e) => _viewModel.ShowReach(ReachSource.Keyboard, null, null);

    /// <summary>A segment on the day's list clicked: selects its time; Shift or Ctrl extends from the row picked before.</summary>
    private void OnSegmentPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control { DataContext: SegmentRow row } control || !e.GetCurrentPoint(control).Properties.IsLeftButtonPressed
            || !_viewModel.DaySegments.Contains(row))
            return;
        _viewModel.Pick(row.From, row.To, Extends(e));
    }

    /// <summary>A click on a stretch's row (not its project or buttons) shows it: selected, at the capture least sure of.</summary>
    private void OnStretchPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control { DataContext: SuggestionRow row } control && e.GetCurrentPoint(control).Properties.IsLeftButtonPressed)
            _viewModel.CheckStretch(row.Suggestion);
    }

    private void OnMarkedPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control { DataContext: MarkedRange marked } control && e.GetCurrentPoint(control).Properties.IsLeftButtonPressed)
            _viewModel.Pick(marked.Start, marked.End, Extends(e));
    }

    private static bool Extends(PointerPressedEventArgs e) =>
        e.KeyModifiers.HasFlag(KeyModifiers.Shift) || e.KeyModifiers.HasFlag(KeyModifiers.Control);

    private void OnSegmentContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is not Control { DataContext: SegmentRow row } control)
            return;
        e.Handled = true;
        _menus.OpenSegmentMenu(control, row);
    }

    private void OnAppContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is not Control { DataContext: DayAppRow { Program: not null } row } control)
            return;
        e.Handled = true;
        _menus.OpenAppMenu(control, row);
    }

    // The panel's left edge, dragged to resize it; the width is remembered when the drag ends.
    private void OnPanelEdgePressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;
        _resizingFrom = (e.GetPosition(this).X, _viewModel.PanelWidth);
        e.Pointer.Capture(PanelEdge);
        e.Handled = true;
    }

    private void OnPanelEdgeMoved(object? sender, PointerEventArgs e)
    {
        if (_resizingFrom is { } from)
            _viewModel.ResizePanel(from.Width - (e.GetPosition(this).X - from.X));
    }

    private void OnPanelEdgeReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_resizingFrom is null)
            return;
        _resizingFrom = null;
        e.Pointer.Capture(null);
        _viewModel.SavePanelWidth();
    }

    /// <summary>
    /// What to show for the current capture: which frame per monitor, any overlay, and the window to focus on
    /// (null: the whole arrangement).
    /// </summary>
    private sealed record PlannedFrame(int Version, IReadOnlyList<(MonitorRecord Monitor, FrameRef? Frame, string? Label)> Tiles,
        string? Overlay, PixelRect? Focus);

    private void RequestFrames()
    {
        var captures = _viewModel.Captures;
        var index = _viewModel.Current;
        // Only the monitors attached then: those of other times can be in the same place.
        var monitors = _viewModel.SelectedMonitor?.MonitorId is { } only
            ? _viewModel.CurrentMonitors.Where(m => m.Id == only).ToList()
            : _viewModel.CurrentMonitors;
        if (index < 0 || index >= captures.Count || monitors.Count == 0)
        {
            _plan = null;
            _shown = ([], null);
            Frames.SetContent([], captures.Count == 0 ? "No recordings this day" : null);
            return;
        }

        var capture = captures[index];
        string? overlay = capture.PendingDelete ? "Marked for deletion" : !capture.IsActive ? "Idle — no keyboard or mouse input" : null;

        // Idle captures show the screen as it was last captured, under the idle overlay.
        var pictures = CapturePictures.Tiles(captures, index, monitors);
        // TimeSnapper kept no picture for windows it couldn't name; the time was recorded all the same.
        var tiles = pictures.Select(t => (t.Monitor, t.Frame, t.Frame is null ? t.Monitor.IsTimeSnapper ? "No picture" : "Not recorded" : null)).ToList();
        var focus = _viewModel.FocusOnApplication ? CapturePictures.Focus(captures, index, pictures) : null;

        var version = ++_requestVersion;
        _plan = new PlannedFrame(version, tiles, overlay, focus);
        _renderer.Request(new FrameRequest(version, tiles.Where(t => t.Item2 is not null).Select(t => (t.Item1.Id, t.Item2!.Value)).ToList()));
        // Until the new frames are decoded, keep showing the current pictures (as placed for them) with the new
        // overlay. The new placement applied to the old pictures would show the wrong part of them.
        Frames.SetContent(_shown.Tiles, overlay, _shown.Focus);
        UpdateView();
    }

    private void ShowFrames(FrameResult result)
    {
        try
        {
            if (_closed || _plan is null || result.Version != _plan.Version)
                return; // superseded by a newer request

            // Reclaiming the space of deleted captures moves frames to rebuilt segments, so the day loaded here
            // can refer to frames that are gone. Reload it and ask again, once per missing frame: if the
            // reloaded day still refers to it, the error is shown.
            if (result.Error is FrameUnavailableException missing && _reloadedFor != missing.Frame)
            {
                _reloadedFor = missing.Frame;
                _viewModel.RefreshCommand.Execute(null);
                return;
            }

            foreach (var (monitorId, frame) in result.Frames)
                CopyToBitmap(monitorId, frame);
            ApplyPlan(result.Error);
        }
        finally
        {
            result.Release();
        }
    }

    private void ApplyPlan(Exception? error)
    {
        if (_plan is null)
            return;
        // Focused on a window, monitors with nothing recorded are left out: the window's part on them is empty. A
        // frame fills its monitor's place (on a scaled desktop it has more pixels than the place), except a picture
        // imported from TimeSnapper: a window, each its own size, shown at that size.
        var tiles = _plan.Tiles
            .Where(t => _plan.Focus is null || t.Frame is not null)
            .Select(t => t.Frame is not null && _bitmaps.TryGetValue(t.Monitor.Id, out var bitmap)
                ? new FrameTile(t.Monitor.IsTimeSnapper
                    ? new PixelRect(t.Monitor.Bounds.X, t.Monitor.Bounds.Y, bitmap.PixelSize.Width, bitmap.PixelSize.Height)
                    : t.Monitor.Bounds, bitmap, t.Label)
                : new FrameTile(t.Monitor.Bounds, null, t.Label))
            .ToList();
        var overlay = error is not null ? "Couldn't read this frame: " + error.Message : _plan.Overlay;
        Frames.SetContent(tiles, overlay, _plan.Focus);
        _shown = (tiles, _plan.Focus);
        UpdateView();

        // Each bitmap is a full-size copy of a monitor; drop those of monitors not shown now (unplugged, another
        // monitor chosen, or not recorded at this capture).
        foreach (var id in _bitmaps.Keys.Where(id => _plan.Tiles.All(t => t.Monitor.Id != id || t.Frame is null)).ToList())
        {
            _bitmaps.Remove(id, out var unused);
            unused!.Dispose();
        }
    }

    private void CopyToBitmap(long monitorId, DecodedFrame frame)
    {
        if (!_bitmaps.TryGetValue(monitorId, out var bitmap) || bitmap.PixelSize.Width != frame.Width || bitmap.PixelSize.Height != frame.Height)
        {
            bitmap?.Dispose();
            _bitmaps[monitorId] = bitmap = new WriteableBitmap(new PixelSize(frame.Width, frame.Height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
        }

        // Converted straight into the bitmap: no full-size BGRA copy of the frame exists anywhere else.
        using var buffer = bitmap.Lock();
        frame.CopyBgra(buffer.Address, buffer.RowBytes);
    }

    /// <summary>Shows the magnification, and the scroll bars while the picture is larger than the view.</summary>
    /// <remarks>
    /// A bar shows itself while its maximum is above zero. Showing one only makes the view smaller, so this settles: a
    /// bar shown stays needed.
    /// </remarks>
    private void UpdateView()
    {
        // 100% = the recording's actual pixels.
        var percent = $"{Frames.Magnification * 100:0}%";
        ZoomText.Text = percent;
        var monitor = _viewModel?.SelectedMonitor?.Label ?? "All monitors";
        var focus = _viewModel?.FocusOnApplication == true ? " · Focused on application" : "";
        ViewText.Text = $"{monitor}{focus} · {percent}{(Frames.IsFitted ? " (fit)" : "")}";

        var max = Frames.MaxOffset;
        var offset = Frames.Offset;
        _updatingBars = true;
        try
        {
            UpdateBar(HorizontalBar, max.X, offset.X, Frames.Bounds.Width);
            UpdateBar(VerticalBar, max.Y, offset.Y, Frames.Bounds.Height);
        }
        finally
        {
            _updatingBars = false;
        }

        static void UpdateBar(Avalonia.Controls.Primitives.ScrollBar bar, double max, double value, double viewport)
        {
            bar.Maximum = max;
            bar.Value = value;
            bar.ViewportSize = viewport;
            bar.LargeChange = viewport * 0.9;
            bar.SmallChange = 40;
        }
    }

    private void OnBarScrolled()
    {
        if (!_updatingBars)
            Frames.ScrollTo(new Vector(HorizontalBar.Value, VerticalBar.Value));
    }

    /// <summary>
    /// In a narrow window the tool bar's two halves would meet; Export Frame and Export Timelapse then show only their
    /// icons (their tool tips name them).
    /// </summary>
    private void FitToolBar()
    {
        if (ExportLabel.IsVisible)
            _exportLabelWidth = ExportFrameLabel.Bounds.Width + ExportLabel.Bounds.Width + 2 * ToolButtonSpacing;
        var needed = NavigationTools.DesiredSize.Width + ViewTools.DesiredSize.Width + (ExportLabel.IsVisible ? 0 : _exportLabelWidth);
        ExportFrameLabel.IsVisible = ExportLabel.IsVisible = ToolBarPanel.Bounds.Width >= needed;
    }

    private async void OnExportFrame(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner || !_viewModel.CanExportFrame)
            return;
        var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export Frame",
            SuggestedFileName = _viewModel.FrameFileName,
            DefaultExtension = "png",
            FileTypeChoices =
            [
                new FilePickerFileType("PNG image") { Patterns = ["*.png"] },
                new FilePickerFileType("JPEG image") { Patterns = ["*.jpg", "*.jpeg"] },
            ],
            ShowOverwritePrompt = true,
        });
        if (file is null)
            return;
        string? path;
        using (file)
            path = file.TryGetLocalPath();
        try
        {
            if (path is null)
                throw new IOException("Choose a folder on this computer.");
            await _viewModel.ExportFrameAsync(path);
        }
        catch (Exception ex)
        {
            Log.Error("Exporting a frame failed", ex);
            if (!_closed)
                await new ErrorWindow("Couldn't export the frame", ex.Message, "The image wasn't saved.").ShowDialog(owner);
        }
    }

    private void OnExportTimelapse(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner || !_viewModel.CanExportTimelapse)
            return;
        new TimelapseExportWindow(_viewModel.TimelapseExport()).Show(owner);
    }

    private void OnZoomIn(object? sender, RoutedEventArgs e) => Frames.ZoomBy(1.5);

    private void OnZoomOut(object? sender, RoutedEventArgs e) => Frames.ZoomBy(1 / 1.5);

    private void OnFit(object? sender, RoutedEventArgs e) => Frames.Fit();
}
