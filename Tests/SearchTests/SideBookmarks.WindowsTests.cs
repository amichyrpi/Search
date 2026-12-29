using System.Windows.Automation;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseBookmarkRedirect(App app, string origin, CancellationToken token)
    {
        var p = app.Prefs;
        var before = (p.Layout, p.Sidebar, p.ShowBookmarksBar, p.BookmarksInSidebar,
            p.BookmarksNewTabOnly, p.HideSidebarUntilHover, p.SidebarBookmarksReuseTab);
        p.Layout = TabLayout.Sidebar;
        p.Sidebar = SidebarState.Full;
        p.ShowBookmarksBar = p.BookmarksInSidebar = p.SidebarBookmarksReuseTab = true;
        p.BookmarksNewTabOnly = p.HideSidebarUntilHover = false;
        var tab = new Tab { Url = origin + "/bookmark-start" };
        var space = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N"), Tabs = [tab], ActiveId = tab.Id };
        app.Library(space.Profile).AddBookmark("Redirect fixture", tab.Url);
        var window = app.OpenWindow(new WindowSession { Spaces = [space], SpaceId = space.Id }, show: false);
        try
        {
            PresentTwinWindow(window);
            await WaitFor(window.GetPage(tab), "/bookmark-end", token);
            Check(tab.BookmarkRedirectKey != null, "A successful redirect records the bookmark alias.");
            window.OpenTab();
            await Idle(window, token);
            var reason = await window.PutToSleep(tab, manual: true);
            Check(reason == null, $"The redirected page sleeps before the bookmark is used ({reason}).");
            await PickExisting();
            window.OpenTab();
            var json = System.Text.Json.JsonSerializer.Serialize(window.Capture());
            Check(!json.Contains("/bookmark-start"), "Restoring a redirect does not require saving its original URL.");
            var session = System.Text.Json.JsonSerializer.Deserialize<WindowSession>(json)!;
            session.WindowId = Guid.NewGuid();
            var restored = app.OpenWindow(session, show: false);
            window.CloseRequested();
            window = restored;
            PresentTwinWindow(window);
            await PickExisting();
            var page = window.GetPage(window.Active!);
            await WaitFor(page, "/bookmark-end", token);
            page.Navigate(new Uri(origin + "/bookmark-other"));
            await WaitFor(page, "/bookmark-other", token);
            Check(window.Active!.BookmarkRedirectKey == null, "Navigation away drops the alias.");

            async Task PickExisting()
            {
                await Idle(window, token);
                var count = window.CurrentTabs.Count();
                var button = VisualChildren(window).OfType<Button>().Single(item =>
                    item.IsVisible && AutomationProperties.GetName(item) == "Redirect fixture");
                PlainInput(() => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
                await Idle(window, token);
                Check(window.Active?.Id == tab.Id && window.CurrentTabs.Count() == count,
                    "The sidebar selects the redirected tab instead of creating a duplicate.");
            }
        }
        finally
        {
            window.CloseRequested();
            (p.Layout, p.Sidebar, p.ShowBookmarksBar, p.BookmarksInSidebar,
                p.BookmarksNewTabOnly, p.HideSidebarUntilHover, p.SidebarBookmarksReuseTab) = before;
        }
    }

    private static async Task ExerciseSideBookmarks(App app, CancellationToken token)
    {
        Check(app.IsTest, "Sidebar bookmark layout uses an isolated profile.");
        var prefs = app.Prefs;
        var saved = (prefs.Layout, prefs.Sidebar, prefs.SidebarWidth, prefs.ShowBookmarksBar, prefs.BookmarksInSidebar,
            prefs.BookmarksIconsOnly, prefs.BookmarksNewTabOnly, prefs.HideSidebarUntilHover, prefs.RoomyTabs, prefs.Narrowed,
            prefs.SettingsPage, prefs.InstantMotion, prefs.SidebarBookmarksReuseTab, prefs.NewTabRowOnTop, prefs.NewTabPosition);
        prefs.Layout = TabLayout.Sidebar;
        prefs.Sidebar = SidebarState.Full;
        prefs.SidebarWidth = 250;
        prefs.ShowBookmarksBar = prefs.BookmarksInSidebar = prefs.BookmarksIconsOnly = true;
        prefs.InstantMotion = true;
        prefs.BookmarksNewTabOnly = prefs.HideSidebarUntilHover = prefs.RoomyTabs = prefs.Narrowed = false;
        var profile = "Profile-" + Guid.NewGuid().ToString("N");
        var library = app.Library(profile);
        var tab = new Tab();
        var space = new Workspace { Profile = profile, ActiveId = tab.Id, Tabs = [tab] };
        var window = app.OpenWindow(new WindowSession { SpaceId = space.Id, Spaces = [space], Width = 900, Height = 670 });
        IEnumerable<T> Named<T>(string name) where T : FrameworkElement => VisualChildren(window).OfType<T>()
            .Where(item => item.IsVisible && AutomationProperties.GetName(item) == name);
        StackPanel Sidebar() => Named<StackPanel>("Sidebar bookmarks").Single();
        Border Divider() => VisualChildren(window).OfType<Border>().Single(item =>
            item.IsVisible && AutomationProperties.GetAutomationId(item) == "SidebarBookmarksDivider");
        Button[] Marks() => VisualChildren(Sidebar()).OfType<Button>().Where(button => button.IsVisible).ToArray();
        Button Mark(string name) => Marks().Single(button => AutomationProperties.GetName(button) == name);
        static void Click(Button button) => PlainInput(() => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
        Point At(FrameworkElement element) => element.TranslatePoint(default, Sidebar());
        async Task Layout(bool refresh = false)
        {
            if (refresh) window.RefreshPreferences();
            await Idle(window, token);
            window.UpdateLayout();
        }
        void CheckLines(string[][] expected, double row)
        {
            var marks = Marks();
            var groups = marks.GroupBy(mark => At(mark).Y).ToArray();
            Check(groups.Length == expected.Length, $"Expected {expected.Length} bookmark lines and found {groups.Length}.");
            for (var index = 0; index < groups.Length; index++)
                Check(Math.Abs(groups[index].Key - index * (row + 2)) <= .5 &&
                    groups[index].Select(AutomationProperties.GetName).SequenceEqual(expected[index]),
                    $"Bookmark line {index} uses the right spacing and preserves order: {string.Join(", ", groups[index].Select(AutomationProperties.GetName))}.");
            Check(marks.All(mark => Math.Abs(mark.ActualHeight - row) <= .5), "Every visible site and folder uses the selected row height.");
            var height = groups.Length * row + (groups.Length - 1) * 2;
            var divider = Divider();
            Check(Math.Abs(Sidebar().ActualHeight - height) <= .5 && Math.Abs(At(divider).Y - height - 6) <= .5 &&
                divider.ActualHeight == 1 && divider.Margin.Bottom == 6,
                "Sidebar height includes only the drawn rows and gaps, followed by a 13 DIP divider band.");
        }
        bool SideDisclosure(string path) => Sidebar().Children.OfType<Decorator>().Any(row => Equals(row.Tag, path));

        try
        {
            await Layout();
            Check(!Named<StackPanel>("Sidebar bookmarks").Any() && !VisualChildren(window).OfType<Border>().Any(item =>
                    AutomationProperties.GetAutomationId(item) == "SidebarBookmarksDivider"),
                "An empty bookmark library adds no rows or divider to the sidebar.");
            library.AddBookmark("Site 0", "https://site0.example/");
            await Layout(refresh: true);
            CheckLines([["Site 0"]], 28);
            for (var n = 1; n < 5; n++) library.AddBookmark($"Site {n}", $"https://site{n}.example/");
            library.AddBookmarkFolder("Work");
            library.AddBookmark("First child", "https://first.example/", "Work");
            library.AddBookmarkFolder("Inner", "Work");
            library.AddBookmark("Grandchild", "https://grandchild.example/", "Work / Inner");
            library.AddBookmark("Last child", "https://last.example/", "Work");
            for (var n = 5; n < 7; n++) library.AddBookmark($"Site {n}", $"https://site{n}.example/");
            library.ToggleBookmarkFolder("Work / Inner", sidebar: true);
            await Layout(refresh: true);
            Check(!Named<Grid>("Bookmarks bar").Any(), "Moving bookmarks to the sidebar removes the horizontal bar.");
            Check(!Marks().Any(mark => AutomationProperties.GetName(mark) == "Grandchild"), "An open subfolder stays hidden inside a folded parent.");
            foreach (var row in new[] { 28.0, 36.0 })
            {
                prefs.RoomyTabs = row == 36;
                await Layout(refresh: true);
                var panel = Sidebar();
                // Force the band's available width to the exact fit of four tiles and three gaps.
                panel.Width = 16 + 4 * row + 3 * 2;
                await Layout();
                CheckLines([["Site 0", "Site 1", "Site 2", "Site 3"], ["Site 4"], ["Work"], ["Site 5", "Site 6"]], row);
                Check(At(Mark("Site 0")).X == 16 && At(Mark("Site 1")).X - At(Mark("Site 0")).X == row + 2 &&
                    Mark("Site 0").ActualWidth == row && Mark("Work").ActualWidth > row,
                    "Site tiles share their horizontal gap and the named folder takes a whole row.");
                panel.Width--;
                await Layout();
                CheckLines([["Site 0", "Site 1", "Site 2"], ["Site 3", "Site 4"], ["Work"], ["Site 5", "Site 6"]], row);
                panel.Width = 16 + row - 1;
                await Layout();
                CheckLines([["Site 0"], ["Site 1"], ["Site 2"], ["Site 3"], ["Site 4"], ["Work"], ["Site 5"], ["Site 6"]], row);
            }

            prefs.RoomyTabs = prefs.BookmarksIconsOnly = prefs.InstantMotion = false;
            await Layout(refresh: true);
            if (Design.MotionAllowed)
            {
                Click(Mark("Work"));
                Check(SideDisclosure("Work"), "Opening an inline bookmark folder uses a clipped disclosure while its child rows arrive.");
                await WaitForBookmarks(() => !SideDisclosure("Work") && Named<Button>("First child").Any(), token);
                Click(Mark("Work"));
                Check(SideDisclosure("Work"), "Closing an inline bookmark folder clips its outgoing child rows.");
                await WaitForBookmarks(() => !SideDisclosure("Work") && !Named<Button>("First child").Any(), token);
            }
            prefs.InstantMotion = true;
            await Layout(refresh: true);
            Click(Mark("Work"));
            await Layout();
            CheckLines([["Site 0"], ["Site 1"], ["Site 2"], ["Site 3"], ["Site 4"], ["Work"],
                ["First child"], ["Inner"], ["Grandchild"], ["Last child"], ["Site 5"], ["Site 6"]], 28);
            Check(At(Mark("Work")).X == 0 && At(Mark("Inner")).X == 14 && At(Mark("Grandchild")).X == 28,
                "Normal sidebar rows indent each expanded folder level.");
            prefs.Sidebar = SidebarState.Icons;
            await Layout(refresh: true);
            CheckLines([["Site 0"], ["Site 1"], ["Site 2"], ["Site 3"], ["Site 4"], ["Work"], ["Site 5"], ["Site 6"]], Metrics.iconTile);
            Check(Mark("Work").ActualWidth == Metrics.iconTile, "An icons-only column keeps every bookmark and folder in one tile per row.");
            Click(Mark("Work"));
            await Layout();
            var folderMenu = PresentationSource.CurrentSources.OfType<PresentationSource>()
                .SelectMany(source => VisualChildren(source.RootVisual)).OfType<ContextMenu>()
                .Single(menu => menu.IsOpen && menu.PlacementTarget == Mark("Work"));
            Check(folderMenu.Items.OfType<MenuItem>().Any(item => AutomationProperties.GetName(item) == "First child"),
                "The narrow column opens folders as menus.");
            CheckIconFolder(Mark("Work"), collapsed: false);
            var menuClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            folderMenu.Closed += (_, _) => menuClosed.TrySetResult();
            folderMenu.IsOpen = false;
            await menuClosed.Task.WaitAsync(token);
            await Layout();
            CheckIconFolder(Mark("Work"), collapsed: true);
            Check(library.SideExpandedBookmarkFolders.Contains("Work"),
                "Opening the icon menu preserves the stored full-width folder state.");

            prefs.Sidebar = SidebarState.Full;
            window.ShowSettingsCategory("Appearance");
            await Layout();
            var settings = VisualChildren(window).OfType<WpfSettings>().Single();
            var search = Named<TextBox>("Find a setting").Single();
            search.Text = "bookmarks bar";
            await WaitForSettingsSearch(window, settings, search.Text, token);
            const string sidebarSetting = "Show the bookmarks bar in the sidebar";
            const string iconsSetting = "Show icons only on the bookmarks bar";
            var sidebarSwitch = Named<CheckBox>(sidebarSetting).Single();
            Check(sidebarSwitch.IsEnabled && sidebarSwitch.IsChecked == true && Named<CheckBox>(iconsSetting).Single().IsEnabled &&
                VisualChildren(settings).OfType<TextBlock>().Any(label => label.Text.Contains("folders opening inline", StringComparison.Ordinal)),
                "Settings search exposes both switches and describes inline folders.");
            prefs.ShowBookmarksBar = false;
            settings.Refresh();
            await Layout();
            Check(!Named<CheckBox>(sidebarSetting).Single().IsEnabled && !Named<CheckBox>(iconsSetting).Single().IsEnabled,
                "Hiding the bar disables both dependent switches in search.");
            prefs.Layout = TabLayout.AcrossTop;
            prefs.ShowBookmarksBar = true;
            settings.Refresh();
            await Layout();
            Check(!Named<CheckBox>(sidebarSetting).Single().IsEnabled && Named<CheckBox>(iconsSetting).Single().IsEnabled,
                "Moving the tabs across the top disables sidebar placement while keeping Icons Only available.");
            prefs.Layout = TabLayout.Sidebar;
            search.Clear();
            window.ShowSettingsCategory(WpfSettings.WhatsNewPage);
            await Layout();
            const string reuseSetting = "Bookmarks go to their open tab";
            var toggle = Named<CheckBox>(reuseSetting).Single();
            toggle.IsChecked = true;
            toggle.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
            Check(prefs.SidebarBookmarksReuseTab, "What's New sets the sidebar bookmark reuse preference.");
            var existing = window.OpenTab("https://site0.example/?utm_source=fixture", foreground: false);
            await Layout(refresh: true);
            Click(Mark("Site 0"));
            await Layout();
            Check(window.Active == existing, "A sidebar bookmark selects the existing tab despite tracking parameters.");
            Click(Mark("Site 0"));
            await Layout();
            Check(window.Active == existing, "Clicking again keeps the existing tab selected.");
            var beforeDisabledReuse = window.CurrentTabs.Count();
            prefs.SidebarBookmarksReuseTab = false;
            await Layout(refresh: true);
            Click(Mark("Site 0"));
            await Layout();
            Check(window.CurrentTabs.Count() == beforeDisabledReuse + 1 && window.Active != existing,
                "Turning off sidebar bookmark reuse opens a new tab even when the bookmark is already open.");
            prefs.SidebarBookmarksReuseTab = true;
            prefs.NewTabPosition = NewTabPlacement.End;
            prefs.NewTabRowOnTop = true;
            var newTab = window.OpenTab(foreground: false);
            await Layout(refresh: true);
            var addRow = Named<Button>("New tab (Ctrl+T)").Single();
            Check(window.CurrentTabs.Last() == newTab &&
                addRow.TranslatePoint(default, window).Y < window.VisibleTabButton(tab)!.TranslatePoint(default, window).Y,
                "The New tab row can sit above the tabs while a newly opened tab goes at the end.");
            window.ShowSettingsCategory(WpfSettings.WhatsNewPage);
            await Layout();
            prefs.ShowBookmarksBar = false;
            await Layout(refresh: true);
            Check(!Named<CheckBox>(reuseSetting).Any(), "What's New hides the shortcut when the sidebar bookmarks bar is off.");
        }
        finally
        {
            if (!window.IsClosed) window.CloseRequested();
            (prefs.Layout, prefs.Sidebar, prefs.SidebarWidth, prefs.ShowBookmarksBar, prefs.BookmarksInSidebar,
                prefs.BookmarksIconsOnly, prefs.BookmarksNewTabOnly, prefs.HideSidebarUntilHover, prefs.RoomyTabs, prefs.Narrowed,
                prefs.SettingsPage, prefs.InstantMotion, prefs.SidebarBookmarksReuseTab, prefs.NewTabRowOnTop, prefs.NewTabPosition) = saved;
            app.PreferencesChanged();
        }
    }
}
