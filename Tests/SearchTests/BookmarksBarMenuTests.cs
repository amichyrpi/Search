using System.Windows.Automation;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseBookmarkBar(App app, string origin, CancellationToken token)
    {
        var prefs = app.Prefs;
        var handoff = prefs.OffersOtherBrowsers;
        var before = (prefs.Layout, prefs.Sidebar, prefs.ShowBookmarksBar, prefs.BookmarksInSidebar,
            prefs.BookmarksIconsOnly, prefs.BookmarksNewTabOnly, prefs.AlwaysShowAddress, prefs.AddressAbovePage,
            prefs.BookmarksFromMenu, prefs.PrivateTabsInSeparateWindow, prefs.HideSidebarUntilHover, prefs.FloatingAddressOnCommand);
        prefs.Layout = TabLayout.Sidebar;
        prefs.Sidebar = SidebarState.Full;
        prefs.ShowBookmarksBar = prefs.BookmarksFromMenu = true;
        prefs.BookmarksIconsOnly = prefs.BookmarksInSidebar = prefs.BookmarksNewTabOnly = false;
        prefs.HideSidebarUntilHover = prefs.PrivateTabsInSeparateWindow = prefs.AlwaysShowAddress = false;
        var profile = "Profile-" + Guid.NewGuid().ToString("N");
        var library = app.Library(profile);
        library.AddBookmarkFolder("Reading");
        library.AddBookmarkFolder("Inside", "Reading");
        library.AddBookmark("Nested source", origin + "/nested", "Reading / Inside");
        library.AddBookmark("Story", origin + "/story", "Reading");
        library.AddBookmark("Review", origin + "/review", "Reading");
        library.AddBookmark("Analysis", origin + "/analysis", "Reading");
        library.AddBookmarkFolder("Nested only");
        library.AddBookmarkFolder("Deep", "Nested only");
        library.AddBookmark("Deep link", origin + "/deep", "Nested only / Deep");
        for (var index = 0; index < 32; index++)
            library.AddBookmark($"Saved article {index}", origin + "/link-" + index, "");
        var first = new Tab();
        var space = new Workspace { Profile = profile, ActiveId = first.Id, Tabs = [first] };
        var window = app.OpenWindow(new WindowSession { SpaceId = space.Id, Spaces = [space], Width = 990 });
        Button? Find(string title) => VisualChildren(window).OfType<Button>().FirstOrDefault(button =>
            button.IsVisible && AutomationProperties.GetName(button) == title);
        void Click(string label)
        {
            var button = Find(label) ?? throw new InvalidOperationException("Missing bookmark button " + label);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
        (ContextMenu Menu, MenuItem Choice) Command(string label, string action)
        {
            var menu = Find(label)?.ContextMenu ?? throw new InvalidOperationException("Missing bookmark menu " + label);
            var choice = menu.Items.OfType<MenuItem>().Single(item => item.Header?.ToString() == action);
            return (menu, choice);
        }
        void Menu(string label, string action)
        {
            var (menu, choice) = Command(label, action);
            menu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent, menu));
            Check(choice.IsEnabled, "Bookmark action available: " + action);
            choice.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        }
        async Task Layout()
        {
            window.RefreshPreferences();
            await Idle(window, token);
            window.UpdateLayout();
        }
        try
        {
            await Layout();
            Check(Find("Reading") != null && Find("Saved article 0") != null && Find("More bookmarks") != null &&
                Find("Saved article 31") == null, "The measured bookmarks bar overflows to a menu.");
            var width = Find("Saved article 0")!.ActualWidth;
            prefs.BookmarksIconsOnly = true;
            await Layout();
            Check(Find("Saved article 0")!.ActualWidth < width && Find("Reading")!.ActualWidth > Find("Saved article 0")!.ActualWidth,
                "Icons only preserves folder names.");
            prefs.BookmarksInSidebar = true;
            prefs.BookmarksIconsOnly = false;
            await Layout();
            Check(Find("More bookmarks") == null && Find("Story") == null, "Sidebar bookmarks start with folders closed.");
            Click("Reading");
            await Idle(window, token);
            Check(Find("Story") != null && Find("Nested source") == null, "Only the first level opened inline.");
            Click("Inside");
            await Idle(window, token);
            Check(Find("Nested source") != null, "Nested folders open in place.");
            prefs.Layout = TabLayout.AcrossTop;
            await Layout();
            var position = Find("Reading")!.TranslatePoint(new Point(), window);
            Check(position.Y > BookmarksBar.height / 2 && Find("More bookmarks") != null, "The bar sits below the tab strip.");
            prefs.Layout = TabLayout.Sidebar;
            prefs.Sidebar = SidebarState.Hidden;
            prefs.BookmarksInSidebar = false;
            await Layout();
            Check(Find("Reading") == null, "Folding hides the bookmarks bar with the tabs.");
            prefs.AddressAbovePage = prefs.AlwaysShowAddress = true;
            await Layout();
            Check(Find("Reading") != null, "Folding keeps the bar below the address above the page.");
            prefs.AlwaysShowAddress = false;
            prefs.BookmarksNewTabOnly = true;
            await Layout();
            Click("Saved article 0");
            await WaitFor(window.GetPage(first), "/link-0", token);
            Check(Find("Reading") == null && first == window.Active && space.Tabs.Count == 1, "A bookmark takes over a blank tab.");
            prefs.BookmarksNewTabOnly = false;
            prefs.Sidebar = SidebarState.Full;
            await Layout();
            window.TestBrowsers = [new("Windows test", @"X:\TestBrowser.exe")];
            prefs.OffersOtherBrowsers = true;
            MenuItem? BrowserChoice(Button target)
            {
                var menu = BrowserWindow.PrepareTabMenu(target)!;
                menu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent, menu));
                return menu.Items.OfType<MenuItem>().SingleOrDefault(item => item.Header?.ToString() == "Open in Another Browser")?
                    .Items.OfType<MenuItem>().Single();
            }
            Button ForTab(Tab tab) => VisualChildren(window).OfType<Button>().Single(button =>
                button.IsVisible && AutomationProperties.GetName(button) == tab.Label);
            var browser = BrowserChoice(ForTab(first))!;
            browser.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Check(window.TestBrowserRequest?.ArgumentList.Single() == first.Url, "A tab offers its own web address.");
            var fromBookmark = BrowserChoice(Find("Saved article 1")!)!;
            prefs.OffersOtherBrowsers = false;
            fromBookmark.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Check(window.TestBrowserRequest?.ArgumentList.Single() == first.Url &&
                BrowserChoice(Find("Saved article 1")!) == null, "A stale browser action respects the current preference.");
            prefs.OffersOtherBrowsers = true;
            BrowserChoice(Find("Saved article 1")!)!.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Check(window.TestBrowserRequest?.ArgumentList.Single() == origin + "/link-1",
                "The bookmark menu offers the saved address independently of the visible tab.");

            // Windows always supports groups. A folder with no direct links cannot create one.
            var beforeCommands = space.Tabs.Count;
            var (_, unavailableGroup) = Command("Nested only", "Open all in tab group");
            Check(!unavailableGroup.IsEnabled, "A folder with only subfolders does not offer a tab group.");
            unavailableGroup.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Check(space.Tabs.Count == beforeCommands && space.Groups.Count == 0 && window.Active == first,
                "An unavailable group command leaves the tabs, groups and selection alone.");
            Menu("Reading", "Open all in tab group");
            await Idle(window, token);
            var group = space.Groups.Single(row => row.Name == "Reading");
            Check(space.Tabs.Where(tab => tab.GroupId == group.Id).Select(tab => tab.Url)
                    .SequenceEqual(new[] { origin + "/story", origin + "/review", origin + "/analysis" }) &&
                window.Active?.Url == origin + "/story" && !app.Windows.OfType<Window>().Any(candidate => candidate.Owner == window),
                "Open all creates a group already named Reading, with its direct links in order and the first in front.");
            var anchor = window.Active!;
            var (splitMenu, split) = Command("Saved article 1", "Open in Split View");
            Check(split.IsEnabled, "A page can be paired with the bookmark.");
            var history = window.OpenTab(Address.History);
            await Idle(window, token);
            beforeCommands = space.Tabs.Count;
            split.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            splitMenu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent, splitMenu));
            Check(!split.IsEnabled && space.Splits.Count == 0 && space.Tabs.Count == beforeCommands && window.Active == history,
                "A stale split command cannot open a tab when the active page cannot be split.");
            window.Select(anchor);
            await Idle(window, token);
            splitMenu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent, splitMenu));
            Check(split.IsEnabled, "The same split command is available again when a page can be paired.");
            split.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await Idle(window, token);
            Check(window.Active is { } paired && paired.Url == origin + "/link-1" &&
                space.Splits.Single().ToHashSet().SetEquals([anchor.Id, paired.Id]), "A bookmark opens alongside the foreground page.");

            prefs.FloatingAddressOnCommand = true;
            window.ExecuteCommand("address");
            await Idle(window, token);
            bool EditingAddress() => VisualChildren(window).OfType<TextBox>().Any(box => box.IsVisible &&
                AutomationProperties.GetAutomationId(box) == "AddressEditor");
            Check(EditingAddress(), "The address editor is open before invoking the private command.");
            beforeCommands = space.Tabs.Count;
            Menu("Saved article 2", "Open in private tab");
            await Idle(window, token);
            Check(window.Active is { Private: true } && window.Active.Url == origin + "/link-2" &&
                space.Tabs.Count == beforeCommands + 1 && !EditingAddress(),
                "The bookmark opens in a new foreground private tab and closes the address editor.");
            // The local fixture serves the same document title on every route.
            window.Active!.Name = "Private handoff fixture";
            await Layout();
            Check(BrowserChoice(Find("Saved article 1")!) == null && BrowserChoice(ForTab(window.Active!)) == null,
                "The same bookmark and the current tab omit browser handoff in private browsing.");
        }
        finally
        {
            prefs.OffersOtherBrowsers = handoff;
            if (!window.IsClosed) window.CloseRequested();
            app.ClearHistory(profile);
            (prefs.Layout, prefs.Sidebar, prefs.ShowBookmarksBar, prefs.BookmarksInSidebar,
                prefs.BookmarksIconsOnly, prefs.BookmarksNewTabOnly, prefs.AlwaysShowAddress, prefs.AddressAbovePage,
                prefs.BookmarksFromMenu, prefs.PrivateTabsInSeparateWindow, prefs.HideSidebarUntilHover, prefs.FloatingAddressOnCommand) = before;
            app.PreferencesChanged();
        }
    }
}
