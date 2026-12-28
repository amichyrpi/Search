using System.Windows.Automation;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseIconColumn(BrowserWindow window, Workspace space, Tab loose, CancellationToken token)
    {
        var prefs = window.Prefs;
        var width = prefs.SidebarWidth;
        var upper = new Tab { Name = "Upper split page" };
        var lower = space.Active!;
        lower.Name = "Lower split page";
        space.Tabs.Insert(0, upper);
        space.Splits.Add([upper.Id, lower.Id]);
        prefs.Sidebar = SidebarState.Icons;
        prefs.UsesSpaces = false;
        window.RefreshPreferences();
        await Idle(window, token);
        Button Tile(Tab tab) => VisualChildren(window).OfType<Button>().First(button =>
            button.IsVisible && AutomationProperties.GetName(button) == tab.Label);
        Rect Frame(Tab tab) => new(Tile(tab).TranslatePoint(new Point(), window), Tile(tab).RenderSize);
        Button? Hit(Tab tab, double x, double y)
        {
            var point = Tile(tab).TranslatePoint(new Point(x, y), window);
            for (var hit = window.InputHitTest(point) as Visual; hit != null; hit = VisualTreeHelper.GetParent(hit) as Visual)
                if (hit is Button button) return button;
            return null;
        }
        void Hover(Tab tab, bool enter = true) => Tile(tab).RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount)
            { RoutedEvent = enter ? Mouse.MouseEnterEvent : Mouse.MouseLeaveEvent });
        var before = Frame(lower);
        var top = Frame(upper);
        var looseBox = Frame(loose);
        Check(Tile(loose).ToolTip as string == loose.Label + "\nexample.invalid" &&
            Tile(lower).ToolTip as string == lower.Label, "Icon tooltips include the page host when there is one.");
        Check(new[] { top, before, looseBox }.All(box => box.Left == 10 && box.Width == Metrics.iconTile &&
            box.Height == Metrics.iconTile) && before.Top == top.Bottom,
            $"A split has two contiguous square tiles aligned with the rest of the strip. Found {top}, {before}, {looseBox}.");
        Hover(upper);
        Hover(lower);
        Check(Hit(lower, 5, 5) == Tile(lower), "The focused split tile owns its corner before the dwell.");
        await Task.Delay(620, token);
        window.UpdateLayout();
        Check(Frame(lower) == before && Frame(upper) == top && prefs.ColumnWidth == Metrics.iconColumn &&
            prefs.SidebarWidth == width, "Hovering either split tile leaves its size and the remembered width unchanged.");
        Check(Hit(upper, 5, 5) == Tile(upper) && Hit(lower, 16, 16) == Tile(lower),
            "The unfocused tile and the focused tile's center remain selection targets.");
        var corner = Hit(lower, 5, 5);
        Check(corner != null && AutomationProperties.GetName(corner) == "Close " + lower.Label,
            "Only the focused tile's corner becomes a close target after the dwell.");
        var cross = new Rect(corner!.TranslatePoint(new Point(), Tile(lower)), corner.RenderSize);
        Check(cross.Right <= Metrics.iconTile / 3 && cross.Bottom <= Metrics.iconTile / 3,
            $"The corner target stays clear of the center icon. Found {cross}.");
        corner.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Idle(window, token);
        Check(space.Tabs.Contains(upper) && !space.Tabs.Contains(lower) && space.Splits.Count == 0,
            "The close action removes just the focused split page and leaves its partner as a regular tile.");
    }
}
