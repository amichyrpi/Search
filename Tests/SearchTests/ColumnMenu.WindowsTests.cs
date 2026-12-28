using System.Windows.Automation;
using System.Windows.Interop;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseColumnReopen(App app, string origin, CancellationToken token)
    {
        var tabs = Enumerable.Range(1, 4).Select(n => new Tab { Url = origin + "/column-" + n }).ToArray();
        var space = new Workspace { Profile = "Column-" + Guid.NewGuid().ToString("N"),
            Tabs = tabs.ToList(), ActiveId = tabs[1].Id };
        var window = app.OpenWindow(new WindowSession { Spaces = [space], SpaceId = space.Id });
        try
        {
            await Idle(window, token);
            MenuItem Reopen(bool strip, string label)
            {
                var entries = window.MakeColumnMenu(strip, () => null).Items.OfType<MenuItem>().ToArray();
                Check(entries[0].Header is "New Tab" && Equals(entries[1].Header, label) && entries[1].IsEnabled &&
                    entries[1].InputGestureText == "Ctrl+Shift+T" &&
                    Equals(entries[^1].Header, strip ? "Tab Settings…" : "Sidebar Settings…"),
                    "Both menus name the pending reopen action and retain their Settings destination.");
                return entries[1];
            }
            Reopen(false, "Reopen Closed Tab").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Check(space.Tabs.SequenceEqual(tabs), "An empty reopen leaves all tabs alone.");
            window.ExecuteCommand("tabs.closeBelow");
            Check(space.Tabs.SequenceEqual(tabs.Take(2)), "The command closes both lower tabs.");
            Reopen(false, "Reopen 2 Closed Tabs");
            Reopen(true, "Reopen 2 Closed Tabs").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Check(space.Tabs.SequenceEqual(tabs), "One strip menu click restores the whole batch in order.");
        }
        finally { window.CloseRequested(); }
    }

    private static async Task ExerciseColumnMenu(App app, string origin, CancellationToken token)
    {
        Check(BrowserWindow.ColumnPasteTarget(" example.test/docs ")?.AbsoluteUri == "https://example.test/docs" &&
            BrowserWindow.ColumnPasteTarget(origin)?.AbsoluteUri.TrimEnd('/') == origin &&
            BrowserWindow.ColumnPasteTarget("https://example.test/file.")?.AbsoluteUri == "https://example.test/file.",
            "The empty-area menu pastes complete URLs and bare domains.");
        foreach (var value in new[] { "", "text with a dot.example", "localhost", ".example.test", "file:///C:/test", "javascript:alert(1)", "https://user:pass@example.test/" })
            Check(BrowserWindow.ColumnPasteTarget(value) == null, "The column menu does not offer a search or local-file paste.");

        await ExerciseColumnReopen(app, origin, token);
        var saved = (app.Prefs.UsesSpaces, app.Prefs.PinFolders, app.Prefs.Layout, app.Prefs.Sidebar, app.Prefs.SpacesSpread);
        app.Prefs.UsesSpaces = app.Prefs.PinFolders = app.Prefs.SpacesSpread = true;
        app.Prefs.Layout = TabLayout.Sidebar;
        app.Prefs.Sidebar = SidebarState.Full;
        var profile = "Profile-" + Guid.NewGuid().ToString("N");
        var first = new Workspace { Name = "Research", Profile = profile, SeparateSignIns = true };
        var next = new Workspace { Name = "Reference", Profile = profile };
        var pin = new Tab { Name = "Parked pin", Url = origin + "/parked-away", PinHome = origin + "/parked-home",
            Pinned = true, PinnedAsRow = true };
        var open = new Tab { Name = "Parked page", Url = origin + "/parked-page" };
        var parked = new Workspace { Name = "Parked research", Profile = profile, Tabs = [open, pin], ActiveId = open.Id };
        var window = app.OpenWindow(new WindowSession { Spaces = [first, next, parked], SpaceId = first.Id });
        T Find<T>(string name) where T : FrameworkElement => VisualChildren(window).OfType<T>().Single(item =>
            item.IsVisible && AutomationProperties.GetName(item) == name);
        try
        {
            await Idle(window, token);
            var spaces = window.MakeSpacesMenu();
            Design.ShowMenu(window, spaces);
            await Idle(window, token);
            var spaceItems = spaces.Items.OfType<MenuItem>().TakeWhile(item => item.Icon != null).ToArray();
            Check(spaceItems.Select(item => item.Header).SequenceEqual(app.OneWindowSpaces(window).Select(space => space.Name)) &&
                spaceItems.Single(item => item.IsChecked).Header is "Research" &&
                spaceItems.All(item => item.Icon is FrameworkElement { IsVisible: true, ActualWidth: > 0 }) &&
                spaces.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "New space…")).Icon == null,
                "The spaces menu draws each workspace icon, including the checked item, and leaves New space unmarked.");
            spaces.IsOpen = false;
            await Idle(window, token);
            var copied = origin + "/column-menu";
            var menu = window.MakeColumnMenu(strip: false, () => copied);
            var strip = window.MakeColumnMenu(strip: true, () => "words to search");
            string[] Labels(ContextMenu value) => value.Items.OfType<MenuItem>().Select(item => (string)item.Header).ToArray();
            Check(Labels(menu).Contains("New Folder") && Labels(menu).Contains("New Live Folder…") &&
                Labels(menu).Contains("Sidebar Settings…") && Labels(menu).Contains("Convert “Research” to Folder…"),
                "The empty sidebar offers folder, conversion and settings commands.");
            Check(Labels(strip).Contains("Tab Settings…") && !Labels(strip).Contains("New Folder") &&
                !Labels(strip).Contains("Paste and Go"), "The empty strip offers tab settings and omits column-only entries.");
            Check(menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Reopen Closed Tab")).InputGestureText == "Ctrl+Shift+T",
                "The reopen command shows the configured shortcut.");
            Check(VisualChildren(window).OfType<FrameworkElement>()
                .Any(element => element.ContextMenu is { } anchor &&
                    AutomationProperties.GetAutomationId(anchor) == "EmptySidebarMenu"),
                "The rendered sidebar retains a context menu entry point.");
            var paste = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Paste and Go"));
            var before = window.Active;
            copied = "words to search";
            paste.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Check(window.Active == before, "A stale clipboard offer leaves the current tab in place.");
            copied = origin + "/column-menu";
            paste.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            var tab = window.Active!;
            Check(tab.Url == origin + "/column-menu", "Paste and Go opens the address in a new foreground tab.");
            await WaitFor(window.GetPage(tab), "/column-menu", token);

            var library = app.Library(profile);
            var page = window.GetPage(tab);
            window.ShowSpacesSpread();
            await Idle(window, token);
            var parkedHeading = Find<Button>("Go to Parked research");
            Check(Labels(parkedHeading.ContextMenu).Contains("Convert “Parked research” to Folder…"),
                "The parked space's own spread menu offers conversion.");
            Check(await window.ConvertSpaceToFolder(parked) && !window.SpaceRows.Contains(parked) &&
                window.Active == tab && window.GetPage(tab) == page &&
                library.BookmarkTree().First().Children.Select(node => node.Site?.Url).SequenceEqual([pin.PinHome, open.Url]),
                "Converting a parked space saves pin homes before loose pages and preserves the foreground controller.");
            window.CloseSpacesSpread();
            var options = app.Runtime.CreateCoreWebView2ControllerOptions();
            options.ProfileName = first.SignInStore(profile);
            var controller = await app.Runtime.CreateCoreWebView2ControllerAsync(new WindowInteropHelper(window).Handle, options)
                .WaitAsync(token);
            controller.IsVisible = false;
            var deleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            controller.CoreWebView2.Profile.Deleted += (_, _) => deleted.TrySetResult();
            try
            {
                Check(await window.ConvertSpaceToFolder(first) && window.ActiveProfileSpace.Id == next.Id &&
                    window.SpaceRows.All(row => row.Id != first.Id), "Conversion keeps the folder before removing the old space.");
                await deleted.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            }
            finally
            {
                if (!deleted.Task.IsCompleted) controller.Close();
            }
            Check(await window.BrowserProfile() is { } remaining && remaining.ProfileName == profile,
                "The old separate store was erased while the profile’s shared store remains usable.");
            Check(library.BookmarkTree().First().Label == "Research" &&
                library.BookmarkTree().First().Children.Single().Site?.Url == tab.Url,
                "The converted bookmarks live at the front of the profile's bookmarks.");
            var file = Path.Combine(app.DataPath, "space-conversion.txt");
            await File.WriteAllTextAsync(file, "A local bookmark", token);
            var fileAddress = new Uri(file).AbsoluteUri;
            window.OpenTab(fileAddress);
            Check(await window.ConvertSpaceToFolder(next) && window.ActiveProfileSpace.Id == next.Id &&
                library.BookmarkTree().First().Label == "Reference", "Converting the last space keeps it open and saves the folder.");
            var folder = library.BookmarkTree().First();
            await ShowCard();
            var input = Find<TextBox>("New space name");
            Check(input.Text == folder.Label && VisualChildren(window).OfType<TextBlock>().Any(label =>
                label.IsVisible && label.Text == folder.Label), "The creation card starts with the folder name and identifies its source.");
            Find<Button>("Cancel new space").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(library.BookmarkTree().Any(node => node.Path == folder.Path) && window.SpaceRows.Count == 1,
                "Cancel leaves the folder and current space intact.");

            await ShowCard();
            Find<TextBox>("New space name").Text = "Recovered reference";
            Find<RadioButton>("Signed out").IsChecked = true;
            var iconPicker = Find<Button>("Choose space icon");
            iconPicker.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var choices = PresentationSource.CurrentSources.OfType<PresentationSource>()
                .SelectMany(source => VisualChildren(source.RootVisual)).OfType<ContextMenu>()
                .Single(menu => menu.IsOpen && menu.PlacementTarget == iconPicker);
            await Idle(window, token);
            var icons = choices.Items.OfType<MenuItem>().ToArray();
            Check(icons.Length == 24 && icons.Select(item => item.Header).Distinct().Count() == icons.Length &&
                icons.All(item => item.Icon is FrameworkElement { IsVisible: true, ActualWidth: > 0, ActualHeight: > 0 }) &&
                icons.Count(item => item.IsChecked) == 1, "Each space symbol is selectable and remains visible beside the check.");
            var silhouettes = new HashSet<string>();
            foreach (var item in icons)
            {
                var pixels = RasterSymbol((FrameworkElement)item.Icon, 2);
                var alpha = pixels.Where((_, index) => index % 4 == 3).ToArray();
                Check(alpha.Any(value => value > 0) && silhouettes.Add(Convert.ToHexString(alpha)),
                    $"The {item.Header} space symbol draws a distinct shape.");
            }
            choices.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Code"))
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            choices.IsOpen = false;
            Find<Button>("Create space from folder").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(window.ActiveProfileSpace is { Name: "Recovered reference", SeparateSignIns: true,
                    Icon: "chevron.left.forwardslash.chevron.right" } &&
                window.ActiveProfileSpace.Tabs.Any(t => t.PinnedAsRow && t.PinHome == fileAddress) &&
                !library.BookmarkTree().Any(node => node.Path == folder.Path),
                "Create applies the name, icon and sign-in choice, then replaces the source folder with pinned rows.");

            async Task ShowCard()
            {
                window.ShowBookmarkSpaceCard(library, folder);
                await Idle(window, token);
            }
        }
        finally
        {
            window.CloseRequested();
            (app.Prefs.UsesSpaces, app.Prefs.PinFolders, app.Prefs.Layout, app.Prefs.Sidebar, app.Prefs.SpacesSpread) = saved;
        }
    }
}
