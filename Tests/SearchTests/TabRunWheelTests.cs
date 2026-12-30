using System.Windows.Automation;
using System.Windows.Interop;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseTabWheel(App app, CancellationToken token)
    {
        var prefs = app.Prefs;
        var before = (prefs.Layout, prefs.UsesSpaces, prefs.WrapSpaces, prefs.Sidebar, prefs.WheelGlides, prefs.InstantMotion);
        prefs.UsesSpaces = true;
        prefs.WrapSpaces = false;
        prefs.Sidebar = SidebarState.Full;
        prefs.Layout = TabLayout.Sidebar;
        var first = new Workspace { Tabs = [new Tab()] };
        var second = new Workspace { Name = "Next", Tabs = [new Tab()] };
        var full = new Workspace { Name = "Long", Tabs = Enumerable.Range(1, 50)
            .Select(i => new Tab { Name = "Long row " + i }).ToList() };
        var window = app.OpenWindow(new WindowSession { Width = 850, SpaceId = first.Id, Spaces = [first, second, full] });
        try
        {
            ScrollViewer List() => VisualChildren(window).OfType<ScrollViewer>()
                .Single(item => AutomationProperties.GetName(item) == "Tab list");
            await Idle(window, token);
            var col = List();
            Check(!window.ScrollTabs(col, 0, 120, false), "The sidebar keeps vertical scrolling.");
            // The window hook deliberately ignores modified wheel input. Send
            // the unmodified gesture only when the physical keyboard is clear.
            using var ready = CancellationTokenSource.CreateLinkedTokenSource(token);
            ready.CancelAfter(TimeSpan.FromSeconds(5));
            await Poll(() => Keyboard.Modifiers == ModifierKeys.None && col.IsVisible &&
                col.ActualWidth > 0 && col.ActualHeight > 0 ? col : null, ready.Token,
                $"Waiting for an unmodified wheel target ({Keyboard.Modifiers}, {col.IsVisible}, {col.RenderSize}).");
            var center = col.PointToScreen(new Point(col.ActualWidth / 2, col.ActualHeight / 2));
            var encoded = unchecked((int)((ushort)(short)center.X | (uint)(ushort)(short)center.Y << 16));
            SendMessage(new WindowInteropHelper(window).Handle, 0x020E, new IntPtr(120 << 16), new IntPtr(encoded));
            await Idle(window, token);
            Check(window.Active == second.Active,
                $"A horizontal wheel over the column switches spaces (size {col.RenderSize}, modifiers {Keyboard.Modifiers}, first {window.Active == first.Active}).");
            prefs.Layout = TabLayout.AcrossTop;
            window.RefreshPreferences();
            await Idle(window, token);
            await Task.Delay(50, token);
            Check(window.ScrollTabs(List(), 0, 120, false) && window.Active == first.Active,
                "A vertical notch over a short row steps back.");
            window.ChangeSpace(full);
            await Idle(window, token);
            var strip = List();
            Check(strip.ScrollableWidth > 72, "The test tab strip overflows.");
            strip.ScrollToLeftEnd();
            await Idle(window, token);
            var wheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, -360)
                { RoutedEvent = Mouse.PreviewMouseWheelEvent };
            strip.RaiseEvent(wheel);
            await Idle(window, token);
            Check(wheel.Handled && Math.Abs(strip.HorizontalOffset - 72) < 1 && window.Active == full.Active,
                "Three notches move a long row 72 points, staying in this space.");
            window.ScrollTabs(strip, 0, -30000, false);
            await Idle(window, token);
            Check(Math.Abs(strip.HorizontalOffset - strip.ScrollableWidth) < 1, "The strip stops at the last tab.");
            void SideButton(MouseButton button)
            {
                var args = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, button)
                    { RoutedEvent = Mouse.PreviewMouseDownEvent };
                List().RaiseEvent(args);
                Check(args.Handled, "A thumb button over the tabs controls spaces.");
            }
            SideButton(MouseButton.XButton2);
            Check(window.Active == full.Active, "Without wrapping the strip stays at the last space.");
            prefs.WrapSpaces = true;
            SideButton(MouseButton.XButton2);
            await Idle(window, token);
            Check(window.Active == first.Active, "The forward button wraps at the end.");
            SideButton(MouseButton.XButton1);
            await Idle(window, token);
            Check(window.Active == full.Active, "The back button wraps at the beginning.");
            prefs.Layout = TabLayout.Sidebar;
            prefs.WheelGlides = true;
            prefs.InstantMotion = false;
            window.RefreshPreferences();
            await Idle(window, token);
            var column = List();
            column.ScrollToTop();
            await Idle(window, token);
            if (SystemParameters.ClientAreaAnimation && SystemParameters.WheelScrollLines is > 0 and <= 100 &&
                Keyboard.Modifiers == ModifierKeys.None)
            {
                var vertical = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, -120)
                    { RoutedEvent = Mouse.PreviewMouseWheelEvent };
                column.RaiseEvent(vertical);
                var goal = Math.Min(column.ScrollableHeight, WheelGlide.Line * SystemParameters.WheelScrollLines);
                for (var i = 0; i < 50 && column.VerticalOffset < goal - 1; i++) await Task.Delay(20, token);
                Check(vertical.Handled && goal > 0 && Math.Abs(column.VerticalOffset - goal) <= 1 && window.Active == full.Active,
                    "The column glides by one notch without changing spaces or losing distance during layout.");
            }
        }
        finally
        {
            window.Close();
            (prefs.Layout, prefs.UsesSpaces, prefs.WrapSpaces, prefs.Sidebar, prefs.WheelGlides, prefs.InstantMotion) = before;
        }
    }
}
