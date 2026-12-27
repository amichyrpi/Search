using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Windows.Interop;
using Forms = System.Windows.Forms;

namespace Search.Windows;

internal static partial class SmokeTest
{
    [DllImport("user32.dll", EntryPoint = "mouse_event")]
    private static extern void HoverMouseEvent(uint flags, uint x, uint y, int data, nint extraInfo);

    [DllImport("user32.dll", EntryPoint = "keybd_event")]
    private static extern void HoverKeyEvent(byte key, byte scan, uint flags, nint extraInfo);

    [DllImport("user32.dll", EntryPoint = "GetForegroundWindow")]
    private static extern nint HoverForeground();

    [DllImport("user32.dll", EntryPoint = "WindowFromPoint")]
    private static extern nint HoverWindowAt(System.Drawing.Point point);

    private static void VerifyInputOwner(bool pointer)
    {
        GetWindowThreadProcessId(HoverForeground(), out var foreground);
        GetWindowThreadProcessId(HoverWindowAt(Forms.Cursor.Position), out var target);
        Check(foreground == Environment.ProcessId && (!pointer || target == Environment.ProcessId),
            "Stop native input if another application has focus or covers the pointer target.");
    }

    // Run in an exclusive interactive desktop. Win32 input exercises WPF hit testing,
    // input staging and pointer transitions between the browser and the owned HWNDs.
    private static async Task ExerciseHoverPointer(App app, string origin, CancellationToken token)
    {
        var prefs = app.Prefs;
        var saved = (prefs.Layout, prefs.Sidebar, prefs.SidebarOnRight, prefs.Narrowed, prefs.HideSidebarUntilHover,
            prefs.UsesSpaces, prefs.ListPins, prefs.ListedPinTiles, prefs.PinFolders, prefs.PinPreviews,
            prefs.TabPreviews, prefs.PinFolderPeek, prefs.InstantMotion);
        var cursor = Forms.Cursor.Position;
        var firstFolder = new TabGroup { Name = "Pointer folder", PinFolder = true, Collapsed = true };
        var secondFolder = new TabGroup { Name = "Pointer next folder", PinFolder = true, Collapsed = true };
        var group = new TabGroup { Name = "Pointer group", Collapsed = true };
        var active = new Tab { Name = "Pointer front tab" };
        var square = new Tab { Pinned = true, Title = "Pointer pin square", Url = origin + "/square", PlayingAudio = true };
        var pin = new Tab { Pinned = true, PinnedAsRow = true, Title = "Pointer pin row", Url = origin + "/row" };
        var loose = new Tab { Title = "Pointer loose tab", Url = origin + "/loose" };
        var replacement = new Tab { Title = "Pointer replacement tab", Url = origin + "/replacement" };
        var folderPage = new Tab { Pinned = true, PinnedAsRow = true, GroupId = firstFolder.Id,
            Title = "Pointer folder page", Url = origin + "/folder" };
        var nextPage = new Tab { Pinned = true, PinnedAsRow = true, GroupId = secondFolder.Id,
            Title = "Pointer next folder page", Url = origin + "/next" };
        var groupPage = new Tab { GroupId = group.Id, Title = "Pointer group page", Url = origin + "/group" };
        var space = new Workspace { Tabs = [active, square, pin, loose, replacement, folderPage, nextPage, groupPage],
            Groups = [firstFolder, secondFolder, group], ActiveId = active.Id };
        BrowserWindow? window = null;
        try
        {
            prefs.Layout = TabLayout.Sidebar;
            prefs.Sidebar = SidebarState.Full;
            prefs.SidebarOnRight = prefs.Narrowed = prefs.HideSidebarUntilHover = prefs.ListedPinTiles = false;
            prefs.UsesSpaces = prefs.ListPins = prefs.PinFolders = prefs.PinPreviews = prefs.TabPreviews =
                prefs.PinFolderPeek = prefs.InstantMotion = true;
            window = app.OpenWindow(new WindowSession { Spaces = [space], SpaceId = space.Id, Maximized = true });
            app.SwitchTo(window);
            await Idle(window, token);
            Check(window.IsActive, "Activate the browser before running the native pointer checks.");
            await Away();

            var start = await Hover(Row(square.Label));
            await Task.Delay(320, token);
            Check(Card(square.Title) is null, "The pin square waits for the full initial dwell.");
            await Until(() => Card(square.Title) is not null, "The pin square shows its native card after resting.");
            Check(Stopwatch.GetElapsedTime(start).TotalMilliseconds >= 550 && !window.HasLivePage(square),
                "First dwell is about 600 ms and does not start the pin’s page.");
            var speaker = VisualChildren(Row(square.Label)).OfType<Button>().Single(IsSpeaker);
            await Hover(speaker);
            Click();
            await Until(() => square.Muted, "The corner speaker receives a native left click.");
            Check(Card(square.Title) is not null && window.Active == active, "The speaker leaves the pin’s preview and selected tab in place.");

            start = await Hover(Row(pin.Label));
            Check(Card(square.Title) is not null, "The first pin’s card survives the pointer crossing to the row.");
            await Until(() => Card(pin.Title) is not null, "The next pin takes over before a fresh dwell could finish.", 375);
            Check(Stopwatch.GetElapsedTime(start).TotalMilliseconds >= 55 && Card(square.Title) is null,
                "The warm handoff uses the shorter delay and replaces the first card.");
            VerifyInputOwner(true);
            HoverMouseEvent(0x0800, 0, 0, -120, 0);
            await Until(() => Card(pin.Title) is null, "Wheel input dismisses the card.");

            await Hover(Row(loose.Label));
            await Away();
            await Task.Delay(700, token);
            Check(Card(loose.Title) is null, "Leaving a loose row before dwell cancels its preview.");
            await Hover(Row(active.Label));
            await Task.Delay(700, token);
            Check(Card(active.Label) is null, "The visible tab has no hover card.");

            var oldRow = Row(loose.Label);
            var slot = oldRow.TranslatePoint(new Point(), window);
            await Hover(oldRow);
            await Until(() => Card(loose.Title) is not null, "The initial row anchors its own preview.");
            await Away();
            var firstIndex = space.Tabs.IndexOf(loose);
            var nextIndex = space.Tabs.IndexOf(replacement);
            (space.Tabs[firstIndex], space.Tabs[nextIndex]) = (replacement, loose);
            window.RefreshPreferences();
            await Idle(window, token);
            var newRow = Row(replacement.Label);
            Check(!oldRow.IsLoaded && newRow.TranslatePoint(new Point(), window) == slot &&
                Row(loose.Label).TranslatePoint(new Point(), window) != slot,
                "The old preview row unloads and a different tab takes its position.");
            await Hover(newRow);
            await Until(() => Card(replacement.Title) is not null, "The same row position now previews the replacement tab.");
            Check(Card(loose.Title) is null, "The old tab has no preview at its previous position.");
            prefs.TabPreviews = false;
            window.RefreshPreferences();
            await Away();
            await Hover(Row(replacement.Label));
            await Task.Delay(700, token);
            Check(Card(replacement.Title) is null, "Disabling tab previews removes the rebuilt row's hover card.");
            prefs.TabPreviews = true;
            window.RefreshPreferences();
            await Away();
            await Hover(Row(loose.Label));
            await Until(() => Card(loose.Title) is not null, "Re-enabling previews anchors the original tab at its new row.");
            await Away();

            await Hover(Row(firstFolder.Name));
            Tap(Key.F8);
            await Task.Delay(575, token);
            Check(Card(firstFolder.Name) is null, "A key cancels a waiting folded list.");
            await Away();
            var firstHeading = Row(firstFolder.Name);
            var nextHeading = Row(secondFolder.Name);
            start = await Hover(firstHeading);
            await Task.Delay(260, token);
            Check(Card(firstFolder.Name) is null, "The list waits on its heading.");
            await Until(() => Card(firstFolder.Name) is not null, "The folded pin folder opens on a native pointer dwell.");
            Check(Stopwatch.GetElapsedTime(start).TotalMilliseconds >= 465, "Folder dwell is about 500 ms.");
            var firstList = Card(firstFolder.Name);
            await Hover(nextHeading);
            Check(Card(firstFolder.Name) == firstList, "The previous list remains during the crossing grace.");
            // WPF can notify the heading left after the one entered.
            firstHeading.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.MouseLeaveEvent });
            await Until(() => Card(secondFolder.Name) is not null, "The old list expiring cannot cancel the next heading’s dwell.");
            Check(Card(firstFolder.Name) is null, "Only the next list remains.");
            await Hover(firstHeading);
            nextHeading.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
            await Until(() => Card(firstFolder.Name) is not null, "Unloading the previous heading cannot cancel the pending list.");

