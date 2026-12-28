using System.Windows.Automation;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseGroupWindow(App app, string origin, Func<Workspace, BrowserWindow> present,
        CancellationToken token)
    {
        var prefs = app.Prefs;
        var before = (prefs.RoomyTabs, prefs.SplitsSideBySide, prefs.ShowGroupColourBelowTabs);
        prefs.RoomyTabs = prefs.SplitsSideBySide = prefs.ShowGroupColourBelowTabs = false;
        var group = new TabGroup { Name = "Large group", FolderColour = 2 };
        var rows = Enumerable.Range(0, 240).Select(i => new Tab { GroupId = group.Id, Name = $"Grouped {i:D3}" }).ToArray();
        rows[0].Url = origin + "/group-window-front";
        var space = new Workspace { Tabs = [.. rows], Groups = [group], ActiveId = rows[0].Id,
            Splits = [[rows[100].Id, rows[101].Id]] };
        var window = present(space);
        try
        {
            await WaitFor(window.GetPage(rows[0]), "/group-window-front", token);
            await Idle(window, token);
            var scroll = VisualChildren(window).OfType<ScrollViewer>().Single(item =>
                AutomationProperties.GetName(item) == "Tab list");
            var extent = scroll.ExtentHeight;
            var first = TabRow(window, rows[0]);
            Check(extent >= 240 * 30 - 2 && window.VisibleTabButton(rows[100]) == null && Realized() < 90,
                "A large group reserves its full height while building just the nearby rows.");
            await Scroll(92 * 30);
            var middle = TabRow(window, rows[100]);
            double Y(int i) => TabRow(window, rows[i]).TranslatePoint(default, scroll).Y;
            Check(Math.Abs(Y(101) - Y(100) - 28) < 1 && Math.Abs(Y(102) - Y(100) - 59) < 1,
                $"A stacked split keeps both row heights, its border and trailing gap ({Y(100)}, {Y(101)}, {Y(102)}).");
            Check(TabRow(window, rows[0]) == first && window.VisibleTabButton(rows[60]) == null &&
                Realized() < 110 && scroll.ExtentHeight == extent,
                "Separated viewport and active ranges preserve the anchor and extent without the middle run.");
            await Scroll(93 * 30);
            await Scroll(92 * 30);
            Check(TabRow(window, rows[100]) == middle, "A short scroll reversal reuses its split buttons.");
            var carried = TabRow(window, rows[103]);
            Drag(window, rows[103], route =>
            {
                scroll.ScrollToEnd();
                window.UpdateLayout();
                WaitForDragTimer(70);
                Check(TabRow(window, rows[103]) == carried && window.VisibleTabButton(rows[100]) == null &&
                    window.VisibleTabButton(rows[^1]) != null && scroll.ExtentHeight == extent,
                    "A drag keeps its source button and original index across a large scroll.");
                route.Escape();
            });
            Check(space.Tabs.SequenceEqual(rows), "Cancelling a carried group member preserves the original order.");
            await Scroll(0);
            Check(window.VisibleTabButton(rows[103]) == null && TabRow(window, rows[0]) == first,
                "Scrolling back releases the previously held row.");

            int Realized() => rows.Count(tab => window.VisibleTabButton(tab) != null);
            async Task Scroll(double offset)
            {
                scroll.ScrollToVerticalOffset(offset);
                await Idle(window, token);
            }
        }
        finally
        {
            window.CloseRequested();
            (prefs.RoomyTabs, prefs.SplitsSideBySide, prefs.ShowGroupColourBelowTabs) = before;
        }
    }
}
