using System.Windows.Automation;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExercisePinFolderColumn(App app, Func<Workspace, BrowserWindow> present, CancellationToken token)
    {
        var prefs = app.Prefs;
        var saved = (prefs.ListPins, prefs.PinFolders, prefs.RoomyTabs, prefs.ArcSidebar, prefs.PinFolderKeepsOpen);
        prefs.ListPins = prefs.PinFolders = true;
        prefs.ArcSidebar = prefs.PinFolderKeepsOpen = false;
        var work = new TabGroup { PinFolder = true, Name = "Drag folder", FolderColour = 3 };
        var docs = new TabGroup { PinFolder = true, ParentId = work.Id, Name = "Nested folder" };
        var pins = Enumerable.Range(1, 4).Select(n => new Tab { Name = $"Pin drag {n}", Url = $"https://pin{n}.invalid/" }).ToArray();
        var (tile, one, two, last) = (pins[0], pins[1], pins[2], pins[3]);
        tile.SetPin(true);
        one.SetPin(true, true, docs.Id);
        two.SetPin(true, true, work.Id);
        last.SetPin(true, true);
        var front = new Tab { Name = "Loose tab" };
        var space = new Workspace { Tabs = [.. pins, front], ActiveId = front.Id, Groups = [work, docs] };
        var window = present(space);
        Button Heading(TabGroup group) => VisualChildren(window).OfType<Button>().Single(button =>
            AutomationProperties.GetAutomationId(button) == "SectionHeading-" + group.Id);
        try
        {
            foreach (var roomy in new[] { false, true })
            {
                prefs.RoomyTabs = roomy;
                window.RefreshPreferences();
                await Idle(window, token);
                var heading = Heading(work);
                var nested = Heading(docs);
                var panel = (BrowserWindow.TabRunPanel)heading.Parent;
                Check(heading.ActualHeight == TabRow(window, one).ActualHeight &&
                    heading.ActualHeight == (roomy ? 36 : 28) && nested.ActualHeight == heading.ActualHeight,
                    "A heading occupies one tab row in each density.");
                if (!SystemParameters.HighContrast)
                {
                    var band = panel.PinBands.Single();
                    Check(band.Group == work && band.Heading == heading && band.Last == TabRow(window, two),
                        "One folder tint spans its nested heading and both members, ending before the loose pin.");
                }
            }
            await ExerciseCancelledPinDrag(window, space, tile, last, token);
            foreach (var screen in OtherDisplays(window))
            {
                var otherTab = new Tab { Name = "Separate space" };
                var other = new Workspace { Tabs = [otherTab], ActiveId = otherTab.Id };
                var destination = present(other);
                try
                {
                    await MoveDragTarget(destination, screen, token);
                    var away = DragPoint(TabRow(destination, otherTab), .5, .5);
                    Check(screen.Bounds.Contains(away), "The receiving row is on another display.");
                    foreach (var pin in new[] { tile, one })
                    {
                        var start = DragPoint(TabRow(window, pin), .5, .5);
                        Drag(window, pin, drag =>
                        {
                            drag.Over(window, start);
                            Check(drag.Over(destination, away) == DragDropEffects.None,
                                "A pin cannot be transferred into another window as a loose tab.");
                            drag.Over(window, DragPoint(TabRow(window, last), .5, .8));
                            drag.Escape();
                        });
                        await Idle(window, token);
                        Check(DragChip(pin) == null && DragPoint(TabRow(window, pin), .5, .5) == start &&
                            BrowserWindow.DragInsertionOn(TabRow(window, last)) == null && one.GroupId == docs.Id &&
                            space.Tabs.SequenceEqual([tile, one, two, last, front]) && other.Tabs.SequenceEqual([otherTab]),
                            "Returning from another monitor restores the tile, folder membership, order and drag indicators.");
                    }
                    File.AppendAllText(Path.Combine(app.DataPath, "tab-monitors.txt"),
                        $"Tile and nested pin returned from {screen.DeviceName} at {away}.\n");
                }
                finally { destination.CloseRequested(); }
            }
            Heading(work).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Idle(window, token);
            var source = Heading(work);
            var point = DragPoint(TabRow(window, last), .45, .8);
            window.DragTestGroup(source, work, data =>
            {
                var drag = new RoutedOleDrag(DragPoint(source, .5, .5));
                drag.Begin(source, data);
                drag.Over(window, point);
                drag.Release();
                return drag.Effect;
            });
            await Idle(window, token);
            Check(work.Collapsed && work.AfterPin == last.LivePinId &&
                DragPoint(Heading(work), .5, .5).Y > DragPoint(TabRow(window, last), .5, .5).Y,
                "A folded heading dragged below the final pin stays in that gap.");
            Heading(work).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Idle(window, token);
            Check(!work.Collapsed && space.Tabs.SequenceEqual([tile, last, one, two, front]) &&
                DragPoint(Heading(docs), .5, .5).Y > DragPoint(Heading(work), .5, .5).Y,
                "Reopening at the new location retains the subtree and its row order.");
        }
        finally
        {
            window.CloseRequested();
            (prefs.ListPins, prefs.PinFolders, prefs.RoomyTabs, prefs.ArcSidebar, prefs.PinFolderKeepsOpen) = saved;
        }
    }
}
