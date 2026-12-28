using System.Reflection;
using System.Windows.Automation;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseSidebarPress(App app, string origin, Func<Workspace, BrowserWindow> present,
        CancellationToken token)
    {
        var prefs = app.Prefs;
        var before = (prefs.ClickRenames, prefs.ClickKeepsName, prefs.FloatingAddressOnClick);
        prefs.ClickRenames = prefs.ClickKeepsName = false;
        prefs.FloatingAddressOnClick = true;
        var first = new Tab { Name = "Front page", Url = origin + "/press-front" };
        var second = new Tab { Name = "Next page", Url = origin + "/press-next", Muted = true };
        var close = new Tab { Name = "Background close" };
        var middle = new Tab { Name = "Middle release" };
        var pin = new Tab { Name = "Press pin", Pinned = true, Url = origin + "/press-pin" };
        var space = new Workspace { Tabs = [pin, first, second, close, middle], ActiveId = first.Id };
        var window = present(space);
        try
        {
            await WaitFor(window.GetPage(first), "/press-front", token);
            window.Activate();
            await Idle(window, token);
            ExerciseCloseClick(window, space, close);
            await Idle(window, token);
            var row = TabRow(window, middle);
            TabMouse(row, MouseButton.Right, down: true);
            Check(window.Active == first, "A right press leaves the page in front.");
            var press = TabMouse(row, MouseButton.Middle, down: true);
            Check(press.Handled && window.Active == first && space.Tabs.Contains(middle),
                "A middle press keeps the tab until release.");
            TabMouse(row, MouseButton.Middle, down: false, inside: false);
            Check(space.Tabs.Contains(middle) && !row.IsMouseCaptured, "Releasing outside cancels the close.");
            TabMouse(row, MouseButton.Middle, down: true);
            TabMouse(row, MouseButton.Middle, down: false);
            Check(!space.Tabs.Contains(middle) && window.Active == first, "Middle release closes only its target.");
            await Idle(window, token);
            var speaker = VisualChildren(TabRow(window, second)).OfType<Button>().Single(button =>
                button.IsVisible && AutomationProperties.GetName(button) == "Unmute tab " + second.Label);
            var mutePress = TabMouse(speaker, MouseButton.Left, down: true);
            Check(!mutePress.Handled && window.Active == first, "The speaker owns its press.");
            speaker.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, speaker));
            Check(!second.Muted && window.Active == first, "Changing sound does not switch tabs.");
            Press(second);
            await WaitFor(window.GetPage(second), "/press-next", token);
            await Idle(window, token);
            Check(!VisualChildren(window).OfType<TextBox>().Any(box => box.IsVisible &&
                AutomationProperties.GetName(box) == "Search or enter an address"),
                "Releasing the selection press does not edit the new page.");
            var current = TabRow(window, second);
            current.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, current));
            await Idle(window, token);
            Check(AddressEditor(window).IsVisible, "A new click on the front page still edits its address.");
            window.AddressKey(Key.Escape);
            await Idle(window, token);
            Press(pin);
            space.Splits.Add([first.Id, second.Id]);
            window.Select(first);
            await Idle(window, token);
            Press(second);
            await Idle(window, token);
            Press(first);
        }
        finally
        {
            window.CloseRequested();
            (prefs.ClickRenames, prefs.ClickKeepsName, prefs.FloatingAddressOnClick) = before;
        }

        void Press(Tab tab)
        {
            PlainInput(() => TabMouse(TabRow(window, tab), MouseButton.Left, down: true));
            Check(window.Active == tab && window.TabNameEditor == null,
                $"{prefs.Layout} selects {tab.Label} while the mouse is still down.");
            TabMouse(window, MouseButton.Left, down: false);
            Check(window.Active == tab && window.TabNameEditor == null && !window.IsMouseCaptured,
                "The selecting release ends tracking without renaming.");
        }
    }

    // Set WPF's thread-local position for the routed event without moving the system cursor.
    private static MouseButtonEventArgs TabMouse(FrameworkElement target, MouseButton button, bool down, bool inside = true)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var mouse = Mouse.PrimaryDevice;
        var inputSource = typeof(MouseDevice).GetField("_inputSource", flags)!;
        var position = typeof(MouseDevice).GetField("_lastPosition", flags)!;
        var previousSource = inputSource.GetValue(mouse);
        var previousPosition = position.GetValue(mouse);
        var source = PresentationSource.FromVisual(target)!;
        var point = target.TranslatePoint(inside ? new Point(target.ActualWidth / 2, target.ActualHeight / 2) :
            new Point(-10, -10), (UIElement)source.RootVisual);
        try
        {
            inputSource.SetValue(mouse, Activator.CreateInstance(inputSource.FieldType, flags | BindingFlags.Public,
                binder: null, args: [source], culture: null));
            position.SetValue(mouse, source.CompositionTarget!.TransformToDevice.Transform(point));
            var args = new MouseButtonEventArgs(mouse, Environment.TickCount, button)
                { RoutedEvent = down ? Mouse.PreviewMouseDownEvent : Mouse.PreviewMouseUpEvent };
            target.RaiseEvent(args);
            return args;
        }
        finally
        {
            position.SetValue(mouse, previousPosition);
            inputSource.SetValue(mouse, previousSource);
        }
    }
}
