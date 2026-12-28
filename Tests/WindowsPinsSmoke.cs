using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Windows.Automation;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseFeed(BrowserWindow window, string origin, CancellationToken token)
    {
        var folder = await window.AddFeed(new Uri(origin + "/feed-site")).WaitAsync(token)
            ?? throw new InvalidOperationException("The linked RSS feed was not loaded.");
        await Idle(window, token);
        var post = folder.Items!.Single();
        Check(folder.Name == "Local news" && folder.FeedUrl == origin + "/feed.xml" &&
            post.Link == origin + "/from-feed", "HTML discovery follows an anonymous request and resolves the post.");
        Invoke(window, "Local news");
        await Idle(window, token);
        Check(folder.Collapsed && !VisualChildren(window).OfType<Button>().Any(button =>
            AutomationProperties.GetName(button) == "Feed article"), "Collapsing a feed hides its posts.");
        folder.Name = "Renamed";
        await window.RefreshFeed(folder).WaitAsync(token);
        Check(!folder.FeedFailed && folder.Name == "Renamed" && folder.Items!.Single() == post,
            "Refreshing preserves the post's identity and the custom folder name.");
        folder.FeedUrl = origin + "/not-a-feed";
        window.Prefs.PinFolders = false;
        await window.RefreshFeed(folder).WaitAsync(token);
        Check(!folder.FeedFailed, "Disabling pin folders stops refresh.");
        window.Prefs.PinFolders = true;
        await window.RefreshFeed(folder).WaitAsync(token);
        await Idle(window, token);
        Check(folder.FeedFailed && folder.Items!.Single() == post, "An unsuccessful refresh keeps cached items.");
        Invoke(window, "Renamed");
        await Idle(window, token);
        Invoke(window, "Feed article");
        await Idle(window, token);
        Check(window.Active is { IsPin: false, GroupId: null } tab && tab.Url == post.Link,
            "A post opens in a loose foreground tab.");
        await WaitFor(window.GetPage(window.Active!), "/from-feed", token);
    }

    private static async Task ExercisePins(BrowserWindow window, App app, string origin, CancellationToken token)
    {
        var studio = window.SpaceRows.Single(row => row.Name == "Studio");
        var prefs = app.Prefs;
        prefs.Shortcuts["spaces.3"] = "Ctrl+Shift+F8";
        Check(!window.RunShortcut(Key.D3, ModifierKeys.Control), "A custom space binding frees its default.");
        Check(window.RunShortcut(Key.F8, ModifierKeys.Control | ModifierKeys.Shift) &&
            window.Active == window.SpaceRows[2].Active, "An individual space accepts an override.");
        prefs.SpacesOnControl = false;
        Check(window.RunShortcut(Key.D2, ModifierKeys.Control | ModifierKeys.Alt) && window.Active == studio.Active,
            "The Windows modifier swap is reversible.");
        Check(window.RunShortcut(Key.F8, ModifierKeys.Control | ModifierKeys.Shift) &&
            window.Active == window.SpaceRows[2].Active, "Custom space shortcuts survive a number swap.");
        window.ChangeSpace(studio);
        prefs.ListPins = true;
        prefs.PinSlash = true;
        window.OpenSettings();
        await Idle(window, token);
        var settings = VisualChildren(window).OfType<WpfSettings>().Single();
        var search = VisualChildren(settings).OfType<TextBox>().Single(box => AutomationProperties.GetName(box) == "Find a setting");
        foreach (var (words, label) in new[] {
            ("zen tiles", "Pinned square size"), ("essentials", "Pinned square size"),
            ("pin corners", "Pinned square corners"), ("boxy", "Pinned square corners"),
            ("zen essentials", "Listed pins as tiles"), ("bare tile", "Listed pins as tiles"),
            ("arc pinned row", "A slash on a pinned row away from its page"),
            ("ctrl 1 toggle", "Number shortcuts always stay on the tab"),
            ("glance thumbnail", "Preview pins on hover"), ("whatsapp", "Show counts on pins"),
            ("collapsed recent", "Peek into folded folders and groups")
        })
        {
            search.Text = words;
            await WaitForSettingsSearch(window, settings, search.Text, token);
            await Idle(window, token);
            Check(VisualChildren(settings).OfType<TextBlock>().Any(text => text.Text == label), "Settings search for " + words);
        }
        search.Clear();
        foreach (var layout in new[] { TabLayout.AcrossTop, TabLayout.Sidebar })
        {
            prefs.Layout = layout;
            window.RefreshPreferences();
            settings.SwitchTo("Appearance");
            await Idle(window, token);
            RadioButton[] Segments(string title)
            {
                var track = VisualChildren(settings).OfType<Border>().Single(border => AutomationProperties.GetName(border) == title);
                return VisualChildren(track).OfType<RadioButton>().ToArray();
            }
            if (layout == TabLayout.AcrossTop)
            {
                Check(!VisualChildren(settings).OfType<TextBlock>().Any(label =>
                    label.Text is "Pinned square size" or "Pinned square corners" or "Bigger pinned squares"),
                    "The Appearance page omits column pin choices with top tabs.");
                search.Text = "pinned square";
                await WaitForSettingsSearch(window, settings, search.Text, token);
                Check(VisualChildren(settings).OfType<TextBlock>().Any(label => label.Text == "Only with titles in the column"),
                    "Searching still explains why pin shapes and sizes are unavailable.");
            }
            var sizes = Segments("Pinned square size");
            var corners = Segments("Pinned square corners");
            Check(sizes.Select(AutomationProperties.GetName).SequenceEqual(["Compact", "Large"]) &&
                corners.Select(AutomationProperties.GetName).SequenceEqual(["Sharp", "Boxy", "Rounded", "Round"]) &&
                sizes.Concat(corners).All(option => option.IsEnabled == (layout == TabLayout.Sidebar)),
                "Pin sizes and corners show the release choices and apply only in the column.");
            if (layout == TabLayout.Sidebar)
            {
                var original = (prefs.PinSize, prefs.PinCorner);
                foreach (var size in Enum.GetValues<PinSize>())
                {
                    sizes[(int)size].IsChecked = true;
                    Check(prefs.PinSize == size, "Choosing a pin size updates the layout preference.");
                }
                foreach (var corner in Enum.GetValues<PinCorner>())
                {
                    corners[(int)corner].IsChecked = true;
                    Check(prefs.PinCorner == corner, "Choosing a pin shape updates the corner preference.");
                }
                sizes[(int)original.PinSize].IsChecked = true;
                corners[(int)original.PinCorner].IsChecked = true;
            }
            search.Clear();
            settings.SwitchTo("Spaces & Pins");
            await Idle(window, token);
            Check(VisualChildren(settings).OfType<CheckBox>().Single(toggle =>
                AutomationProperties.GetName(toggle) == "Listed pins as tiles").IsEnabled == (layout == TabLayout.Sidebar),
                "Listed tiles require pinned rows in the column.");
        }
        var pin = studio.Tabs.Single(tab => tab.Pinned);
        var untouched = window.PreviewCard(pin);
        Check(!VisualChildren(untouched).OfType<Image>().Any() && !window.HasLivePage(pin),
            "An unopened pin is previewed by name without creating a web view.");
        var before = window.Active;
        Check(window.RunShortcut(Key.D1, ModifierKeys.Control) && window.Active == pin, "Ctrl+1 selects the first pin.");
        await WaitFor(window.GetPage(pin), "/inbox", token);
        Check(window.RunShortcut(Key.D1, ModifierKeys.Control) && window.Active == before, "Repeating the pin number returns to Settings.");
        window.Select(pin);
        prefs.TabNumberStays = true;
        Check(window.RunShortcut(Key.D1, ModifierKeys.Control) && window.Active == pin, "Number stays overrides pin toggle.");
        var live = window.GetPage(pin);
        window.Navigate(origin + "/article");
        await WaitFor(live, "/article", token);
        await Idle(window, token);
        Check(VisualChildren(window).OfType<TextBlock>().Any(text => text.Text == " /"), "A row away from home shows a slash.");
        await live.Execute("window.searchPreserved = 73");
        window.ControlClickPin(pin);
        var home = window.Active!;
        Check(home != pin && home.Pinned && !pin.IsPin, "The page is now loose and the original pin has a fresh tab.");
        var page = window.GetPage(home);
        await WaitFor(page, "/inbox", token);
        Check(await live.Execute("window.searchPreserved") == "73", "The moved page retains its running WebView.");
        prefs.PinLinksOpenTabs = true;
        window.RefreshPreferences();
        await Idle(window, token);
        await page.Execute("""
            (() => {
              const anchor = document.createElement('a');
              anchor.href = '/from-pin';
              anchor.style.cssText = 'position:fixed;inset:0;z-index:9999;background:linear-gradient(to right,#203080,#80b0ff)';
              anchor.textContent = 'Open article';
              document.body.appendChild(anchor);
              requestAnimationFrame(() => requestAnimationFrame(() => {
                anchor.dataset.painted = 'yes';
              }));
            })()
            """);
        // The DOM can be ready before WebView2 has presented its first frame to WPF.
        Check(window.IsVisible && !window.IsTucked && window.WindowState != WindowState.Minimized,
            "The pinned page has a visible browser window for composition.");
        // The script may complete before the new anchor has reached the compositor.
        // Confirm the link is actually under the test pointer before sampling frames.
        const string ready = "document.elementFromPoint(25, 25)?.closest('a')?.dataset.painted === 'yes'";
        for (var n = 0; n < 100 && await page.Execute(ready).WaitAsync(token) != "true"; n++)
            await Task.Delay(50, token);
        Check(await page.Execute(ready).WaitAsync(token) == "true",
            "The pinned link completed two animation frames and accepts pointer input.");
        for (var n = 0; n < 100; n++)
        {
            page.RememberPreview();
            if (page.PreviewImage is { } preview && HasGradient(preview)) break;
            await Task.Delay(50, token);
        }
        Check(page.PreviewImage is { } rendered && HasGradient(rendered),
            $"The pinned page presented its gradient before switching tabs. Visible={page.View.IsVisible}, " +
            $"loading={page.Loading}, active={window.Active == home}, preview={page.PreviewImage?.PixelWidth}x{page.PreviewImage?.PixelHeight}.");
        // A WPF frame can supersede an in-flight browser fallback. Explicitly
        // request another preview before the first capture completes.
        var firstCapture = page.CaptureBrowserPreview();
        var originalFrame = page.PreviewImage;
        page.RememberPreview();
        var composed = page.PreviewImage;
        var nextCapture = page.CaptureBrowserPreview();
        if (originalFrame != composed)
            Check(firstCapture != nextCapture, "A new frame invalidates the pending browser preview request.");
        await Task.WhenAll(firstCapture, nextCapture).WaitAsync(TimeSpan.FromSeconds(5), token);
        Check(page.PreviewImage is { } native && native != composed && HasGradient(native),
            "WebView2 can supply the pin preview without a WPF composition frame.");
        foreach (var action in new[] { "mousePressed", "mouseReleased" })
            await page.Core!.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent",
                $$"""{"type":"{{action}}","x":25,"y":25,"button":"left","clickCount":1}""").WaitAsync(token);
        for (var n = 0; n < 80 && window.Active == home; n++) await Task.Delay(50, token);
        Check(window.Active != home && home.Url == origin + "/inbox" && window.Active?.Url == origin + "/from-pin",
            "A trusted left-click in a pin opens a loose tab without navigating the pin.");
        await WaitFor(window.GetPage(window.Active!), "/from-pin", token);
        await page.Execute("document.title = '(12) Test mailbox'").WaitAsync(token);
        for (var n = 0; n < 60 && home.Title != "(12) Test mailbox"; n++) await Task.Delay(50, token);
        await Idle(window, token);
        Check(VisualChildren(window).OfType<Border>().Any(mark => AutomationProperties.GetName(mark) == "12 unread"),
            "The unread badge follows a background page title.");
        var card = window.PreviewCard(home);
        var bitmap = (System.Windows.Media.Imaging.BitmapSource)VisualChildren(card).OfType<Image>().Single().Source;
        Check(HasGradient(bitmap), "The preview contains the rendered page gradient.");
        static bool HasGradient(System.Windows.Media.Imaging.BitmapSource image)
        {
            if (image.Format != PixelFormats.Pbgra32)
                image = new System.Windows.Media.Imaging.FormatConvertedBitmap(image, PixelFormats.Pbgra32, null, 0);
            var row = new byte[image.PixelWidth * 4];
            image.CopyPixels(new Int32Rect(0, image.PixelHeight / 2, image.PixelWidth, 1), row, row.Length, 0);
            return Enumerable.Range(0, image.PixelWidth).Where(i => row[i * 4 + 3] != 0)
                .Select(i => row[i * 4]).Distinct().Take(20).Count() == 20;
        }
        Check(VisualChildren(card).OfType<Image>().Any(image => image.Source != null) &&
            VisualChildren(card).OfType<TextBlock>().Any(label => label.Text.Contains("12 unread")),
            "A live preview contains a scaled WebView2 picture and unread count.");
        await ExerciseTabSpeaker(window, live, token);
        await ExercisePinSpeaker(window, page, token);
        Check(window.Active?.LinkOpener == home.Id &&
            await window.PutToSleep(home, manual: true).WaitAsync(token) == "the page on screen came from it" &&
            !page.Core!.IsSuspended, "A visible child keeps its pinned opener awake.");
        window.Select(pin);
        await Idle(window, token);
        var reason = await window.PutToSleep(home, manual: true).WaitAsync(token);
        Check(page.Core!.IsSuspended, $"The background fixture was suspended. Reason {reason}.");
        var asleep = window.PreviewCard(home);
        Check(page.Core.IsSuspended && VisualChildren(asleep).OfType<Image>().Any() &&
            VisualChildren(asleep).OfType<TextBlock>().Any(label => label.Text.Contains("Asleep")),
            "A sleeping tab reuses its picture without waking the page.");
        var folder = studio.Groups.Single(group => group.Id == home.GroupId);
        prefs.PinFolderPeek = true;
        folder.Collapsed = true;
        window.RefreshPreferences();
        await Idle(window, token);
        var peek = window.FolderCard(folder) ?? throw new InvalidOperationException("The folded folder should have a list.");
        peek.Measure(new Size(260, 400));
        peek.Arrange(new Rect(peek.DesiredSize));
        VisualChildren(peek).OfType<Button>().Single(button => AutomationProperties.GetName(button) == home.Label)
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Idle(window, token);
        Check(folder.Collapsed && window.Active == home && !page.Core.IsSuspended,
            "Selecting the previewed row wakes only the selected page and keeps its folder folded.");
        window.Select(home);
        Check(window.RunShortcut(Key.W, ModifierKeys.Control), "Close tab is available for an active pin.");
        await Idle(window, token);
        Check(studio.Tabs.Contains(home) && home.PutDown && page.IsDisposed, "Ctrl+W releases the page and retains the pin.");
        prefs.ListPins = false;
        prefs.PinCorner = PinCorner.Round;
        window.RefreshPreferences();
        await Idle(window, token);
        var square = VisualChildren(window).OfType<Button>().Single(button => button.Content is DockPanel &&
            AutomationProperties.GetName(button) == home.Label && button.Tag is CornerRadius radius && radius.TopLeft > 10);
        Check(Math.Abs(square.Height - 34) < .1, "The native square uses the measured height and rounded corner preference.");
        await ExercisePinRouting(app, token);
    }

    private static async Task ExerciseListedPinRows(App app, string origin, CancellationToken token)
    {
        var prefs = app.Prefs;
        var saved = (prefs.Layout, prefs.Sidebar, prefs.NarrowsToIcons, prefs.HideSidebarUntilHover, prefs.ListPins,
            prefs.ListedPinTiles, prefs.PinFolders, prefs.PinControlNewTab, prefs.PinFolderKeepsOpen, prefs.ClearKeepsFront);
        prefs.Layout = TabLayout.Sidebar;
        prefs.Sidebar = SidebarState.Full;
        prefs.NarrowsToIcons = prefs.HideSidebarUntilHover = prefs.ListPins = prefs.ListedPinTiles = false;
        prefs.PinControlNewTab = prefs.PinFolderKeepsOpen = prefs.ClearKeepsFront = false;
        prefs.PinFolders = true;

        var blank = new Tab();
        var space = new Workspace { Tabs = [blank], ActiveId = blank.Id };
        var window = app.OpenWindow(new WindowSession { SpaceId = space.Id, Spaces = [space] }, show: false);
        window.ShowActivated = window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -30000;
        window.Show();

        try
        {
            window.OpenSettings();
            await Idle(window, token);
            var settings = VisualChildren(window).OfType<WpfSettings>().Single();
            settings.SwitchTo("Spaces & Pins");
            await Idle(window, token);
            var toggle = VisualChildren(settings).OfType<CheckBox>().Single(box => AutomationProperties.GetName(box) == "Pinned rows");
            Check(toggle.IsEnabled && toggle.IsChecked == false, "Pinned rows is available and off in the sidebar settings.");
            toggle.IsChecked = true;
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Idle(window, token);
            Check(prefs.ListPins, "Toggling Pinned rows in Settings applies the preference to the window.");
            Check(window.RunShortcut(Key.W, ModifierKeys.Control), "Close Settings before inspecting the tab list.");
            await Idle(window, token);
            Check(Divider() == null, "An empty sidebar has no pinned rows divider.");

            var first = Fixture("First pin fixture", "/listed-first");
            var second = Fixture("Second pin fixture", "/listed-second");
            var loose = Fixture("Loose fixture", "/listed-loose");
            var kept = Fixture("Kept fixture", "/listed-kept");
            space.Tabs.AddRange([first, second, loose, kept]);
            window.Select(first);
            await Idle(window, token);
            Check(Divider() == null, "Loose pages alone have no pinned rows divider.");

            prefs.ListPins = false;
            await Refresh();
            Check(!HasMenu(loose, "Pin as Row") && HasMenu(loose, "Pin tab"), "With Pinned rows off, the context menu can still make a square pin.");
            prefs.ListPins = true;
            await Refresh();
            ClickMenu(Menu(loose, "Pin as Row"));
            await Idle(window, token);
            Check(loose.PinnedAsRow && IsRow(loose) && loose.PinHome == origin + "/listed-loose", "A single tab can be pinned as a row from its context menu.");
            ClickMenu(Menu(loose, "Show as Square"));
            await Idle(window, token);
            Check(loose.Pinned && !loose.PinnedAsRow && !IsRow(loose) && !HasMenu(loose, "Move to Folder"),
                "A square pin keeps its page and has no Move to Folder command.");
            ClickMenu(Menu(loose, "Show as Row"));
            await Idle(window, token);
            Check(loose.PinnedAsRow && IsRow(loose) && loose.PinHome == origin + "/listed-loose", "Showing a square as a row restores the row and retains its home.");
            ClickMenu(Menu(loose, "Unpin tab"));
            await Idle(window, token);

            await Pick(second, ModifierKeys.Shift);
            Check(window.Active == first && IsPicked(first) && IsPicked(second) && !IsPicked(loose),
                "Shift-click selects a range without changing the page on screen.");
            ClickMenu(Menu(second, "Pin 2 Tabs as Rows"));
            await Idle(window, token);
            Check(first.PinnedAsRow && second.PinnedAsRow && !loose.IsPin && IsRow(first) && IsRow(second) && !IsPicked(second),
                "The selection's context menu pins both pages as rows and clears the selection.");

            prefs.ListedPinTiles = true;
            await Refresh();
            Check(!IsRow(first) && !IsRow(second), "Listed pins are tiles while the space has no pin folders.");
            var outer = new TabGroup { PinFolder = true, Name = "Reading fixture" };
            var inner = new TabGroup { PinFolder = true, ParentId = outer.Id, Name = "Nested fixture" };
            var feed = new TabGroup { PinFolder = true, FeedUrl = origin + "/missing-feed", Name = "Live fixture" };
            var group = new TabGroup { Name = "Kept tab group" };
            space.Groups.AddRange([outer, inner, feed, group]);
            kept.GroupId = group.Id;
            await Refresh();
            Check(IsRow(first) && IsRow(second) && Heading(outer).IsVisible,
                "A pin folder switches the entire listed section to rows, including unfiled pins.");
            Check(Heading(group).TranslatePoint(new Point(), window).Y < Divider()!.TranslatePoint(new Point(), window).Y &&
                Divider()!.TranslatePoint(new Point(), window).Y < Row(loose).TranslatePoint(new Point(), window).Y,
                "The divider sits below kept groups and above loose pages.");

            ClickMenu(Submenu(Menu(first, "Move to Folder"), inner.Name));
            await Idle(window, token);
            Check(first.GroupId == inner.Id && second.GroupId == null && !Submenu(Menu(first, "Move to Folder"), inner.Name).IsEnabled,
                "A row's Move to Folder files just that row and disables its current destination.");
            prefs.PinFolders = false;
            await Refresh();
            Check(!IsRow(first) && !IsRow(second) && !HasMenu(first, "Move to Folder") && first.GroupId == inner.Id,
                "Disabling folders restores the listed tiles and retains the pin's folder assignment.");
            prefs.PinFolders = true;
            await Refresh();
            await NameFolder(Menu(first, "New Folder"), first, "Single pin folder");
            var singleFolder = space.Groups.Single(folder => folder.Name == "Single pin folder");
            Check(singleFolder.ParentId == inner.Id && first.GroupId == singleFolder.Id && second.GroupId == null,
                "New Folder creates a folder inside the row's current folder and files only that pin.");
            ClickMenu(Menu(first, "Show as Square"));
            await Idle(window, token);
            Check(first.GroupId == null && first.Pinned && !first.PinnedAsRow && first.PinHome == origin + "/listed-first",
                "Converting a filed row to a square removes it from the folder and preserves its pin home.");
            ClickMenu(Menu(first, "Show as Row"));
            await Idle(window, token);

            await Pick(second, ModifierKeys.Control);
            var folders = Menu(first, "Move to Folder");
            Check(folders.Items.OfType<MenuItem>().All(item => !Equals(item.Header, feed.Name)), "Live folders are excluded as move targets.");
            ClickMenu(Submenu(folders, inner.Name));
            await Idle(window, token);
            Check(first.GroupId == inner.Id && second.GroupId == inner.Id &&
                space.Tabs.IndexOf(first) < space.Tabs.IndexOf(second) && !IsPicked(second),
                "Moving a picked pair into a nested folder preserves its order and clears the selection.");

            await Pick(second, ModifierKeys.Control);
            ClickMenu(Submenu(Menu(first, "Move to Folder"), "Remove from Folder"));
            await Idle(window, token);
            Check(first.GroupId == null && second.GroupId == null && space.Groups.Contains(inner),
                "Removing picked pins from a folder retains the folder and both pins.");

            await Pick(second, ModifierKeys.Control);
            ClickMenu(Submenu(Menu(first, "Move to Folder"), inner.Name));
            await Idle(window, token);
            Click(Heading(outer));
            await Idle(window, token);
            Check(outer.Collapsed && IsRow(first) && !Buttons().Any(button => AutomationProperties.GetName(button) == second.Label),
                "Folding a parent keeps the active nested pin visible and hides the other pin.");
            Click(Heading(outer));
            await Idle(window, token);

            var page = window.GetPage(first);
            window.Navigate(origin + "/listed-away");
            await WaitFor(page, "/listed-away", token);
            window.Select(loose);
            await Idle(window, token);
            var reset = VisualChildren(Row(first)).OfType<FrameworkElement>().Single(item => Equals(item.ToolTip, "Back to pinned page"));
            PlainInput(() => reset.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                { RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent }));
            await WaitFor(page, "/listed-first", token);
            await Idle(window, token);
            Check(window.Active == first && !VisualChildren(Row(first)).OfType<FrameworkElement>()
                .Any(item => Equals(item.ToolTip, "Back to pinned page")), "The pin icon selects an inactive pin and resets its page in place.");

            prefs.Layout = TabLayout.AcrossTop;
            await Refresh();
            Check(Divider() == null && !IsRow(first) && first.PinnedAsRow, "Across-top layout draws the pin as an icon and preserves its listed choice.");
            Check(!HasMenu(loose, "Pin as Row") && !HasMenu(first, "Show as Square") && !HasMenu(first, "Move to Folder"),
                "The across-top menu hides row and folder commands.");
            prefs.Layout = TabLayout.Sidebar;
            prefs.Sidebar = SidebarState.Icons;
            await Refresh();
            Check(Divider() is { ActualHeight: > 0 }, "The icons-only sidebar has the kept and loose divider.");
            var compactClear = Buttons().Single(b => AutomationProperties.GetName(b) == "Clear loose tabs");
            Check(compactClear.ActualWidth == 26 && compactClear.ActualWidth <= Divider()!.ActualWidth &&
                compactClear.HorizontalAlignment == HorizontalAlignment.Center &&
                !VisualChildren(compactClear).OfType<TextBlock>().Any(label => label.Text == "Clear"),
                "Icons-only Clear fits the rail without clipping a label.");
            prefs.Sidebar = SidebarState.Full;
            await Refresh();
            var wideClear = Buttons().Single(b => AutomationProperties.GetName(b) == "Clear loose tabs");
            Check(VisualChildren(wideClear).OfType<TextBlock>().Any(label => label.Text == "Clear" &&
                label.FontSize >= 12 && label.ActualWidth >= label.DesiredSize.Width) &&
                wideClear.ActualHeight <= Divider()!.ActualHeight,
                "The full sidebar shows the complete Clear label inside the divider.");

            await Pick(second, ModifierKeys.Control | ModifierKeys.Shift);
            Check(IsPicked(first) && IsPicked(second), "Ctrl+Shift-click selects the two pins in their displayed folder order.");
            await NameFolder(Menu(first, "New Folder with 2 Pins"), first, "Paired pin folder");
            var pairedFolder = space.Groups.Single(folder => folder.Name == "Paired pin folder");
            Check(pairedFolder.ParentId == inner.Id && first.GroupId == pairedFolder.Id && second.GroupId == pairedFolder.Id &&
                space.Tabs.IndexOf(first) < space.Tabs.IndexOf(second) && !IsPicked(second),
                "The selection's New Folder command files both pins in order and clears the selection.");

            Invoke(window, "Clear loose tabs");
            await Idle(window, token);
            Check(!space.Tabs.Contains(loose) && space.Tabs.Contains(kept) && space.Tabs.Contains(first) && space.Tabs.Contains(second) &&
                Divider() != null && !Buttons().Any(button => AutomationProperties.GetName(button) == "Clear loose tabs"),
                "Clear retains pins and groups, and listed pins retain a divider after Clear.");
            await Pick(second, ModifierKeys.Control);
            ClickMenu(Menu(first, "Unpin 2 Tabs"));
            await Idle(window, token);
            Check(!first.IsPin && !second.IsPin && first.GroupId == null && second.GroupId == null && space.Groups.Contains(pairedFolder) &&
                space.Tabs.Contains(first) && space.Tabs.Contains(second) && window.GetPage(first) == page && !IsPicked(second),
                "Batch Unpin retains both tabs and their former folder, preserves the live page, and clears the selection.");
        }
        finally
        {
            window.CloseRequested();
            (prefs.Layout, prefs.Sidebar, prefs.NarrowsToIcons, prefs.HideSidebarUntilHover, prefs.ListPins,
                prefs.ListedPinTiles, prefs.PinFolders, prefs.PinControlNewTab, prefs.PinFolderKeepsOpen, prefs.ClearKeepsFront) = saved;
            app.PreferencesChanged();
        }
        await ExerciseSplitPinMenu(app, origin, token);

        Tab Fixture(string name, string path) => new() { Name = name, Url = origin + path };
        IEnumerable<Button> Buttons() => VisualChildren(window).OfType<Button>().Where(button => button.IsVisible);
        Button Row(Tab tab) => Buttons().Single(button => AutomationProperties.GetName(button) == tab.Label);
        Button Heading(TabGroup group) => Buttons().Single(button => AutomationProperties.GetAutomationId(button) == "SectionHeading-" + group.Id);
        FrameworkElement? Divider() => VisualChildren(window).OfType<FrameworkElement>().SingleOrDefault(item =>
            AutomationProperties.GetAutomationId(item) == "PinnedRowsDivider" && item.IsVisible);
        bool IsRow(Tab tab) => VisualChildren(Row(tab)).OfType<TextBlock>().Any(label => label.Text == tab.Label);
        bool IsPicked(Tab tab) => AutomationProperties.GetItemStatus(Row(tab)) == "Selected";
        ContextMenu TabMenu(Tab tab) => BrowserWindow.PrepareTabMenu(Row(tab))!;
        bool HasMenu(Tab tab, string title) => TabMenu(tab).Items.OfType<MenuItem>().Any(item => Equals(item.Header, title));
        MenuItem Menu(Tab tab, string title) => Submenu(TabMenu(tab), title);
        static MenuItem Submenu(ItemsControl menu, string title) => menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, title));
        static void Click(FrameworkElement element) => element.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, element));
        static void ClickMenu(MenuItem item) => item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, item));
        async Task NameFolder(MenuItem item, Tab first, string name)
        {
            ClickMenu(item);
            await Idle(window, token);
            var field = window.TabNameEditor ?? throw new InvalidOperationException("The pin menu did not start naming its new folder.");
            var folder = space.Groups.Single(group => group.Id == first.GroupId);
            Check(field.Text == "New Folder" && field.SelectionLength == field.Text.Length &&
                VisualChildren(Heading(folder)).Contains(field) && !window.OwnedWindows.OfType<Window>().Any(owned => owned.IsVisible),
                "The pin menu selects the default name within its new folder row.");
            field.Text = name;
            PlainInput(() => field.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,
                PresentationSource.FromVisual(window)!, Environment.TickCount, Key.Enter) { RoutedEvent = Keyboard.PreviewKeyDownEvent }));
            Check(window.TabNameEditor == null, "Enter closes the inline folder editor.");
            await Idle(window, token);
        }
        Task Refresh()
        {
            window.RefreshPreferences();
            return Idle(window, token);
        }
        Task Pick(Tab tab, ModifierKeys key)
        {
            WithPinSelectionModifiers(key, () => Click(Row(tab)));
            return Idle(window, token);
        }
    }

    private static void WithPinSelectionModifiers(ModifierKeys key, Action dispatch)
    {
        PlainInput(() =>
        {
            var state = new byte[256];
            if (!GetKeyboardState(state)) throw new System.ComponentModel.Win32Exception();
            var picking = (byte[])state.Clone();
            if (key.HasFlag(ModifierKeys.Shift))
                picking[0x10] = picking[KeyInterop.VirtualKeyFromKey(Key.LeftShift)] = 0x80;
            if (key.HasFlag(ModifierKeys.Control))
                picking[0x11] = picking[KeyInterop.VirtualKeyFromKey(Key.LeftCtrl)] = 0x80;
            if (key.HasFlag(ModifierKeys.Alt))
                picking[0x12] = picking[KeyInterop.VirtualKeyFromKey(Key.LeftAlt)] = 0x80;
            if (!SetKeyboardState(picking)) throw new System.ComponentModel.Win32Exception();
            try { dispatch(); }
            finally { if (!SetKeyboardState(state)) throw new System.ComponentModel.Win32Exception(); }
        });
    }

    private static async Task ExerciseSplitPinMenu(App app, string origin, CancellationToken token)
    {
        var prefs = app.Prefs;
        var saved = (prefs.Layout, prefs.Sidebar, prefs.NarrowsToIcons, prefs.HideSidebarUntilHover, prefs.ListPins);
        prefs.Layout = TabLayout.Sidebar;
        prefs.Sidebar = SidebarState.Full;
        prefs.NarrowsToIcons = prefs.HideSidebarUntilHover = false;
        prefs.ListPins = true;
        var website = new Tab { Name = "Split pin website", Url = origin + "/split-pin-website" };
        var space = new Workspace { Tabs = [website], ActiveId = website.Id };
        var window = app.OpenWindow(new WindowSession { SpaceId = space.Id, Spaces = [space], Width = 1200, Height = 760 }, show: false);
        window.ShowActivated = window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -30000;
        window.Show();
        try
        {
            var page = window.GetPage(website);
            await WaitFor(page, "/split-pin-website", token);
            window.OpenSettings();
            await Idle(window, token);
            var settings = window.Active!;
            Check(settings.Url == Address.Settings, "The split fixture opens Search's real Settings page.");
            window.Select(website);
            await Idle(window, token);
            ClickMenu(settings, "Open in Split View");
            await Idle(window, token);
            Check(space.Panes.SequenceEqual([website.Id, settings.Id]) && window.Active == settings,
                "The tab menu opens the native Settings page beside the website.");

            var view = VisualChildren(window).OfType<WpfSettings>().Single();
            var host = VisualChildren(window).OfType<Grid>().Single(grid => Equals(grid.Tag, settings.Id) && grid.ClipToBounds);
            Check(view.IsVisible && view.IsDescendantOf(host) && !page.View.IsDescendantOf(host),
                "Settings and WebView2 occupy separate panes, with the Settings pane clipped to its bounds.");
            Check(window.RunShortcut(Key.N, ModifierKeys.Control | ModifierKeys.Alt), "Ctrl+Alt+N dispatches the Split View shortcut from Settings.");
            await Idle(window, token);
            Check(space.Splits.Count == 0 && window.Active == settings, "The Split View shortcut separates the pair with focus in Settings.");
            await PairWithSettings();

            ClickMenu(settings, "Pin Split View");
            await Idle(window, token);
            var captured = window.Capture().Spaces.Single(row => row.Id == space.Id);
            Check(website.Pinned && settings.Pinned && settings.PinHome == Address.Settings &&
                captured.Panes.SequenceEqual(new[] { website.Id, settings.Id }) && window.GetPage(website) == page,
                "The sidebar pins both panes, captures the Settings home and pair, and retains the live WebView2.");

            ClickMenu(website, "Unpin tab");
            await Idle(window, token);
            Check(!website.IsPin && !settings.IsPin && space.Panes.Count == 2, "Unpinning the square preserves the two loose panes.");
            ClickMenu(website, "Add page to Split View");
            await Idle(window, token);
            var blank = window.Active!;
            Check(blank.Url == Address.Blank && space.Panes.Count == 3, "The sidebar adds a blank pane to the two open pages.");
            var remaining = space.Panes.Where(id => id != website.Id).ToArray();
            ClickMenu(website, "Pin as Row");
            await Idle(window, token);
            Check(website.PinnedAsRow && !settings.IsPin && !blank.IsPin && window.Active == blank &&
                space.Panes.SequenceEqual(remaining) && !space.SplitFocus.Contains(website.Id) &&
                !space.SplitWidths.ContainsKey(website.Id) && window.GetPage(website) == page,
                "Pin as Row takes the clicked web page out of the ineligible split and preserves its remaining panes and live page.");
        }
        finally
        {
            window.CloseRequested();
            (prefs.Layout, prefs.Sidebar, prefs.NarrowsToIcons, prefs.HideSidebarUntilHover, prefs.ListPins) = saved;
            app.PreferencesChanged();
        }

        Button Row(Tab tab) => VisualChildren(window).OfType<Button>().Single(button => button.IsVisible &&
            AutomationProperties.GetName(button) == tab.Label);
        void ClickMenu(Tab tab, string title)
        {
            var menu = BrowserWindow.PrepareTabMenu(Row(tab))!;
            var item = menu.Items.OfType<MenuItem>().Single(entry => Equals(entry.Header, title));
            Check(item.IsEnabled, $"The sidebar menu enables {title}.");
            item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, item));
        }
        async Task PairWithSettings()
        {
            WithPinSelectionModifiers(ModifierKeys.Control, () => Row(website).RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
            await Idle(window, token);
            ClickMenu(window.Active!, "Open 2 Tabs in Split View");
            await Idle(window, token);
            Check(window.Active?.Url == Address.Settings && space.Panes.SequenceEqual(new[] { website.Id, window.Active.Id }),
                "Two selected sidebar rows open in Split View with focus in Settings.");
        }
    }

    private static async Task ExercisePinRouting(App app, CancellationToken token)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var origin = $"http://127.0.0.1:{port}";
        var away = $"http://localhost:{port}/pin-away";
        var server = ServePinLinks(listener, away, ct);
        var prefs = app.Prefs;
        var previous = (prefs.PinsGoHome, prefs.PinsPeek, prefs.PinLinksOpenTabs);
        (prefs.PinsGoHome, prefs.PinsPeek, prefs.PinLinksOpenTabs) = (true, true, false);
        var home = origin + "/pin-home";
        var pin = new Tab { Pinned = true, Url = home, PinHome = home };
        var workspace = new Workspace { Tabs = [pin, new Tab()], ActiveId = pin.Id };
        var window = app.OpenWindow(new WindowSession { Spaces = [workspace] }, show: false);
        window.ShowActivated = false;
        window.Show();
        try
        {
            await ExercisePinDoubleRouting(app, origin, ct);
            var page = window.GetPage(pin);
            await WaitFor(page, home, ct);
            await Click("<a href='/pin-near'>Same site</a>");
            await WaitFor(page, "/pin-near", ct);
            Check(await page.Execute("document.referrer") == $"\"{home}\"" && window.FrontPeek == null,
                "A same-site click stays in the pin and keeps its native referrer.");

            await Click("<a href='/pin-hop'>Redirect chain</a>");
            await WaitUntil(() => window.FrontPeek != null, "The cross-site HTTP redirect opens a peek.");
            await WaitFor(window.FrontPeek!, away, ct);
            Check(page.Source?.AbsoluteUri == origin + "/pin-near" && window.Active == pin,
                "Two HTTP redirects leave the pin on the page where the link was clicked.");
            window.RunShortcut(Key.Escape, ModifierKeys.None);

            const string blank = "<a href='/pin-hop' target='_blank'>New window</a>";
            await Click(blank);
            await WaitUntil(() => window.FrontPeek != null, "A target-blank link in a pin opens a peek.");
            await WaitFor(window.FrontPeek!, away, ct);
            Check(window.Active == pin, "A target-blank redirect keeps the active pin.");
            window.RunShortcut(Key.Escape, ModifierKeys.None);

            const string popup = "<button onclick=\"window.pinChild = window.open('/pin-hop', '_blank')\">Scripted popup</button>";
            await Click(popup);
            await WaitUntil(() => window.FrontPeek != null, "A trusted scripted popup opens a peek.");
            await WaitFor(window.FrontPeek!, away, ct);
            Check(await page.Execute("Boolean(window.pinChild && !window.pinChild.closed)") == "true" &&
                await window.FrontPeek!.Execute("Boolean(window.opener)") == "true",
                "A scripted peek retains both the opener and the child window after redirecting.");
            window.RunShortcut(Key.Escape, ModifierKeys.None);

            prefs.PinLinksOpenTabs = true;
            window.RefreshPreferences();
            await Click(popup);
            await WaitUntil(() => window.Active != pin, "New tabs take priority over peeks for scripted popups.");
            var tab = window.Active!;
            var child = window.GetPage(tab);
            await WaitFor(child, away, ct);
            Check(window.FrontPeek == null && !tab.IsPin && tab.GroupId == null &&
                await child.Execute("Boolean(window.opener)") == "true",
                "The redirected scripted child is a loose tab and retains its opener.");

            window.Select(pin);
            await Click(blank);
            await WaitUntil(() => window.Active != pin, "New tabs take priority over peeks for target-blank links.");
            await WaitFor(window.GetPage(window.Active!), away, ct);
            Check(window.FrontPeek == null, "A target-blank link follows its redirect in the new tab.");

            window.Select(pin);
            await Click("<a href='/login'>Sign in</a>");
            await WaitFor(page, "/login", ct);
            Check(window.Active == pin && window.FrontPeek == null, "A sign-in link stays in the pin.");
            await Click("<a href='#details'>Fragment</a>");
            await WaitFor(page, "/login#details", ct);
            Check(window.Active == pin, "A fragment link stays in the pin.");
            await Click("<a href='/oauth/start'>Auth redirect</a>");
            await WaitUntil(() => window.Active != pin, "A link redirected from authentication to an article opens a tab.");
            await WaitFor(window.GetPage(window.Active!), "/pin-near", ct);
            Check(page.Source?.AbsolutePath == "/login" && window.FrontPeek == null,
                "The article redirect leaves the pin on the sign-in page.");

            window.Select(pin);
            window.Navigate(origin + "/pin-hop");
            await WaitFor(page, away, ct);
            Check(window.Active == pin && window.FrontPeek == null, "An address-bar redirect stays in the pin.");
            var restored = new Browser(window.Capture(), prefs);
            restored.Restore();
            Check(restored.Active?.Url == home, "Restoring an away pin with keep-site on starts at home.");
            Check(window.RunShortcut(Key.W, ModifierKeys.Control), "Ctrl+W handles an open pin.");
            await Idle(window, ct);
            Check(pin.PutDown && pin.Url == home,
                "Closing an away pin with keep-site on puts it down at home.");
            window.Select(pin);
            page = window.GetPage(pin);
            await WaitFor(page, home, ct);
            await page.Execute("location.assign('/pin-hop')").WaitAsync(ct);
            await WaitFor(page, away, ct);
            Check(window.Active == pin && window.FrontPeek == null, "A script-only redirect stays in the pin.");
            window.Navigate(home);
            await WaitFor(page, home, ct);

            (prefs.PinsGoHome, prefs.PinsPeek) = (false, false);
            window.RefreshPreferences();
            await Click("<a href='/pin-near'>Same-site article</a>");
            await WaitUntil(() => window.Active != pin, "New-tab links still work with keep-site off.");
            await WaitFor(window.GetPage(window.Active!), "/pin-near", ct);
            Check(page.Source?.AbsoluteUri == home, "A new loose tab leaves the pin on its original page.");
            window.Select(pin);
            prefs.PinLinksOpenTabs = false;
            window.RefreshPreferences();
            await Click("<a href='/pin-hop'>Redirect with both settings off</a>");
            await WaitFor(page, away, ct);
            Check(window.Active == pin && window.FrontPeek == null, "With both settings off, redirects stay in the pin.");
            restored = new Browser(window.Capture(), prefs);
            restored.Restore();
            Check(restored.Active?.Url == away, "Restoring a pin with keep-site off remembers the page it reached.");
            Check(window.RunShortcut(Key.W, ModifierKeys.Control), "Ctrl+W handles a pin with keep-site off.");
            await Idle(window, ct);
            Check(pin.PutDown && pin.Url == away,
                "Closing a pin with keep-site off remembers the page it reached.");
            window.Select(pin);
            await WaitFor(window.GetPage(pin), away, ct);

            async Task Click(string markup)
            {
                var html = System.Text.Json.JsonSerializer.Serialize(markup);
                await page.Execute($$"""
                    (() => {
                        document.getElementById('pin-routing')?.remove();
                        const fixture = document.createElement('div');
                        fixture.id = 'pin-routing';
                        fixture.style.cssText = 'position:fixed;inset:0;z-index:9999';
                        fixture.innerHTML = {{html}};
                        fixture.firstElementChild.style.cssText = 'display:block;width:100%;height:100%;background:white';
                        document.body.appendChild(fixture);
                    })()
                    """).WaitAsync(ct);
                await Idle(window, ct);
                foreach (var action in new[] { "mousePressed", "mouseReleased" })
                    await page.Core!.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent",
                        $$"""{"type":"{{action}}","x":25,"y":25,"button":"left","clickCount":1}""").WaitAsync(ct);
            }

            async Task WaitUntil(Func<bool> condition, string behavior)
            {
                for (var n = 0; n < 100 && !condition(); n++) await Task.Delay(50, ct);
                Check(condition(), behavior);
            }
        }
        finally
        {
            if (!window.IsClosed) window.CloseRequested();
            (prefs.PinsGoHome, prefs.PinsPeek, prefs.PinLinksOpenTabs) = previous;
            await timeout.CancelAsync();
            await server;
        }
    }

    private static async Task ExercisePinDoubleRouting(App app, string origin, CancellationToken token)
    {
        var previewOwner = new object();
        Check(BrowserWindow.IsPreviewSpeaker(previewOwner, "Mute tab", previewOwner) &&
            BrowserWindow.IsPreviewSpeaker(previewOwner, "Unmute tab", previewOwner),
            "The owning tab's speaker keeps its preview open while muting or unmuting.");
        Check(!BrowserWindow.IsPreviewSpeaker(new object(), "Mute tab", previewOwner) &&
            !BrowserWindow.IsPreviewSpeaker(previewOwner, "Close tab", previewOwner),
            "A foreign speaker or other button does not keep the preview open.");

        var prefs = app.Prefs;
        var old = (prefs.Layout, prefs.Sidebar, prefs.ListPins, prefs.NarrowsToIcons, prefs.HideSidebarUntilHover,
            prefs.PinPreviews, prefs.TabPreviews);
        prefs.Layout = TabLayout.Sidebar;
        prefs.Sidebar = SidebarState.Full;
        prefs.ListPins = prefs.NarrowsToIcons = prefs.HideSidebarUntilHover = prefs.TabPreviews = false;
        prefs.PinPreviews = true;
        var home = origin + "/pin-double-home";
        var away = origin + "/pin-double-away";
        var pin = new Tab { Pinned = true, Url = home, PinHome = home, Name = "Double click pin" };
        var active = new Tab { Url = Address.Blank, Name = "Current page" };
        var plain = new Tab { Url = origin + "/preview-plain" };
        var space = new Workspace { Tabs = [active, pin, plain], ActiveId = active.Id };
        var window = app.OpenWindow(new WindowSession { Spaces = [space], SpaceId = space.Id }, show: false);
        window.ShowActivated = window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -30000;
        window.Show();
        try
        {
            await Idle(window, token);
            Check(!window.IsActive, "The pin double-click route runs in an offscreen inactive window.");
            Check(!window.CanPreviewTab(plain) && !window.CanPreviewTab(active) && window.CanPreviewTab(pin),
                "Pin previews initially exclude a plain tab and the active pane.");
            prefs.TabPreviews = true;
            Check(window.CanPreviewTab(plain) && !window.CanPreviewTab(active),
                "All-tab previews include a plain tab but still exclude the active pane.");
            prefs.PinPreviews = false;
            Check(!window.CanPreviewTab(pin) && !window.CanPreviewTab(plain),
                "Turning off previews disables both pin and plain tab previews.");
            Check(window.ShowHoverCard(new Button(), new Border(), Dock.Right, interactive: false) == null,
                "A detached anchor cannot create a preview.");
            using (var foreignHost = new HwndSource(new HwndSourceParameters("Foreign preview anchor")
            {
                WindowStyle = unchecked((int)0x80000000),
                PositionX = -30000, PositionY = -30000, Width = 100, Height = 30
            }))
            {
                var foreignAnchor = new Button { Width = 100, Height = 30 };
                foreignHost.RootVisual = foreignAnchor;
                foreignAnchor.Measure(new Size(100, 30));
                foreignAnchor.Arrange(new Rect(0, 0, 100, 30));
                Check(PresentationSource.FromVisual(foreignAnchor) == foreignHost && foreignAnchor.ActualWidth > 0 &&
                    window.ShowHoverCard(foreignAnchor, new Border(), Dock.Right, interactive: false) == null,
                    "A laid-out anchor in a different HWND cannot start this window's preview.");
            }
            Button Tile() => VisualChildren(window).OfType<Button>().Single(button =>
                button.IsVisible && AutomationProperties.GetName(button) == pin.Label);
            window.Select(pin, focus: false);
            var page = window.GetPage(pin);
            await WaitFor(page, "/pin-double-home", token);
            page.Core!.Navigate(away);
            await WaitFor(page, "/pin-double-away", token);
            window.Select(active, focus: false);
            await Idle(window, token);
            Press(Tile(), 1);
            Check(window.Active == pin && pin.Url == away,
                "The first routed pin press selects the wandered pin without taking it home.");
            await Idle(window, token);
            Press(Tile(), 2);
            Check(window.Active == pin, "The routed double-click selects the pin.");
            await WaitFor(window.GetPage(pin), "/pin-double-home", token);
            Check(pin.Url == home,
                "The second routed pin press takes a wandered pin home.");
        }
        finally
        {
            window.CloseRequested();
            (prefs.Layout, prefs.Sidebar, prefs.ListPins, prefs.NarrowsToIcons, prefs.HideSidebarUntilHover,
                prefs.PinPreviews, prefs.TabPreviews) = old;
        }

        static void Press(FrameworkElement target, int clicks)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var mouse = Mouse.PrimaryDevice;
            var inputSource = typeof(MouseDevice).GetField("_inputSource", flags)!;
            var position = typeof(MouseDevice).GetField("_lastPosition", flags)!;
            var previousSource = inputSource.GetValue(mouse);
            var previousPosition = position.GetValue(mouse);
            var source = PresentationSource.FromVisual(target)!;
            var point = target.TranslatePoint(new Point(target.ActualWidth / 2, target.ActualHeight / 2),
                (UIElement)source.RootVisual);
            try
            {
                inputSource.SetValue(mouse, Activator.CreateInstance(inputSource.FieldType, flags | BindingFlags.Public,
                    binder: null, args: [source], culture: null));
                position.SetValue(mouse, source.CompositionTarget!.TransformToDevice.Transform(point));
                var args = new MouseButtonEventArgs(mouse, Environment.TickCount, MouseButton.Left)
                    { RoutedEvent = Mouse.PreviewMouseDownEvent };
                typeof(MouseButtonEventArgs).GetProperty(nameof(MouseButtonEventArgs.ClickCount))!
                    .GetSetMethod(true)!.Invoke(args, [clicks]);
                PlainInput(() => target.RaiseEvent(args));
            }
            finally
            {
                position.SetValue(mouse, previousPosition);
                inputSource.SetValue(mouse, previousSource);
            }
        }
    }

    private static async Task ServePinLinks(TcpListener listener, string away, CancellationToken token)
    {
        var clients = new List<Task>();
        try
        {
            while (!token.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
                clients.RemoveAll(task => task.IsCompletedSuccessfully);
                clients.Add(ServeLink(client));
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { await Task.WhenAll(clients).ConfigureAwait(false); }

        async Task ServeLink(TcpClient client)
        {
            using (client)
            try
            {
                using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                var request = await reader.ReadLineAsync(token).ConfigureAwait(false);
                if (request?.StartsWith("GET ", StringComparison.Ordinal) != true) return;
                while (await reader.ReadLineAsync(token).ConfigureAwait(false) is { Length: > 0 }) { }
                var redirect = request.Split(' ', 3)[1] switch
                {
                    "/pin-hop" => "/pin-hop-again",
                    "/pin-hop-again" => away,
                    "/oauth/start" => "/pin-near",
                    _ => null
                };
                const string html = "<!doctype html><title>Pin routing</title><body>Pin routing fixture";
                var response = redirect == null
                    ? $"HTTP/1.1 200 OK\r\nContent-Type: text/html\r\nContent-Length: {html.Length}\r\nConnection: close\r\n\r\n{html}"
                    : $"HTTP/1.1 302 Found\r\nLocation: {redirect}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(response), token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or OperationCanceledException) { }
        }
    }
}
