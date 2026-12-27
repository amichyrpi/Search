using System.Text.Json;
using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseTabHistory(App app, string origin, CancellationToken token)
    {
        Check(app.IsTest && new Uri(origin).IsLoopback, "Tab history smoke uses a test profile and a loopback fixture.");
        var prefs = app.Prefs;
        var before = (prefs.Layout, prefs.Sidebar, prefs.ShowBack, prefs.ShowForward, prefs.AddressBarCommands,
            prefs.ReturnTakesTop, prefs.SearchSuggestions, prefs.SaveHistory, prefs.PaneToolbars,
            prefs.AlwaysShowAddress, prefs.AddressAbovePage, prefs.Welcomed);
        var profile = "TabHistory-" + Guid.NewGuid().ToString("N");
        var regular = new Tab { Url = origin + "/tab-history-first" };
        var other = new Tab { Url = origin + "/tab-history-other" };
        var privateTab = new Tab { Url = origin + "/tab-history-private-first", Private = true };
        var space = new Workspace { Profile = profile, ActiveId = regular.Id, Tabs = [regular, other, privateTab],
            Splits = [[regular.Id, other.Id]] };
        prefs.Layout = TabLayout.Sidebar;
        prefs.Sidebar = SidebarState.Full;
        prefs.ShowBack = prefs.ShowForward = prefs.AddressBarCommands = prefs.SaveHistory = prefs.PaneToolbars = true;
        prefs.AlwaysShowAddress = prefs.AddressAbovePage = prefs.Welcomed = true;
        prefs.SearchSuggestions = prefs.ReturnTakesTop = false;
        var window = app.OpenWindow(new WindowSession { Width = 1180, Height = 707, SpaceId = space.Id, Spaces = [space] },
            show: false);
        window.ShowActivated = false;
        window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -30000;
        window.Show();

        static string[] Names(ContextMenu menu) => menu.Items.OfType<MenuItem>().Select(AutomationProperties.GetName).ToArray();
        ContextMenu? Menu() => PresentationSource.CurrentSources.OfType<PresentationSource>()
            .SelectMany(source => VisualChildren(source.RootVisual)).OfType<ContextMenu>().FirstOrDefault(candidate =>
                candidate.IsOpen && candidate.PlacementTarget != null && window.IsAncestorOf(candidate.PlacementTarget));
        async Task<ContextMenu> OpenMenu()
        {
            for (var attempt = 0; attempt < 160; attempt++)
            {
                if (Menu() is { } menu) return menu;
                await Task.Delay(25, token);
            }
            throw new InvalidOperationException("The tab history menu did not open.");
        }
        async Task Load(TabPage page, string path, string title, bool navigate = true)
        {
            if (navigate) page.Navigate(new Uri(origin + path));
            await WaitFor(page, path, token);
            await page.Execute("document.title = " + JsonSerializer.Serialize(title));
            while (page.Tab.Title != title) await Task.Delay(25, token);
            await Idle(window, token);
        }
        void Choose(ContextMenu menu, string title)
        {
            var item = menu.Items.OfType<MenuItem>().Single(entry => AutomationProperties.GetName(entry) == title);
            item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, item));
            menu.IsOpen = false;
        }
        async Task<string[]> Offers(string query)
        {
            window.FocusAddress(true);
            await Idle(window, token);
            AddressEditor(window).Text = query;
            await Idle(window, token);
            return Suggestions(window).Items.OfType<ListBoxItem>().Select(AutomationProperties.GetName).ToArray();
        }
        try
        {
            var page = window.GetPage(regular);
            await Load(page, "/tab-history-first", "First", navigate: false);
            Check(await window.ShowTabHistory(true) == null && await window.ShowTabHistory(false) == null,
                "A new page has neither history menu.");
            Check(!(await Offers("back history")).Contains("Show Back History"), "No Back offer for an empty list.");
            window.AddressKey(Key.Escape);
            await Load(page, "/tab-history-repeat", "Early repeat");
            await Load(page, "/tab-history-middle", "Middle");
            await Load(page, "/tab-history-repeat", "Recent repeat");
            await Load(page, "/tab-history-last", "Last");
            Check((await Offers("back history")).Contains("Show Back History") && Suggestions(window).SelectedIndex == -1,
                "Back History appears as a selectable suggestion below the search.");
            Check(!(await Offers("forward history")).Contains("Show Forward History"), "No Forward offer at the final entry.");
            Check((await Offers("> show back history"))[0] == "Show Back History" && window.AddressKey(Key.Enter),
                "The address palette activates the live Back History command.");
            var back = await OpenMenu();
            Check(Names(back).SequenceEqual(["Recent repeat", "Middle", "Early repeat", "First"]) &&
                back.PlacementTarget is Button, "The menu displays engine titles nearest first and opens under Back.");
            await Idle(window, token);
            Check(back.Items.OfType<MenuItem>().All(item => item.Icon is FrameworkElement { IsVisible: true, ActualWidth: > 0 }),
                "Back history displays each favicon or its globe fallback.");
            Choose(back, "Early repeat");
            await WaitFor(page, "/tab-history-repeat", token);
            var forward = await window.ShowTabHistory(false);
            Check(forward != null && Names(forward).SequenceEqual(["Middle", "Recent repeat", "Last"]),
                "Selecting the earlier duplicate jumps to its native entry ID and preserves the forward branch.");
            await Idle(window, token);
            Check(forward!.Items.OfType<MenuItem>().All(item => item.Icon is FrameworkElement { IsVisible: true, ActualWidth: > 0 }),
                "Forward history displays each favicon or its globe fallback.");
            forward.IsOpen = false;
            Check(window.RunShortcut(Key.Right, ModifierKeys.Alt), "Ordinary Forward retains its shortcut.");
            await WaitFor(page, "/tab-history-middle", token);
            Check(window.RunShortcut(Key.Left, ModifierKeys.Alt), "Ordinary Back retains its shortcut.");
            await WaitFor(page, "/tab-history-repeat", token);
            forward = await window.ShowTabHistory(false);
            Choose(forward!, "Last");
            await WaitFor(page, "/tab-history-last", token);
            await Idle(window, token);

            Button NavigationButton(string name) => VisualChildren(VisualChildren(window).OfType<Border>().Single(border =>
                AutomationProperties.GetAutomationId(border) == "PaneToolbar-" + regular.Id)).OfType<Button>().Single(button =>
                    AutomationProperties.GetName(button) == name);
            var backButton = NavigationButton("Back");
            HistoryMouseDown(backButton);
            Check(!HistoryMouseUp(backButton), "Releasing Back before the hold leaves its ordinary click available.");
            await Task.Delay(500, token);
            Check(Menu() == null, "A short press does not open History after release.");

            HistoryMouseDown(backButton);
            backButton.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount) { RoutedEvent = Mouse.MouseLeaveEvent });
            await Task.Delay(500, token);
            Check(Menu() == null && !HistoryMouseUp(backButton), "Leaving the button cancels a Back hold.");
            backButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, backButton));
            await WaitFor(page, "/tab-history-repeat", token);
            await Idle(window, token);

            var forwardButton = NavigationButton("Forward");
            HistoryMouseDown(forwardButton);
            forward = await OpenMenu();
            Check(forward.PlacementTarget is Button target && AutomationProperties.GetName(target) == "Forward" &&
                forward.Placement == PlacementMode.MousePoint && forward.Items.Count == 1 &&
                forward.Items[0] is MenuItem { ToolTip: string url } && url == origin + "/tab-history-last",
                $"Holding Forward opens its one forward entry under the pointer. Placement {forward.Placement}, rows {string.Join(", ", Names(forward))}.");
            var last = (MenuItem)forward.Items[0];
            var release = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                { RoutedEvent = Mouse.PreviewMouseUpEvent };
            last.RaiseEvent(release);
            Check(release.Handled, "Releasing the held press over a row picks it.");
            await WaitFor(page, "/tab-history-last", token);
            await Idle(window, token);

            forwardButton = NavigationButton("Forward");
            HistoryMouseDown(forwardButton);
            await Task.Delay(500, token);
            Check(Menu() == null && !HistoryMouseUp(forwardButton), "Holding Forward with no history does not consume the click.");
            backButton = NavigationButton("Back");
            HistoryMouseDown(backButton);
            back = await OpenMenu();
            Check(Names(back).Length == 4 && HistoryMouseUp(backButton) &&
                page.Tab.Url == origin + "/tab-history-last",
                "A Back hold consumes its release over the button and preserves the current entry.");
            back.IsOpen = false;
            HistoryMouseDown(backButton);
            Check(!HistoryMouseUp(backButton), "A completed hold does not swallow the next short click.");

            var front = window.GetPage(other);
            await WaitFor(front, "/tab-history-other", token);
            window.Select(other);
            await Idle(window, token);
            Check(await window.ShowTabHistory(true) == null, "The other split pane has its own empty history.");
            var toolbar = VisualChildren(window).OfType<Border>().Single(border =>
                AutomationProperties.GetAutomationId(border) == "PaneToolbar-" + regular.Id);
            var button = VisualChildren(toolbar).OfType<Button>().Single(control => AutomationProperties.GetName(control) == "Back");
            button.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Right)
                { RoutedEvent = UIElement.PreviewMouseRightButtonUpEvent });
            back = await OpenMenu();
            Check(ReferenceEquals(back.PlacementTarget, button) && window.Active == other,
                "Right-click opens the background pane's history without selecting it.");
            Choose(back, "First");
            await WaitFor(page, "/tab-history-first", token);
            Check(window.Active == regular && front.Tab.Url.EndsWith("/tab-history-other", StringComparison.Ordinal),
                "A history choice activates and navigates its own split pane.");

            prefs.ShowForward = false;
            window.RefreshPreferences();
            await Idle(window, token);
            var oldShortcut = prefs.Shortcuts.GetValueOrDefault(AddressCommands.ForwardHistory);
            prefs.Shortcuts[AddressCommands.ForwardHistory] = "Ctrl+Alt+F10";
            try
            {
                Check(window.RunShortcut(Key.F10, ModifierKeys.Control | ModifierKeys.Alt),
                    "Forward History has a configurable shortcut.");
                forward = await OpenMenu();
                Check(ReferenceEquals(forward.PlacementTarget, page.View) && Names(forward).Length == 4,
                    "The shortcut anchors History to the page when its Forward button is hidden.");
            }
            finally
            {
                if (oldShortcut == null) prefs.Shortcuts.Remove(AddressCommands.ForwardHistory);
                else prefs.Shortcuts[AddressCommands.ForwardHistory] = oldShortcut;
            }
            var stale = forward!.Items.OfType<MenuItem>().Single(item => Equals(item.ToolTip, origin + "/tab-history-middle"));
            await Load(page, "/tab-history-branch", "Replacement");
            stale.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, stale));
            forward.IsOpen = false;
            await Idle(window, token);
            Check(page.Tab.Title == "Replacement" && await window.ShowTabHistory(false) == null,
                "A menu choice cannot reopen an entry removed from the native forward branch.");

            window.Select(privateTab);
            var privatePage = window.GetPage(privateTab);
            await Load(privatePage, "/tab-history-private-first", "Private first", navigate: false);
            await Load(privatePage, "/tab-history-private-next", "Private next");
            back = await window.ShowTabHistory(true) ?? throw new InvalidOperationException("Missing private Back History.");
            Check(Names(back).SequenceEqual(["Private first"]), "A private tab's menu has only its own title.");
            Choose(back, "Private first");
            await WaitFor(privatePage, "/tab-history-private-first", token);
            Check(app.Library(profile).HistoryAcrossSpaces().All(visit => !visit.Url.Contains("/tab-history-private-", StringComparison.Ordinal)),
                "Reading and navigating private tab history records no private visits.");
        }
        finally
        {
            if (!window.IsClosed) window.CloseRequested();
            app.ClearHistory(profile);
            (prefs.Layout, prefs.Sidebar, prefs.ShowBack, prefs.ShowForward, prefs.AddressBarCommands,
                prefs.ReturnTakesTop, prefs.SearchSuggestions, prefs.SaveHistory, prefs.PaneToolbars,
                prefs.AlwaysShowAddress, prefs.AddressAbovePage, prefs.Welcomed) = before;
        }
    }

    // Routed mouse input keeps the real WPF timer and popup while leaving the desktop cursor alone.
    private static void HistoryMouseDown(Button button) => button.RaiseEvent(
        new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
            { RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent });

    private static bool HistoryMouseUp(Button button)
    {
        var release = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
            { RoutedEvent = UIElement.PreviewMouseLeftButtonUpEvent };
        button.RaiseEvent(release);
        return release.Handled;
    }
}
