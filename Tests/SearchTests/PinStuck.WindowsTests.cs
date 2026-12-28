using System.Windows.Automation;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseCancelledPinDrag(BrowserWindow window, Workspace space,
        Tab tile, Tab row, CancellationToken token)
    {
        var before = space.Tabs.ToArray();
        var grid = VisualChildren(window).OfType<Canvas>().Single(item => AutomationProperties.GetAutomationId(item) == "PinGrid");
        var slot = grid.Children.OfType<Border>().Single(item => AutomationProperties.GetAutomationId(item) == "PinDropSlot");
        var source = TabRow(window, tile);
        var start = DragPoint(source, .5, .5);
        Drag(window, tile, route =>
        {
            route.Over(window, start);
            Check(slot.IsVisible && !source.IsVisible, "A carried pin opens a grid slot.");
            route.Escape();
        });
        await Idle(window, token);
        Check(source.IsVisible && !slot.IsVisible && DragPoint(source, .5, .5) == start && DragChip(tile) == null,
            "Cancelling restores the original tile and removes its slot and chip.");
        Drag(window, tile, route =>
        {
            route.Over(window, DragPoint(TabRow(window, row), .5, .8));
            route.Escape();
        });
        Check(BrowserWindow.DragInsertionOn(TabRow(window, row)) == null && source.IsVisible,
            "Escape over the listed pins removes the row guide.");
        // Simulate an interrupted OLE session with no leave or drop event.
        foreach (var pin in new[] { tile, row })
        {
            window.ProbeTabDrag(grid, pin, new Point(10, 10), DragDrop.PreviewDragOverEvent);
            Check(slot.IsVisible, "The interrupted drag left its grid slot open.");
            window.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                { RoutedEvent = Mouse.PreviewMouseDownEvent });
            Check(!slot.IsVisible && source.IsVisible && space.Tabs.SequenceEqual(before),
                "The next press clears an abandoned square or row drag without committing it.");
        }
    }
}
