using System.Collections.ObjectModel;
using Avalonia.Controls;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Worklapse.App.Controls;
using Worklapse.App.ViewModels;
using Worklapse.Core.History;
using Worklapse.Core.Suggestions;

namespace Worklapse.App.Views;

/// <summary>
/// Day review's menus: the Monitor and Set Project buttons', and the right-click menus on the frame, the timeline and
/// the side panel's rows. Each is made from the view model's state when it opens, since what it offers depends on the
/// selection, the projects and what was clicked. What a menu acts on shows on the timeline while it's open.
/// </summary>
internal sealed class DayReviewMenus(DayReviewViewModel viewModel, TimelineControl timeline)
{
    /// <summary>
    /// Fills a menu flyout from the state at the moment it opens. The flyout keeps one collection for good: its popup
    /// takes the collection when it's made, before Opening is raised, so a collection handed over in Opening would
    /// never show (Avalonia 12) — the menu came up empty.
    /// </summary>
    public static void FillWhenOpening(MenuFlyout flyout, Func<List<Control>> items)
    {
        var shown = new ObservableCollection<Control>();
        flyout.ItemsSource = shown;
        flyout.Opening += (_, _) =>
        {
            shown.Clear();
            foreach (var item in items())
                shown.Add(item);
        };
    }

    /// <summary>The monitors to choose between, then whether to show only the window that had the focus.</summary>
    public List<Control> MonitorItems()
    {
        var items = new List<Control>();
        foreach (var choice in viewModel.MonitorChoices)
        {
            var item = new MenuItem
            {
                Header = choice.Label,
                ToggleType = MenuItemToggleType.Radio,
                GroupName = "monitor",
                IsChecked = Equals(choice, viewModel.SelectedMonitor),
            };
            item.Click += (_, _) => viewModel.SelectedMonitor = choice;
            items.Add(item);
        }
        items.Add(new Separator());
        var focus = new MenuItem
        {
            Header = "Focus on Active App",
            ToggleType = MenuItemToggleType.CheckBox,
            IsChecked = viewModel.FocusOnApplication,
        };
        ToolTip.SetTip(focus, "Show only the window that had focus, centred, without the monitors around it");
        focus.Click += (_, _) => viewModel.FocusOnApplication = !viewModel.FocusOnApplication;
        items.Add(focus);
        return items;
    }

    /// <summary>The Set Project button's menu: the projects to set the selection to, the same for what has none, and Clear Project.</summary>
    public List<Control> SetProjectButtonItems()
    {
        var items = ProjectItems(viewModel.SetSelectionProjectCommand.Execute);
        items.Add(new Separator());
        items.Add(SetUnassignedItem(SelectionRanges()));
        items.Add(Entry("Clear Project", () => viewModel.ClearSelectionProjectCommand.Execute(null), viewModel.HasSelection));
        return items;
    }

