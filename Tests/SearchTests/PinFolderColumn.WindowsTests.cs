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