            firstList = Card(firstFolder.Name)!;
            var nested = Row(folderPage.Label, firstList);
            Check(firstHeading.Focus(), "The heading can start with keyboard focus.");
            var focus = Keyboard.FocusedElement;
            await Hover(nested);
            await Until(() => Card(folderPage.Title, list: false) is not null, "Resting on a list row shows its child preview.");
            Check(Card(firstFolder.Name) == firstList && Keyboard.FocusedElement == focus && !window.HasLivePage(folderPage),
                "Crossing into the list keeps it open without changing focus or loading a page.");
            await Hover(firstHeading);
            Check(Card(firstFolder.Name) == firstList, "Returning to the heading keeps the same list open.");
            await Away();
            await Task.Delay(160, token);
            Check(Card(firstFolder.Name) == firstList, "Leaving the list keeps its crossing grace.");
            await Until(() => Card(firstFolder.Name) is null, "Resting away from both surfaces closes the list.");
            Check(Card(folderPage.Title, list: false) is null, "The list’s child preview goes with it.");

            await Hover(firstHeading);
            await Away();
            await Task.Delay(575, token);
            Check(Card(firstFolder.Name) is null, "Leaving the heading before dwell cancels its list.");
            firstHeading.Focus();
            Tap(Key.F2);
            await Until(() => window.TabNameEditor is not null, "The folder heading enters inline rename.");
            await Hover(firstHeading);
            await Task.Delay(575, token);
            Check(Card(firstFolder.Name) is null, "A folder being renamed does not open a list.");
            Tap(Key.Escape);
            await Away();
            await Idle(window, token);