    /// <summary>
    /// The right-click menu of the frame (<paramref name="forSelection"/> false) or the timeline: marks what the frame
    /// shows (its site and app) on-task or off-task; on the timeline, decides a suggestion clicked on the projects
    /// lane, sets the selection's project or marks it for deletion, and marks what it contains (or the frame's, without
    /// one). Filled when it opens; it doesn't open when there's nothing to offer.
    /// </summary>
    public ContextMenu ClassificationMenu(bool forSelection)
    {
        var menu = new ContextMenu();
        menu.Closed += (_, _) => viewModel.ShowReach(ReachSource.Menu, ranges: null);
        menu.Opening += (_, e) =>
        {
            var (choices, more) = viewModel.ClassificationChoices(forSelection && viewModel.HasSelection);
            var items = new List<Control>();
            // A suggestion right-clicked on the projects lane: decide it there, as on the Suggestions tab.
            if (forSelection && timeline.ContextPoint is { ProjectLane: true } point)
            {
                var (stretch, suggestedBreak) = viewModel.SuggestionAt(point.Seconds);
                if (stretch is not null)
                {
                    items.AddRange(StretchItems(stretch));
                    viewModel.ShowReach(ReachSource.Menu, (stretch.Start, stretch.End));
                }
                else if (suggestedBreak is not null)
                {
                    items.AddRange(BreakItems(suggestedBreak));
                    viewModel.ShowReach(ReachSource.Menu, (suggestedBreak.Start, suggestedBreak.End));
                }
            }
            if (forSelection && viewModel.HasSelection)
            {
                items.Add(new MenuItem { Header = "Set Project", ItemsSource = ProjectItems(viewModel.SetSelectionProjectCommand.Execute) });
                items.Add(SetUnassignedItem(SelectionRanges()));
                items.Add(ReplaceProjectItem(SelectionRanges()));
                items.Add(new MenuItem { Header = "Clear Project", Command = viewModel.ClearSelectionProjectCommand });
                items.Add(new MenuItem { Header = "Mark for Deletion", Command = viewModel.MarkSelectionCommand });
                items.Add(TaskMarkItem(SelectionRanges()));
                if (choices.Count > 0)
                    items.Add(new Separator());
            }
            if (items.Count == 0 && choices.Count == 0)
            {
                e.Cancel = true;
                return;
            }

            foreach (var choice in choices)
                items.Add(ClassifyItem(choice.Label, choice.Program, choice.Current));
            if (more > 0)
            {
                items.Add(new Separator());
                items.Add(new MenuItem { Header = $"{more} more in Settings → Applications", IsEnabled = false });
            }
            menu.ItemsSource = items;
        };
        return menu;
    }

    /// <summary>
    /// A segment's right-click menu: changing the selection's scope, then what to do with the selection (when the row
    /// is inside it) or the row.
    /// </summary>
    public void OpenSegmentMenu(Control control, SegmentRow row)
    {
        var target = viewModel.MenuTarget(row);
        var items = new List<Control>
        {
            Entry("Select", () => viewModel.Pick(row.From, row.To, extend: false)),
            Entry("Extend Selection to Here", () => viewModel.ExtendSelectionTo(row), viewModel.CanExtendSelectionTo(row)),
            Entry("Start Selection Here", () => viewModel.StartSelectionAt(row), viewModel.CanStartSelectionAt(row)),
            Entry("End Selection Here", () => viewModel.EndSelectionAt(row), viewModel.CanEndSelectionAt(row)),
            new Separator(),
        };
        // Marking the selection for deletion this way clears it, as the tool bar's button does.
        items.AddRange(TimeItems([target], () => viewModel.MarkForDeletion(target)));
        items.Add(new Separator());
        if (row.Program is { } program)
        {
            items.Add(ClassifyItem($"Mark {program.Name} on Every Day as", program, viewModel.DefaultOf(program)));
            items.Add(LinkItem(program));
        }
        items.Add(Entry("Go To", () => viewModel.GoTo(row.From)));
        Open(control, items, [target]);
    }

    /// <summary>
    /// An app's or site's right-click menu on the Applications tab: what to do with all its time there (the day's, or
    /// the selection's on the selection's list). Nothing opens when it has no time there.
    /// </summary>
    public void OpenAppMenu(Control control, DayAppRow row)
    {
        if (row.Program is not { } program)
            return;
        var time = viewModel.AppTime(row);
        if (time.Count == 0)
            return;
        var items = TimeItems(time, () => viewModel.MarkForDeletion(time));
        items.Add(new Separator());
        items.Add(ClassifyItem($"Mark {program.Name} on Every Day as", program, viewModel.DefaultOf(program)));
        items.Add(LinkItem(program));
        items.Add(Entry("Go To", () => viewModel.GoTo(time[0].Start)));
        Open(control, items, time);
    }

