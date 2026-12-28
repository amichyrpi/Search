using System.Windows.Automation;
using Microsoft.Web.WebView2.Wpf;

namespace Search.Windows;

internal static partial class SmokeTest
{
    // LaunchFocusTests, TabSwitchFocusTests and the Windows equivalents of
    // NewTabFieldFocusTests. Exercise real controls in a loopback-only profile.
    private static async Task ExerciseHomeFocus(App app, string origin, CancellationToken token)
    {
        Check(app.IsTest && new Uri(origin).IsLoopback, "Home focus requires an isolated smoke profile.");
        var prefs = app.Prefs;
        var before = (prefs.ShowsTabShortcuts, prefs.NewTabEveryTime, prefs.NewTabsPrivate, prefs.FloatingNewTab, prefs.SearchSuggestions,
            prefs.HomeTiles, prefs.HomeBookmarks, prefs.HomePage, prefs.AlwaysShowAddress, prefs.FieldOnWindow,
            prefs.UsesSpaces, prefs.WrapSpaces, prefs.SpacesOnControl, prefs.Layout, prefs.Sidebar,
            prefs.HideSidebarUntilHover, prefs.InstantMotion, prefs.SplitsOnDrop, prefs.ProfilesInOneWindow);
        prefs.ShowsTabShortcuts = prefs.NewTabEveryTime = prefs.HomeTiles = prefs.UsesSpaces = true;
        prefs.NewTabsPrivate = prefs.FloatingNewTab = prefs.SearchSuggestions = prefs.HomeBookmarks = false;
        prefs.AlwaysShowAddress = prefs.WrapSpaces = prefs.SpacesOnControl = prefs.HideSidebarUntilHover = false;
        prefs.ProfilesInOneWindow = false;
        prefs.Layout = TabLayout.Sidebar;
        prefs.Sidebar = SidebarState.Full;
        prefs.HomePage = "";
        var profile = "Profile-" + Guid.NewGuid().ToString("N");
        app.Library(profile).SaveTile("Focus site", origin + "/focus-site");
        var first = new Tab { Url = origin + "/focus-first" };
        var second = new Tab { Url = origin + "/focus-second" };
        var empty = new Tab();
        var last = new Tab();
        var home = new Workspace { Profile = profile, ActiveId = first.Id, Tabs = [first, second, empty] };
        var away = new Workspace { Name = "Away", Profile = profile, ActiveId = last.Id, Tabs = [last] };

        BrowserWindow Launch(params Workspace[] spaces)
        {
            var host = app.OpenWindow(new WindowSession { SpaceId = spaces[0].Id, Spaces = [.. spaces] }, show: false);
            host.FocusContentOnLoad = true;
            host.ShowInTaskbar = false;
            host.WindowStartupLocation = WindowStartupLocation.Manual;
            host.Left = host.Top = -30000;
            host.Show();
            host.Activate();
            return host;
        }

        BrowserWindow? host = null;
        try
        {
            var blank = new Tab();
            host = Launch(new Workspace { Profile = profile, ActiveId = blank.Id, Tabs = [new Tab(), blank] });
            await Idle(host, token);
            Check(host.Active == blank && AddressEditor(host).IsKeyboardFocused,
                "Launching with a restored blank tab focuses its field, even among other tabs.");
            host.CloseRequested();
            var window = host = Launch(home, away);
            var page = window.GetPage(first);
            await WaitFor(page, "/focus-first", token);
            await PageKeys(first, "Restored web page at launch");

            void Number(Tab tab)
            {
                var number = window.ShortcutNumbers(ModifierKeys.Control)[tab.Id];
                Check(window.RunShortcut(Key.D0 + number, ModifierKeys.Control), "Numbered tab shortcut is available.");
            }

            void Cycle(Tab tab)
            {
                for (int n = 0; n < home.Tabs.Count && window.PickedCard != tab; n++)
                    Check(window.RunShortcut(Key.Tab, ModifierKeys.Control), "Ctrl+Tab steps through tabs.");
                Check(window.PickedCard == tab, "The desired tab is highlighted.");
                window.AcceptSwitcher();
            }

            async Task PageKeys(Tab tab, string label)
            {
                await Idle(window, token);
                // WebView2 can transfer keyboard focus into its native child,
                // leaving WPF's Keyboard.FocusedElement null.
                var target = window.GetPage(tab);
                var documentFocused = await target.Execute("document.hasFocus()") == "true";
                Check(window.IsActive && window.Active == tab && target.View.IsVisible &&
                    (target.View.IsKeyboardFocusWithin || documentFocused) && !window.AddressEditorOpen,
                    $"{label} should have the keys, got {Keyboard.FocusedElement}. " +
                    $"Active window {window.IsActive}, intended tab {window.Active == tab}, page visible {target.View.IsVisible}.");
            }

            async Task<TextBox> FieldKeys(Tab tab, string label)
            {
                await Idle(window, token);
                Check(window.Active == tab && window.FloatingAddressVisible && AddressEditor(window).IsKeyboardFocused,
                    $"{label} should focus Home, got {Keyboard.FocusedElement}.");
                return AddressEditor(window);
            }

            Number(second);
            await WaitFor(window.GetPage(second), "/focus-second", token);
            await PageKeys(second, "Numbered switch");
            Check(!page.View.IsKeyboardFocusWithin, "The previous web page releases the keys.");
            Cycle(first);
            await PageKeys(first, "Ctrl+Tab between pages");
            Number(empty);
            await FieldKeys(empty, "Numbered switch to blank");
            Cycle(second);
            await PageKeys(second, "Ctrl+Tab from blank");
            Cycle(empty);
            await FieldKeys(empty, "Ctrl+Tab to blank");
            window.Select(first);
            await PageKeys(first, "Selecting a page row");
            window.Select(second);
            await PageKeys(second, "Selecting the next page row");

            window.Navigate(Address.Blank);
            await WaitFor(window.GetPage(second), Address.Blank, token);
            window.Select(first);
            window.Select(second);
            await PageKeys(second, "A loaded about:blank document remains a web page");

            // Leave a pending focus callback behind while moving to Home.
            window.FocusAddress(true);
            var stale = AddressEditor(window);
            window.Select(empty);
            var field = await FieldKeys(empty, "Switch with a pending page field");
            Check(!stale.IsKeyboardFocused && !stale.IsLoaded, "A removed address field cannot reclaim the keys.");

            // Query WPF at the rendered edges without moving the system pointer.
            var card = VisualChildren(window).OfType<Border>().Single(border =>
                AutomationProperties.GetAutomationId(border) == "FloatingAddressField");
            var wall = VisualChildren(window).OfType<Grid>().Single(grid => grid.Tag is Button resting &&
                AutomationProperties.GetName(resting) == "New tab field");
            var x = card.ActualWidth;
            var y = card.ActualHeight;
            foreach (var point in new[] { new Point(-1, y/2), new Point(x+1, y/2),
                new Point(x/2, -1), new Point(x/2, y+1) })
            {
                var hit = window.InputHitTest(card.TranslatePoint(point, window));
                Check(hit == wall, "Decorative layers pass pointer hits to Home outside the field.");
                var query = new QueryCursorEventArgs(Mouse.PrimaryDevice, Environment.TickCount)
                    { RoutedEvent = Mouse.QueryCursorEvent, Cursor = Cursors.IBeam };
                wall.RaiseEvent(query);
                Check(query.Cursor == Cursors.Arrow, "Home restores the arrow beyond every field edge.");
            }

            var root = (Grid)window.Content;
            var container = new Border { Focusable = true, Width = 12, Height = 12 };
            var editor = new TextBox { Width = 100, Height = 24 };
            root.Children.Add(container);
            root.Children.Add(editor);
            field.Text = "sea";
            field.CaretIndex = 3;
            Check(container.Focus(), "A passive layout container briefly receives focus.");
            await FieldKeys(empty, "A passive container releases focus");
            Check(field.CaretIndex == 3 && field.SelectionLength == 0 && field.Text == "sea",
                "The draft and caret survive layout.");
            Check(editor.Focus(), "Another text editor can receive focus.");
            await Idle(window, token);
            Check(editor.IsKeyboardFocused && !field.IsKeyboardFocused, "Home leaves another text editor alone.");
            field.Clear();
            field.Focus();
            await Idle(window, token);
            Check(window.AddressKey(Key.Tab), "Tab reaches Home tiles.");
            await Idle(window, token);
            Check(Keyboard.FocusedElement is Button tile && AutomationProperties.GetName(tile) == "Focus site",
                "The selected tile keeps focus.");
            field.Focus();

            // Simulate an attached WebView from the pane just left.
            using (var old = new TabPage(window, app, new Tab { Url = origin + "/focus-old" }, profile))
            {
                root.Children.Add(old.View);
                await WaitFor(old, "/focus-old", token);
                var web = VisualChildren(old.View).OfType<WebView2CompositionControl>().Single();
                Keyboard.ClearFocus();
                Check(!web.Focus(), "An unclicked web view cannot take focus over Home.");
                await FieldKeys(empty, "Home after a WebView focus request");
                root.Children.Remove(old.View);
            }

            foreach (var split in new[] { false, true })
            foreach (var centered in new[] { false, true })
            {
                prefs.SplitsOnDrop = split;
                prefs.FieldOnWindow = centered;
                prefs.FloatingNewTab = prefs.AlwaysShowAddress = false;
                window.Select(first);
                window.LaunchNewTab();
                var a = window.Active!;
                await FieldKeys(a, "Ctrl+T creates a focused blank");
                prefs.FloatingNewTab = true;
                window.Select(first);
                window.LaunchNewTab();
                await Idle(window, token);
                Check(window.Launching && AddressEditor(window).IsKeyboardFocused && editor.Focus(),
                    "A floating launch may hand off the keys before the tab changes.");
                window.Select(a);
                await FieldKeys(a, "Floating launch to existing blank");
                prefs.FloatingNewTab = false;
                window.LaunchNewTab();
                var b = window.Active!;
                await FieldKeys(b, "Second blank");
                Check(a != b && editor.Focus(), "A distinct blank may yield to another editor.");
                window.Select(a);
                await FieldKeys(a, "Unfocused blank to blank");
                prefs.AlwaysShowAddress = true;
                window.RefreshPreferences();
                await Idle(window, token);
                window.FocusAddress(false);
                await Idle(window, token);
                Check(!window.FloatingAddressVisible && AddressEditor(window).IsKeyboardFocused && editor.Focus(),
                    "The inline editor can yield the keys.");
                Check(window.RunShortcut(Key.Escape, ModifierKeys.None), "Escape dismisses the inline editor.");
                await FieldKeys(a, "Inline editor to Home");
                window.Select(first);
            }

            prefs.AlwaysShowAddress = false;
            void Swipe(int dx)
            {
                window.UpdateLayout();
                var list = VisualChildren(window).OfType<ScrollViewer>().Single(item =>
                    AutomationProperties.GetName(item) == "Tab list" ||
                    AutomationProperties.GetAutomationId(item) == "NewSpaceScroller");
                Check(window.ScrollTabs(list, dx, 0, false), "The sidebar accepts a horizontal stroke.");
            }

            foreach (var instant in new[] { false, true })
            foreach (var centered in new[] { false, true })
            {
                prefs.InstantMotion = instant;
                prefs.FieldOnWindow = centered;
                Swipe(160);
                var entered = await FieldKeys(last, "Swipe to a blank in the last space");
                Swipe(24);
                Check(await FieldKeys(last, "Short stroke at end") == entered, "A short stroke leaves the editor intact.");
                Swipe(160);
                await Idle(window, token);
                Check(!window.AddressEditorOpen && Keyboard.FocusedElement is TextBox, "The new space name has focus.");
                Swipe(-160);
                var restored = await FieldKeys(last, "Back from the new-space card");
                TextCompositionManager.StartComposition(new TextComposition(InputManager.Current, restored, "q"));
                await Idle(window, token);
                Check(restored.Text == "q" && last.Draft == "q", "The first typed character reaches the restored editor.");
                restored.Clear();
                Swipe(-160);
                await PageKeys(first, "Swiping past a blank returns focus to the web page");
            }
            Swipe(160);
            await FieldKeys(last, "Swipe into Home");
            Swipe(160);
            await Idle(window, token);
            Swipe(-160);
            Swipe(-160);
            await PageKeys(first, "A quick second swipe cannot leave a stale Home editor");
            window.Select(empty);
            await FieldKeys(empty, "First blank");
            Swipe(160);
            var nextBlank = await FieldKeys(last, "Swipe between two blank tabs");
            TextCompositionManager.StartComposition(new TextComposition(InputManager.Current, nextBlank, "z"));
            await Idle(window, token);
            Check(last.Draft == "z" && empty.Draft.Length == 0, "Only the new blank receives the first key.");
        }
        finally
        {
            host?.CloseRequested();
            (prefs.ShowsTabShortcuts, prefs.NewTabEveryTime, prefs.NewTabsPrivate, prefs.FloatingNewTab, prefs.SearchSuggestions,
                prefs.HomeTiles, prefs.HomeBookmarks, prefs.HomePage, prefs.AlwaysShowAddress, prefs.FieldOnWindow,
                prefs.UsesSpaces, prefs.WrapSpaces, prefs.SpacesOnControl, prefs.Layout, prefs.Sidebar,
                prefs.HideSidebarUntilHover, prefs.InstantMotion, prefs.SplitsOnDrop, prefs.ProfilesInOneWindow) = before;
        }
    }
}