            prefs.Sidebar = SidebarState.Icons;
            prefs.SidebarOnRight = true;
            window.RefreshPreferences();
            await Idle(window, token);
            var tile = Row(loose.Label);
            await Hover(tile);
            await Until(() => Card(loose.Title) is not null, "The all-tabs setting also covers tiles in the column of icons.");
            var rightCard = Card(loose.Title)!;
            Check(rightCard.PointToScreen(new Point(rightCard.ActualWidth, 0)).X <= tile.PointToScreen(new Point()).X,
                "A preview in a right-hand column appears to the left of its tile.");
            Tap(Key.F8);
            await Until(() => Card(loose.Title) is null, "A native key dismisses the loose tab preview.");

            prefs.Layout = TabLayout.AcrossTop;
            window.RefreshPreferences();
            await Idle(window, token);
            await Hover(Row(square.Label));
            await Task.Delay(700, token);
            Check(Card(square.Title) is null, "Across-the-top pins keep their tooltip treatment.");
            var groupHeading = Row(group.Name);
            await Hover(groupHeading);
            await Until(() => Card(group.Name) is not null, "A folded group in the top strip opens a list.");
            var groupList = Card(group.Name)!;
            Check(groupList.PointToScreen(new Point()).Y >= groupHeading.PointToScreen(new Point(0, groupHeading.ActualHeight)).Y,
                "The group list opens beneath the top strip heading.");
            await Hover(Row(groupPage.Label, groupList));
            await Until(() => Card(groupPage.Title, list: false) is not null, "A loose list row can preview in the top layout.");
            Click();
            await Until(() => window.Active == groupPage, "A native click in the list selects its page.");
            Check(group.Collapsed && Card(group.Name) is null, "Selecting a row closes its list and keeps the group folded.");

