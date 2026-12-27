using System.Windows.Automation;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseBookmarkOutline(App app, CancellationToken token)
    {
        Check(app.IsTest, "Bookmark outline coverage uses an isolated profile.");
        var prefs = app.Prefs;
        var saved = (prefs.Layout, prefs.Sidebar, prefs.ShowBookmarksBar, prefs.BookmarksNewTabOnly, prefs.BookmarksInSidebar,
            prefs.CompactTabStrip, prefs.LightsInFullScreen, prefs.HideBookmarksButton, prefs.HomePage, prefs.SiteIcons,
            prefs.BookmarksIconsOnly, prefs.RoomyTabs);
        prefs.Layout = TabLayout.AcrossTop;
        prefs.Sidebar = SidebarState.Full;
        prefs.ShowBookmarksBar = true;
        prefs.SiteIcons = true;
        prefs.BookmarksNewTabOnly = prefs.BookmarksInSidebar = prefs.CompactTabStrip = prefs.HideBookmarksButton = false;
        prefs.HomePage = "";
        var profile = "Profile-" + Guid.NewGuid().ToString("N");
        var library = app.Library(profile);
        library.AddBookmark("Alpha", "https://alpha.example/");
        library.AddBookmarkFolder("Reading");
        library.AddBookmark("Beta", "https://beta.example/", "Reading");
        library.AddBookmark("Gamma", "https://gamma.example/");
        library.AddBookmarkFolder("Empty");
        library.ToggleBookmarkFolder("Reading");
        library.ToggleBookmarkFolder("Empty");
        var before = library.ExportBookmarks();
        var tab = new Tab();
        var space = new Workspace { Profile = profile, ActiveId = tab.Id, Tabs = [tab] };
        var window = app.OpenWindow(new WindowSession { SpaceId = space.Id, Spaces = [space], Width = 900, Height = 640 }, show: false);
        window.ShowActivated = window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -30000;
        window.Show();

        IEnumerable<FrameworkElement> Elements() => VisualChildren(window).OfType<FrameworkElement>().Where(item => item.IsVisible);
        T Named<T>(string name) where T : FrameworkElement => Elements().OfType<T>()
            .Single(item => AutomationProperties.GetName(item) == name);
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        static void KeyPress(FrameworkElement element, Key key) => element.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,
            PresentationSource.FromVisual(element), Environment.TickCount, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
        async Task Layout()
        {
            await Idle(window, token);
            window.UpdateLayout();
        }
        void CheckBar(string variant)
        {
            var strip = Elements().SingleOrDefault(item => AutomationProperties.GetAutomationId(item) == "TopTabBand");
            Check(strip != null, $"The top tab strip is visible {variant} (loaded {window.IsLoaded}, visible {window.IsVisible}).");
            var bar = Named<Grid>("Bookmarks bar");
            Check(bar.TranslatePoint(default, window).Y >= strip!.TranslatePoint(default, window).Y + strip.ActualHeight - .5,
                $"The bookmarks bar sits below the tab strip {variant}.");
        }

        try
        {
            window.RefreshPreferences();
            await Layout();
            CheckBar("at standard height");
            var alpha = Named<Button>("Alpha");
            var alphaSize = alpha.RenderSize;
            var pixels = new DrawingImage(new GeometryDrawing(Brushes.CornflowerBlue, null, new RectangleGeometry(new Rect(0, 0, 8, 8))));
            app.TileIcons.Keep(profile + "-other", new Uri("https://alpha.example/"), pixels);
            Check(!VisualChildren(alpha).OfType<Image>().Any(), "An icon arriving in another profile leaves the letter in place.");
            app.TileIcons.Keep(profile, new Uri("https://alpha.example/"), pixels);
            await Layout();
            Check(ReferenceEquals(alpha, Named<Button>("Alpha")) && alpha.RenderSize == alphaSize &&
                VisualChildren(alpha).OfType<Image>().Single().Source == pixels,
                "A matching icon reaches the existing bookmark and keeps its size.");
            prefs.CompactTabStrip = true;
            window.RefreshPreferences();
            await Layout();
            CheckBar("with the shorter strip");
            foreach (var lights in new[] { false, true })
            {
                prefs.LightsInFullScreen = lights;
                window.ExecuteCommand("fullscreen");
                await Layout();
                CheckBar(lights ? "in full screen with window buttons" : "in full screen");
                window.ExecuteCommand("fullscreen");
                await Layout();
            }

            var door = Named<Button>("Bookmarks");
            Click(door);
            await Layout();
            ContextMenu Dropdown() => PresentationSource.CurrentSources.OfType<PresentationSource>()
                .SelectMany(source => VisualChildren(source.RootVisual)).OfType<ContextMenu>()
                .Single(menu => menu.IsOpen && menu.PlacementTarget == door);
            var dropdown = Dropdown();
            Check(dropdown.Items.OfType<MenuItem>().Select(AutomationProperties.GetName).Where(name => name.Length > 0)
                    .SequenceEqual(new[] { "Alpha", "Reading", "Gamma", "Empty" }) &&
                Elements().OfType<TextBox>().All(box => AutomationProperties.GetName(box) != "Search bookmarks") &&
                library.ExportBookmarks() == before, "A single click shows the ordered names without editing any saved fields.");
            var alphaItem = dropdown.Items.OfType<MenuItem>().Single(item => AutomationProperties.GetName(item) == "Alpha");
            var readingItem = dropdown.Items.OfType<MenuItem>().Single(item => AutomationProperties.GetName(item) == "Reading");
            readingItem.RaiseEvent(new RoutedEventArgs(MenuItem.SubmenuOpenedEvent));
            var betaItem = readingItem.Items.OfType<MenuItem>().Single(item => AutomationProperties.GetName(item) == "Beta");
            Check(alphaItem.Icon is Border { Width: 16, Child: Image image } && image.Source == pixels &&
                betaItem.Icon is Border { Width: 16, Child: Border }, "Dropdown and nested menu rows show site icons or letters at menu size.");
            door.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Right)
                { RoutedEvent = UIElement.PreviewMouseRightButtonUpEvent });
            await Layout();
            Check(!dropdown.IsOpen && Named<TextBox>("Search bookmarks").IsVisible,
                "A right click closes the dropdown and opens the bookmark manager.");
            Check(library.ExportBookmarks() == before && Named<Button>("Edit Beta").IsVisible &&
                Elements().OfType<TextBlock>().Any(label => label.Text == "Empty" && label.Parent is Border { AllowDrop: true }),
                "Showing the editable outline leaves bookmark and folder names alone and shows open empty folders.");
            var filter = Named<TextBox>("Search bookmarks");
            var hint = ((Grid)filter.Parent).Children.OfType<TextBlock>().Single();
            Check(hint.IsVisible && filter.CaretBrush == filter.Foreground &&
                hint.TranslatePoint(new Point(), filter).X > filter.GetRectFromCharacterIndex(0).X + SystemParameters.CaretWidth,
                "Bookmark search keeps its hint clear of the themed text caret.");
            foreach (var query in new[] { "gamma.example", "beta.example", "" })
            {
                filter.Text = query;
                await Layout();
                Check(Named<Button>(query == "beta.example" ? "Edit Beta" : "Edit Gamma").IsVisible &&
                    library.ExportBookmarks() == before &&
                    Elements().OfType<TextBox>().All(box => AutomationProperties.GetName(box) is not ("Bookmark name" or "Bookmark address")),
                    "Revealing rows through search preserves every saved name and address without starting an edit.");
            }
            Check(window.Active?.Url == Address.Bookmarks, "The manager is displayed in a Bookmarks tab.");
            window.ExecuteCommand("closeTab");
            await Layout();
            door = Named<Button>("Bookmarks");

            Click(door);
            dropdown = Dropdown();
            door.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                { RoutedEvent = Control.MouseDoubleClickEvent });
            await Layout();
            Check(!dropdown.IsOpen && Named<TextBox>("Search bookmarks").IsVisible,
                "The bookmark door's double-click action also opens the manager immediately.");

            Click(Named<Button>("Edit Beta"));
            await Layout();
            var name = Named<TextBox>("Bookmark name");
            var address = Named<TextBox>("Bookmark address");
            Check(name.Text == "Beta" && address.Text == "https://beta.example/" &&
                library.Bookmarks.Single(site => site.Folder == "Reading").Title == "Beta",
                "Inline editing starts with the saved name and address.");
            name.Text = "Discard this";
            address.Text = "https://discard.example/";
            KeyPress(address, Key.Escape);
            await Layout();
            Check(library.ExportBookmarks() == before && Elements().OfType<TextBox>().All(box =>
                AutomationProperties.GetName(box) != "Bookmark address"), "Escape closes the inline editor and discards both drafts.");

            Click(Named<Button>("Edit Beta"));
            await Layout();
            Named<TextBox>("Bookmark name").Text = "Changed";
            address = Named<TextBox>("Bookmark address");
            address.Text = "new.example/article";
            KeyPress(address, Key.Enter);
            await Layout();
            var savedSite = library.Bookmarks.Single(site => site.Folder == "Reading");
            Check(savedSite.Title == "Changed" && savedSite.Url == "https://new.example/article" &&
                Named<Button>("Changed").IsVisible && window.Active?.Url == Address.Bookmarks, "Return saves both fields in place without navigating.");

            Click(Named<Button>("Edit Changed"));
            await Layout();
            Named<TextBox>("Bookmark name").Text = "Changed again";
            address = Named<TextBox>("Bookmark address");
            address.Text = "file:///not-a-bookmark";
            KeyPress(address, Key.Enter);
            await Layout();
            Check(library.Bookmarks.Single(site => site.Folder == "Reading") is { Title: "Changed again", Url: "https://new.example/article" },
                "An invalid address leaves the previous address in place and keeps the valid name edit.");

            var reading = Elements().OfType<Button>().Single(button => button.DataContext is BookmarkNode { Label: "Reading" } &&
                AutomationProperties.GetName(button) == "Reading");
            KeyPress(reading, Key.F2);
            await Layout();
            var folder = Named<TextBox>("Folder name");
            folder.Text = "Reference";
            KeyPress(folder, Key.Enter);
            await Layout();
            Check(library.Bookmarks.Single(site => site.Title == "Changed again").Folder == "Reference" &&
                library.ExpandedBookmarkFolders.Contains("Reference"), "F2 renames the folder and preserves its children and expansion.");
            Click(Named<Button>("Edit Changed again"));
            await Layout();
            Named<TextBox>("Bookmark name").Text = "Published";
            window.ExecuteCommand("closeTab");
            await Layout();
            Check(library.Bookmarks.Single(site => site.Folder == "Reference").Title == "Published",
                "Closing the manager keeps the pending row edit.");

            prefs.Layout = TabLayout.Sidebar;
            prefs.BookmarksInSidebar = prefs.BookmarksIconsOnly = true;
            foreach (var roomy in new[] { false, true })
            {
                prefs.RoomyTabs = roomy;
                window.RefreshPreferences();
                await Layout();
                var side = Named<StackPanel>("Sidebar bookmarks");
                var tile = VisualChildren(side).OfType<Button>().Single(button => AutomationProperties.GetName(button) == "Alpha");
                var heading = VisualChildren(side).OfType<Button>().Single(button => AutomationProperties.GetName(button) == "Reference");
                var height = roomy ? 36 : 28;
                Check(tile.Parent is WrapPanel && tile.ActualWidth == height && tile.ActualHeight == height && heading.ActualHeight == height,
                    "Sidebar icon tiles and folder rows follow the regular and roomier tab heights.");
            }
        }
        finally
        {
            if (!window.IsClosed) window.CloseRequested();
            (prefs.Layout, prefs.Sidebar, prefs.ShowBookmarksBar, prefs.BookmarksNewTabOnly, prefs.BookmarksInSidebar,
                prefs.CompactTabStrip, prefs.LightsInFullScreen, prefs.HideBookmarksButton, prefs.HomePage, prefs.SiteIcons,
                prefs.BookmarksIconsOnly, prefs.RoomyTabs) = saved;
        }
    }
}