    /// <summary>What a row's menu does with some time: its project, deleting it, and marking it on-task or off-task.</summary>
    private List<Control> TimeItems(IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)> ranges, Action markForDeletion) =>
    [
        new MenuItem { Header = "Set Project", ItemsSource = ProjectItems(id => viewModel.SetProject(ranges, id)) },
        SetUnassignedItem(ranges),
        Entry("Clear Project", () => viewModel.SetProject(ranges, null)),
        Entry("Mark for Deletion", markForDeletion),
        TaskMarkItem(ranges),
    ];

    /// <summary>A suggested stretch's entries on the timeline's menu: accept it (as suggested or as another project), give it another project, or reject it.</summary>
    private List<Control> StretchItems(StoredSuggestion stretch) =>
    [
        Entry($"Accept Suggestion: {viewModel.ProjectName(stretch.ProjectId)}, {DayReviewViewModel.RangeText(stretch.Start, stretch.End)}",
            () => viewModel.AcceptSuggestion(stretch)),
        new MenuItem { Header = "Accept as", ItemsSource = ProjectItems(id => viewModel.AcceptSuggestionAs(stretch, id)) },
        new MenuItem { Header = "Change Suggestion to", ItemsSource = ProjectItems(id => viewModel.ChangeSuggestionProject(stretch, id)) },
        Entry("Reject Suggestion", () => viewModel.RejectSuggestion(stretch)),
        new Separator(),
    ];

    /// <summary>A break's entries on the timeline's menu: count it toward the project on either side, or leave it out.</summary>
    private List<Control> BreakItems(StoredBreak suggestedBreak)
    {
        var items = new List<Control>();
        foreach (var project in new[] { suggestedBreak.Before, suggestedBreak.After }.Distinct())
            items.Add(Entry($"Count This Break toward {viewModel.ProjectName(project)}", () => viewModel.CountBreak(suggestedBreak, project)));
        items.Add(Entry("Don't Count This Break", () => viewModel.LeaveBreakOut(suggestedBreak)));
        items.Add(new Separator());
        return items;
    }

    /// <summary>The projects to set some time to, each in its colour.</summary>
    /// <param name="except">A project left out (the one being replaced).</param>
    /// <param name="current">With <paramref name="marks"/>, the project chosen now: ticked, and choosing it again does nothing.</param>
    /// <param name="marks">Whether the list shows the current choice (each entry leaves room for the tick).</param>
    private List<Control> ProjectItems(Action<long> choose, long? except = null, long? current = null, bool marks = false)
    {
        var items = new List<Control>();
        foreach (var project in viewModel.AssignableProjects.Where(p => p.Id != except))
        {
            var id = project.Id!.Value;
            var item = Entry(project.Category.Length > 0 ? $"{project.Name}  ({project.Category})" : project.Name,
                () => { if (!(marks && id == current)) choose(id); });
            item.Icon = marks ? Ticked(ProjectSwatch(project.Brush), id == current) : ProjectSwatch(project.Brush);
            items.Add(item);
        }
        if (items.Count == 0)
            items.Add(new MenuItem { Header = "No projects yet: add them in Settings → Projects", IsEnabled = false });
        return items;
    }

    /// <summary>
    /// A menu entry's icon with room for a tick before it, shown on the current choice. Our own, as Fluent's check mark
    /// takes the place of the icon (a project's swatch).
    /// </summary>
    private static StackPanel Ticked(Control? icon, bool ticked)
    {
        var panel = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 4 };
        panel.Children.Add(new SymbolIcon
        {
            Symbol = Symbol.Checkmark, FontSize = 12, Width = 12, Opacity = ticked ? 1 : 0,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
        });
        if (icon is not null)
        {
            icon.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center;
            panel.Children.Add(icon);
        }
        return panel;
    }

    /// <summary>A project's colour, as a menu entry's icon.</summary>
    private static Avalonia.Controls.Shapes.Rectangle ProjectSwatch(Avalonia.Media.IBrush brush) =>
        new() { Width = 10, Height = 10, RadiusX = 2, RadiusY = 2, Fill = brush };

    private IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)> SelectionRanges() =>
        viewModel.SelectionRange is { } range ? [range] : [];

    /// <summary>"Set Unassigned to ▸": the projects to set what has none in some time to; off when all of it has one.</summary>
    private MenuItem SetUnassignedItem(IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)> ranges) => new()
    {
        Header = "Set Unassigned to",
        ItemsSource = ProjectItems(id => viewModel.SetUnassigned(ranges, id)),
        IsEnabled = viewModel.HasUnassigned(ranges),
    };

    /// <summary>
    /// "Replace Project ▸ (a project with time there) ▸ (the one to give it)": only that project's time changes. With one
    /// project there, "Replace Worklapse with ▸" straight away; off when there's none.
    /// </summary>
    private MenuItem ReplaceProjectItem(IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)> ranges)
    {
        var present = viewModel.ProjectsIn(ranges);
        List<Control> Targets(ProjectOption from) =>
            ProjectItems(to => viewModel.ReplaceProject(ranges, from.Id!.Value, to), except: from.Id);
        if (present.Count == 1)
            return new MenuItem { Header = $"Replace {present[0].Name} with", ItemsSource = Targets(present[0]) };
        return new MenuItem
        {
            Header = "Replace Project",
            IsEnabled = present.Count > 0,
            ItemsSource = present.Select(from => new MenuItem
            {
                Header = from.Name,
                Icon = ProjectSwatch(from.Brush),
                ItemsSource = Targets(from),
            }).ToList(),
        };
    }

    /// <summary>
    /// "Mark Time as ▸ On-task / Off-task / App or Site Default": a mark by hand on some time, over what its apps and
    /// sites say; the default is off when none of it has a mark.
    /// </summary>
    private MenuItem TaskMarkItem(IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)> ranges) => new()
    {
        Header = "Mark Time as",
        IsEnabled = ranges.Count > 0,
        ItemsSource = new List<Control>
        {
            Entry("On-task", () => viewModel.SetTaskMark(ranges, onTask: true)),
            Entry("Off-task", () => viewModel.SetTaskMark(ranges, onTask: false)),
            Entry("App or Site Default", () => viewModel.SetTaskMark(ranges, onTask: null), viewModel.HasTaskMark(ranges)),
        },
    };

    /// <summary>"Mark X on Every Day as ▸ On-task / Off-task / Unclassified": an app's or site's default, all history; its current one is ticked.</summary>
    private MenuItem ClassifyItem(string header, ProgramKey program, bool? current) => new()
    {
        Header = header,
        ItemsSource = new bool?[] { true, false, null }
            .Select(c =>
            {
                var item = Entry(DayReviewViewModel.ClassificationName(c), () => { if (c != current) viewModel.SetOnTask(program, c); });
                item.Icon = Ticked(null, c == current);
                return (Control)item;
            })
            .ToList(),
    };

    /// <summary>
    /// "Link X on Every Day to ▸ projects / None": an app's or site's project link, all history. It decides only for time
    /// not set to a project by hand or by a window title rule; its current link (or None) is ticked.
    /// </summary>
    private MenuItem LinkItem(ProgramKey program)
    {
        var current = viewModel.LinkOf(program);
        var items = ProjectItems(id => viewModel.LinkProgram(program, id), current: current, marks: true);
        items.Add(new Separator());
        var none = Entry("None", () => { if (current is not null) viewModel.LinkProgram(program, null); });
        none.Icon = Ticked(null, current is null);
        items.Add(none);
        var item = new MenuItem { Header = $"Link {program.Name} on Every Day to", ItemsSource = items };
        ToolTip.SetTip(item, $"Every day, {program.Name}'s time that isn't already set to a project (by hand or by a window title rule)");
        return item;
    }

    /// <summary>Opens a row's menu, showing on the timeline what it acts on until it closes.</summary>
    private void Open(Control row, List<Control> items, IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)> actsOn)
    {
        var menu = new ContextMenu { ItemsSource = items };
        menu.Closed += (_, _) => viewModel.ShowReach(ReachSource.Menu, ranges: null);
        viewModel.ShowReach(ReachSource.Menu, actsOn);
        menu.Open(row);
    }

    private static MenuItem Entry(string header, Action run, bool enabled = true)
    {
        var item = new MenuItem { Header = header, IsEnabled = enabled };
        item.Click += (_, _) => run();
        return item;
    }
}