            // Opening another browser window deactivates the owner while its list waits.
            await Idle(window, token);
            await Hover(Row(group.Name));
            var other = app.OpenWindow(new WindowSession());
            try
            {
                app.SwitchTo(other);
                await Until(() => !window.IsActive, "A second window deactivates the preview owner.");
                await Task.Delay(575, token);
                Check(Card(group.Name) is null, "A list waiting in a background window never opens.");
            }
            finally { other.CloseRequested(); }
        }
        finally
        {
            Forms.Cursor.Position = cursor;
            window?.CloseRequested();
            (prefs.Layout, prefs.Sidebar, prefs.SidebarOnRight, prefs.Narrowed, prefs.HideSidebarUntilHover,
                prefs.UsesSpaces, prefs.ListPins, prefs.ListedPinTiles, prefs.PinFolders, prefs.PinPreviews,
                prefs.TabPreviews, prefs.PinFolderPeek, prefs.InstantMotion) = saved;
        }

        Border? Card(string? name, bool? list = null) => PresentationSource.CurrentSources.OfType<HwndSource>()
            .Select(source => (source.RootVisual as Border)?.Child).OfType<Border>().FirstOrDefault(card =>
                (card.Child is Grid || card.Child is StackPanel) &&
                (list is null || list.Value == (card.Child is Grid)) &&
                VisualChildren(card).OfType<TextBlock>().Any(label => label.Text == name));

        Button Row(string name, DependencyObject? root = null) => VisualChildren(root ?? window!).OfType<Button>()
            .Single(button => button.IsVisible && AutomationProperties.GetName(button) == name);

        static bool IsSpeaker(Button button) => button.IsVisible && button.ToolTip is "Mute tab" or "Unmute tab";

        async Task<long> Hover(Button button)
        {
            var start = Stopwatch.GetTimestamp();
            Move(button.PointToScreen(new Point(button.ActualWidth / 2, button.ActualHeight / 2)));
            await Until(() => button.IsMouseOver, $"The native pointer enters {AutomationProperties.GetName(button)}.");
            return start;
        }

        async Task Away()
        {
            var previous = Mouse.DirectlyOver;
            Move(window!.PointToScreen(new Point(window.ActualWidth / 2, window.ActualHeight * .8)));
            if (previous is DependencyObject visual && Window.GetWindow(visual) == window &&
                VisualChildren(window).OfType<Button>().Any(button => button.IsMouseOver))
                await Until(() => Mouse.DirectlyOver != previous, "The pointer leaves the previous heading.");
            await Idle(window, token);
        }

        static void Move(Point point) => Forms.Cursor.Position = new System.Drawing.Point((int)point.X, (int)point.Y);

        static void Click()
        {
            VerifyInputOwner(true);
            HoverMouseEvent(0x0002, 0, 0, 0, 0);
            HoverMouseEvent(0x0004, 0, 0, 0, 0);
        }

        static void Tap(Key key)
        {
            VerifyInputOwner(false);
            var virtualKey = (byte)KeyInterop.VirtualKeyFromKey(key);
            HoverKeyEvent(virtualKey, 0, 0, 0);
            HoverKeyEvent(virtualKey, 0, 2, 0);
        }

        async Task Until(Func<bool> ready, string assertion, int milliseconds = 1800)
        {
            var clock = Stopwatch.StartNew();
            while (!ready() && clock.ElapsedMilliseconds < milliseconds) await Task.Delay(15, token);
            Check(ready(), assertion);
        }
    }
}
