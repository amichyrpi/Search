using System.Windows.Automation;
using Microsoft.Web.WebView2.Wpf;

namespace Search.Windows;

internal sealed partial class BrowserWindow
{
    internal string? AddressHintSuffix => hint?.Suffix;

    internal (Workspace? Arrival, bool Held, bool Finished, bool Animated, double Milliseconds)? HomeTransition =>
        homeFade is { } fade ? (fade.Arrival, fade.Rest.IsEnabled, fade.Finished,
            fade.Wall.HasAnimatedProperties && !fade.Wall.IsHitTestVisible && stageSurface.Children.Contains(fade.Wall),
            fade.Animation.Duration.TimeSpan.TotalMilliseconds) : null;
}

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
            prefs.HideSidebarUntilHover, prefs.InstantMotion, prefs.SplitsOnDrop, prefs.ProfilesInOneWindow, prefs.ListPins);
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

        BrowserWindow Launch(WindowSession session)
        {
            var host = app.OpenWindow(session, show: false);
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
            var pin = new Tab { Pinned = true, Url = origin + "/home-pin", PutDown = true };
            var initial = new Workspace { Profile = profile, ActiveId = blank.Id, Tabs = [new Tab(), pin, blank] };
            host = Launch(new WindowSession { SpaceId = initial.Id, Spaces = [initial] });
            await Idle(host, token);
            Check(host.Active == blank && AddressEditor(host).IsKeyboardFocused,
                "Launching with a restored blank tab focuses its field, even among other tabs.");
            var blankEditor = AddressEditor(host);
            Check(host.AddressHintSuffix == null, "A fresh field does not mount a completion adorner.");
            var library = app.Library(profile);
            var saved = new Bookmark("Home completion", "https://home-completion.example.org/");
            library.Bookmarks.Add(saved);
            blankEditor.Text = "home-com";
            await Idle(host, token);
            Check(host.AddressHintSuffix?.StartsWith("pletion.example.org") == true && blankEditor.Text == "home-com",
                "The first typed prefix paints its bookmark suffix outside the editable text.");
            blankEditor.Clear();
            library.Bookmarks.Remove(saved);
            await Idle(host, token);
            Check(host.AddressHintSuffix == "", "Clearing the field removes the suggested text.");
            ScrollViewer TabList() => VisualChildren(host).OfType<ScrollViewer>()
                .Single(item => AutomationProperties.GetName(item) == "Tab list");
            var column = TabList();
            Check(host.RunShortcut(Key.T, ModifierKeys.Control), "Ctrl+T opens a new tab from the focused Home field.");
            await Idle(host, token);
            Check(initial.Tabs.Count == 4 && host.Active != blank && host.Active?.Url == Address.Blank &&
                ReferenceEquals(TabList(), column) && AddressEditor(host).IsKeyboardFocused,
                "The new Home focuses its editor and keeps the existing sidebar mounted alongside a pin.");
            var added = host.Active!;
            var homeField = VisualChildren(host).OfType<Button>().Single(button =>
                AutomationProperties.GetName(button) == "New tab field");
            var fieldPane = (Grid)homeField.Parent;
            Check(!homeField.IsVisible && !VisualChildren(fieldPane).OfType<Border>().Any(layer => layer.IsVisible && layer.Effect != null), "The focused editor hides the resting field and its effects together.");
            host.Select(blank, focus: false);
            await Idle(host, token);
            Check(ReferenceEquals(TabList(), column) && homeField.IsLoaded, "Empty Home switches retain the column and field.");
            Check(SystemParameters.HighContrast || HasAddressShadow(homeField, 24, 8),
                "Resting-field shadow matches the field bounds without intercepting input.");
            homeField.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Idle(host, token);
            Check(host.Active == blank && host.Active != added && AddressEditor(host).IsKeyboardFocused,
                "A reused Home field targets the current tab.");
            Check(host.RunShortcut(Key.Y, ModifierKeys.Control), "Ctrl+Y works while the New Tab field has focus.");
            await Idle(host, token);
            Check(host.Active?.Url == Address.History, "Ctrl+Y from New Tab opens History.");
            host.CloseRequested();

            // The first real address changes the divider. After that, keep the
            // same controls mounted even with a folder above the loose rows.
            var listPins = prefs.ListPins;
            prefs.ListPins = true;
            var folder = new TabGroup { PinFolder = true, Name = "Pinned probe" };
            var kept = new Tab { Pinned = true, PinnedAsRow = true, GroupId = folder.Id,
                Url = origin + "/folder-pin", PutDown = true };
            var start = new Tab();
            var pinned = new Workspace { Profile = profile, ActiveId = start.Id, Tabs = [kept, start], Groups = [folder] };
            host = Launch(new WindowSession { SpaceId = pinned.Id, Spaces = [pinned] });
            await Idle(host, token);
            host.Navigate(origin + "/folder-first", typed: true);
            await WaitFor(host.GetPage(start), "/folder-first", token);
            await Idle(host, token);
            var withFolder = TabList();
            var divider = VisualChildren(withFolder).OfType<Grid>()
                .Single(grid => AutomationProperties.GetAutomationId(grid) == "PinnedRowsDivider");
            var adjacent = host.OpenTab();
            await Idle(host, token);
            host.Navigate(origin + "/folder-second", typed: true);
            await WaitFor(host.GetPage(adjacent), "/folder-second", token);
            await Idle(host, token);
            Check(ReferenceEquals(withFolder, TabList()) && divider.IsLoaded && host.Active == adjacent,
                "Navigating from Home preserves the pin folder and divider when another page is open.");
            prefs.HomeTiles = false;
            var blankBefore = host.OpenTab();
            await Idle(host, token);
            Button RestingField() => VisualChildren(host).OfType<Button>().Single(button =>
                AutomationProperties.GetName(button) == "New tab field");
            var originalField = RestingField();
            host.Select(adjacent, focus: false);
            await Idle(host, token);
            var blankAfter = host.OpenTab();
            await Idle(host, token);
            Check(blankAfter != blankBefore && ReferenceEquals(originalField, RestingField()),
                "A web page between empty Home visits reuses the resting field.");
            originalField.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Idle(host, token);
            Check(host.Active == blankAfter && AddressEditor(host).IsKeyboardFocused,
                "A detached Home field binds to the new tab before receiving input.");
            host.Select(adjacent, focus: false);
            prefs.HomeTiles = true;
            host.UpdateHomeSites();
            host.Select(blankBefore, focus: false);
            await Idle(host, token);
            Check(!ReferenceEquals(originalField, RestingField()) &&
                VisualChildren(host).OfType<Button>().Any(button => AutomationProperties.GetName(button) == "Focus site"),
                "A change to saved sites invalidates the detached field.");
            host.Select(adjacent, focus: false);
            await Idle(host, token);
            host.ClosePreparedTab(start);
            await Idle(host, token);
            Check(ReferenceEquals(withFolder, TabList()) && divider.IsLoaded && pinned.Tabs.Contains(kept),
                "Closing a background row leaves the folder mounted.");
            host.CloseRequested();
            prefs.ListPins = listPins;
            await ExerciseOmniboxTransitions(origin, token, Launch, prefs);
            var session = new WindowSession { SpaceId = home.Id, Spaces = [home, away] };
            var window = host = Launch(session);
            var page = window.GetPage(first);
            await WaitFor(page, "/focus-first", token);
            await PageKeys(first, "Restored web page at launch");
            var beforeTitle = TabList();
            await page.Execute("document.title = 'Updated home probe'");
            await WaitForFade(() => first.Title == "Updated home probe", "Document title");
            await Idle(window, token);
            Check(ReferenceEquals(beforeTitle, TabList()) && VisualChildren(beforeTitle).OfType<Button>()
                .Any(button => AutomationProperties.GetName(button) == "Updated home probe"),
                "Updating a document title refreshes its row without replacing the sidebar.");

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

            async Task WaitForFade(Func<bool> done, string label)
            {
                var deadline = Environment.TickCount64 + 5000;
                while (!done() && Environment.TickCount64 < deadline) await Task.Delay(10, token);
                Check(done(), $"{label} did not settle. Last transition {window.HomeTransition}.");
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
                await WaitForFade(() => window.HomeTransition?.Arrival == null, label);
                await Idle(window, token);
                Check(window.Active == tab && window.FloatingAddressVisible && AddressEditor(window).IsKeyboardFocused,
                    $"{label} should focus Home, got {Keyboard.FocusedElement}.");
                return AddressEditor(window);
            }

            Number(second);
            await WaitFor(window.GetPage(second), "/focus-second", token);
            await PageKeys(second, "Numbered switch");
            Check(!page.View.IsKeyboardFocusWithin, "The previous web page releases the keys.");
            // Let the newly loaded foreground page finish its own chrome update.
            await Task.Delay(600, token);
            await Idle(window, token);
            var beforeBackgroundTitle = TabList();
            await page.Execute("document.title = 'Background title probe'");
            await WaitForFade(() => VisualChildren(TabList()).OfType<Button>()
                .Any(button => AutomationProperties.GetName(button) == "Background title probe"), "Background title");
            Check(ReferenceEquals(beforeBackgroundTitle, TabList()) && window.Active == second,
                "A background title change updates only its row and preserves the active page.");
            Cycle(first);
            await PageKeys(first, "Ctrl+Tab between pages");
            Number(empty);
            await FieldKeys(empty, "Numbered switch to blank");
            Cycle(second);
            await PageKeys(second, "Ctrl+Tab from blank");
            Cycle(empty);
            var returned = await FieldKeys(empty, "Ctrl+Tab to blank");
            Check(returned.Text.Length == 0 && returned.IsVisible, "Returning to an empty Home restores the blank field.");
            window.Select(first);
            await PageKeys(first, "Selecting a page row");
            window.Select(second);
            await PageKeys(second, "Selecting the next page row");

            var beforeLink = TabList();
            var link = window.OpenPageLink(second, new Uri(origin + "/focus-behind"), foreground: false, controlClick: false);
            Check(window.Active == second && ReferenceEquals(beforeLink, TabList()),
                "Opening a loose background link keeps the active page and tab list.");
            window.Select(link, focus: false);
            var linkedPage = window.GetPage(link);
            await WaitFor(linkedPage, "/focus-behind", token);
            await Idle(window, token);
            var beforeNavigation = TabList();
            await linkedPage.Execute("location.href = '/focus-navigated'");
            await WaitFor(linkedPage, "/focus-navigated", token);
            await Idle(window, token);
            Check(ReferenceEquals(beforeNavigation, TabList()) && linkedPage.Core!.CanGoBack,
                "A regular page navigation updates its row and history without replacing the tab list.");
            window.Navigate(origin + "/focus-typed", typed: true);
            await WaitFor(linkedPage, "/focus-typed", token);
            await Idle(window, token);
            Check(ReferenceEquals(beforeNavigation, TabList()) && window.Active == link &&
                window.GetPage(link) == linkedPage && linkedPage.Core!.CanGoBack,
                "Committing an address keeps the existing page controller and sidebar.");
            window.Select(second);
            await Idle(window, token);
            var beforeClose = TabList();
            var activePage = window.GetPage(second);
            window.ClosePreparedTab(link);
            await PageKeys(second, "Leaving the inserted page");
            Check(ReferenceEquals(beforeClose, TabList()) && !home.Tabs.Contains(link) &&
                ReferenceEquals(activePage, window.GetPage(second)) && !window.ShortcutNumbers(ModifierKeys.Control).ContainsKey(link.Id),
                "Removing a background page keeps the live page and list while retiring its shortcut.");
            var temporary = window.OpenTab();
            window.Select(second);
            window.Select(temporary);
            await Idle(window, token);
            beforeClose = TabList();
            window.ClosePreparedTab(temporary);
            await Idle(window, token);
            Check(!home.Tabs.Contains(temporary) && ReferenceEquals(beforeClose, TabList()) &&
                window.Active is { } selected && window.ShortcutNumbers(ModifierKeys.Control).ContainsKey(selected.Id),
                "Closing the active loose row keeps the column and a valid numbered selection.");
            window.Select(second);
            await PageKeys(second, "Returning after a foreground close");

            prefs.Sidebar = SidebarState.Icons;
            window.RefreshPreferences();
            await Idle(window, token);
            var iconList = TabList();
            var sizeBefore = iconList.ExtentHeight;
            window.Select(first);
            await PageKeys(first, "Switching from the icon column");
            var iconTab = window.OpenTab();
            await Idle(window, token);
            Check(ReferenceEquals(iconList, TabList()) &&
                Math.Abs(iconList.ExtentHeight - sizeBefore - Metrics.iconTile - 4) < 1,
                "Adding an icon uses one compact slot and keeps the scroll viewer.");
            window.ClosePreparedTab(iconTab);
            window.Select(second);
            await Idle(window, token);
            Check(ReferenceEquals(iconList, TabList()) && Math.Abs(iconList.ExtentHeight - sizeBefore) < 1,
                "Closing an icon restores the original column height.");
            prefs.Sidebar = SidebarState.Full;
            window.RefreshPreferences();
            await Idle(window, token);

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

            prefs.InstantMotion = false;
            window.Select(empty);
            Check(window.HomeTransition == null, "Selecting a blank tab directly never fades the stage.");
            window.Select(first);
            await PageKeys(first, "Leaving Home");
            window.PresentSpace(away, precise: false, animations: false);
            Check(window.HomeTransition == null && window.Active == last, "Reduced motion takes Home immediately.");
            await FieldKeys(last, "Reduced motion");
            window.ChangeSpace(home);
            await PageKeys(first, "Direct space change");

            async Task FirstKey(string label)
            {
                var input = await FieldKeys(last, label);
                TextCompositionManager.StartComposition(new TextComposition(InputManager.Current, input, "q"));
                await Idle(window, token);
                Check(input.Text == "q" && last.Draft == "q", label + " accepts the first character.");
                input.Clear();
            }

            void Preview()
            {
                Check(window.Active == first && !window.AddressEditorOpen &&
                    window.HomeTransition is { Arrival: var destination, Animated: true, Milliseconds: 150 } &&
                    destination == away, "Home fades on stage before changing tabs or creating a text field.");
            }

            if (SystemParameters.ClientAreaAnimation)
            {
                Swipe(160);
                Preview();
                Swipe(-160);
                await Task.Delay(200, token);
                Check(window.HomeTransition == null, "Reversing removes the pending stage transition.");
                await PageKeys(first, "Reversing before the fade completes");

                Swipe(160);
                Preview();
                Swipe(24);
                await WaitForFade(() => window.HomeTransition is { Finished: true, Held: true }, "Held Home preview");
                Check(window.Active == first && !window.AddressEditorOpen,
                    "An unfinished second stroke keeps a faded preview from taking the keyboard.");
                await FirstKey("Letting a short second stroke come to rest");
                Swipe(-160);
                Check(window.HomeTransition is { Arrival: null, Animated: true, Milliseconds: 150 },
                    "Returning to the page fades out Home for 150 ms.");
                await WaitForFade(() => window.HomeTransition == null, "Fade out");
                await PageKeys(first, "After the return fade");

                Swipe(160);
                Swipe(24);
                await WaitForFade(() => window.HomeTransition is { Finished: true, Held: true }, "Second stroke");
                Check(window.RunShortcut(Key.Escape, ModifierKeys.None) && window.HomeTransition == null &&
                    window.Active == last, "Cancelling the second stroke takes the first stroke's destination.");
                await FirstKey("Cancelled follow-up stroke");
                window.ChangeSpace(home);
                await PageKeys(first, "After cancelling a second stroke");

                foreach (var centered in new[] { false, true })
                foreach (var gesture in new[] { false, true })
                {
                    prefs.FieldOnWindow = centered;
                    if (gesture) Swipe(160);
                    else window.ExecuteCommand("spaces.2");
                    Preview();
                    await FirstKey("Landing from a " + (gesture ? "swipe" : "space command"));
                    window.ChangeSpace(home);
                    await PageKeys(first, "Back after typing");
                }
            }

            foreach (var instant in new[] { false, true })
            foreach (var centered in new[] { false, true })
            {
                prefs.InstantMotion = instant;
                prefs.FieldOnWindow = centered;
                Swipe(160);
                if (instant) Check(window.HomeTransition == null && window.Active == last, "Instant mode has no stage fade.");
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

            if (SystemParameters.ClientAreaAnimation)
            {
                nextBlank.Clear();
                prefs.InstantMotion = false;
                var third = new Tab();
                session.Spaces.Add(new Workspace { Name = "Three", Profile = profile, ActiveId = third.Id, Tabs = [third] });
                window.ChangeSpace(home);
                window.Select(first);
                await PageKeys(first, "Before swiping through two blank spaces");
                Swipe(160);
                Preview();
                Swipe(160);
                var final = await FieldKeys(third, "Swiping past a preview to another blank");
                TextCompositionManager.StartComposition(new TextComposition(InputManager.Current, final, "k"));
                await Task.Delay(200, token);
                Check(window.Active == third && third.Draft == "k" && last.Draft.Length == 0 &&
                    window.HomeTransition == null && final.IsKeyboardFocused,
                    "The first fade cannot come back and steal focus from the final blank.");
            }
        }
        finally
        {
            host?.CloseRequested();
            (prefs.ShowsTabShortcuts, prefs.NewTabEveryTime, prefs.NewTabsPrivate, prefs.FloatingNewTab, prefs.SearchSuggestions,
                prefs.HomeTiles, prefs.HomeBookmarks, prefs.HomePage, prefs.AlwaysShowAddress, prefs.FieldOnWindow,
                prefs.UsesSpaces, prefs.WrapSpaces, prefs.SpacesOnControl, prefs.Layout, prefs.Sidebar,
                prefs.HideSidebarUntilHover, prefs.InstantMotion, prefs.SplitsOnDrop, prefs.ProfilesInOneWindow, prefs.ListPins) = before;
        }
    }
}
