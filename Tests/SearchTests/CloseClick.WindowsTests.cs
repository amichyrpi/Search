using System.Windows.Automation;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static void ExerciseCloseClick(BrowserWindow window, Workspace space, Tab tab)
    {
        var first = window.Active;
        var row = TabRow(window, tab);
        var cross = VisualChildren(row).OfType<Button>().Single(button =>
            AutomationProperties.GetName(button) == "Close " + tab.Label);
        Check(!cross.IsHitTestVisible || !cross.IsVisible, "A hidden cross does not intercept the tab body.");
        row.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount) { RoutedEvent = Mouse.MouseEnterEvent });
        window.UpdateLayout();
        Check(cross.IsVisible && cross.IsHitTestVisible, "Hover makes the background close button available.");
        var press = TabMouse(cross, MouseButton.Left, down: true);
        Check(!press.Handled && window.Active == first && space.Tabs.Contains(tab),
            "The close button receives the press without activating the tab.");
        cross.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, cross));
        Check(window.Active == first && !space.Tabs.Contains(tab), "Click closes the background page without selecting it.");
    }
}
