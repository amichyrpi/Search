using System.Windows.Automation;
using System.Windows.Media.Imaging;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExercisePinSleepAppearance(App app, string origin, CancellationToken token)
    {
        Check(app.IsTest && new Uri(origin).IsLoopback, "Pin sleep uses the private smoke profile and loopback pages.");
        var prefs = app.Prefs;
        var previous = (prefs.Layout, prefs.Sidebar, prefs.Narrowed, prefs.ListPins, prefs.ListedPinTiles,
            prefs.PinColours, prefs.DimSleepingTabs, prefs.DimWaitingPins, prefs.RingsKeptAwakeTabs,
            prefs.KeepsSitesAwake, prefs.AwakeSites, prefs.SiteNotifications, prefs.InstantMotion, prefs.SiteIcons,
            prefs.FoldToIcons, prefs.FoldStaysPut, prefs.HideSidebarUntilHover, prefs.OpenedIconPills, prefs.FloatingColumn, prefs.ArcSidebar, prefs.PinFolders);
        prefs.Layout = TabLayout.Sidebar;
        prefs.Sidebar = SidebarState.Full;
        prefs.Narrowed = prefs.ListedPinTiles = prefs.PinColours = prefs.DimSleepingTabs = prefs.DimWaitingPins = false;
        prefs.ListPins = prefs.RingsKeptAwakeTabs = prefs.KeepsSitesAwake = prefs.InstantMotion = true;
        prefs.SiteNotifications = prefs.SiteIcons = prefs.ArcSidebar = false;
        prefs.AwakeSites = [];

        var front = new Tab { Name = "Sleep fixture front", Url = origin + "/pin-sleep-front" };
        var square = new Tab { Name = "Square sleep fixture", Url = origin + "/pin-sleep-square", Pinned = true, PinLetter = "S" };
        var row = new Tab { Name = "Row sleep fixture", Url = origin + "/pin-sleep-row", Pinned = true, PinnedAsRow = true };
        var shared = new SpacesExport.Pin("Shared sleep fixture", origin + "/pin-sleep-shared");
        var space = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N"), Tabs = [square, front, row], ActiveId = front.Id };
        app.Library(space.Profile).SharedPins.Add(shared);
        prefs.KeepAwake(square, true);
        var window = app.OpenWindow(new WindowSession { Spaces = [space], SpaceId = space.Id });
        try
        {
            Button Tile(string label) => VisualChildren(window).OfType<Button>().First(button => button.IsVisible &&
                AutomationProperties.GetName(button) == label);
            Border Letter(string label) => VisualChildren(Tile(label)).OfType<Border>().First(border =>
                border.Child is TextBlock && border.Width is >= 12 and <= 22 && border.Width == border.Height);
            Border? RowRing() => VisualChildren(Tile(row.Label)).OfType<Border>().SingleOrDefault(border =>
                AutomationProperties.GetAutomationId(border) == "KeptAwakeMark");
            bool SquareRing(string label) => Tile(label).BorderBrush is SolidColorBrush { Color.A: > 0 } brush &&
                brush.Opacity == (SystemParameters.HighContrast ? 1 : .2);
            async Task Refresh()
            {
                window.RefreshPreferences();
                await Idle(window, token);
            }

            await WaitFor(window.GetPage(front), "/pin-sleep-front", token);
            await Idle(window, token);
            Check(Letter(square.Label).Opacity == 1 && Letter(row.Label).Opacity == 1 && Letter(shared.Title).Opacity == 1,
                "Restored pins are full-strength by default.");
            Check(!window.HasLivePage(square) && !window.HasLivePage(row) && !SquareRing(square.Label) && RowRing() == null,
                "The site exemption cannot ring either layout while its pins are waiting for a page.");

            prefs.DimWaitingPins = true;
            await Refresh();
            Check(Letter(square.Label).Opacity == .45 && Letter(shared.Title).Opacity == .45 && Letter(row.Label).Opacity == 1,
                "Waiting squares, including shared pins, dim independently of the sleeping-row preference.");
            prefs.DimSleepingTabs = true;
            await Refresh();
            Check(Letter(row.Label).Opacity == .45 && VisualChildren(Tile(row.Label)).OfType<TextBlock>()
                .Any(title => title.Text == row.Label && title.Opacity == .45), "A waiting row dims its icon and title together.");
            prefs.PinColours = true;
            await Refresh();
            Check(Letter(square.Label).Opacity == 1 && Letter(shared.Title).Opacity == 1 && Letter(row.Label).Opacity == .45,
                "Pinned squares in colour stays full-strength without brightening pinned rows.");
            prefs.ListedPinTiles = true;
            await Refresh();
            Check(Letter(row.Label).Opacity == 1, "A listed pin uses the square colour preference when shown as a tile.");
            prefs.ListedPinTiles = prefs.PinColours = false;

            window.Select(square);
            var squarePage = window.GetPage(square);
            await WaitFor(squarePage, "/pin-sleep-square", token);
            await Idle(window, token);
            Check(!SquareRing(square.Label), "The active square has its regular live treatment.");
            window.Select(row);
            var rowPage = window.GetPage(row);
            await WaitFor(rowPage, "/pin-sleep-row", token);
            await Idle(window, token);
            var tile = Tile(square.Label);
            var edge = (Border)tile.Template.FindName("Edge", tile);
            Check(Letter(square.Label).Opacity == 1 && SquareRing(square.Label) &&
                Math.Abs(edge.BorderThickness.Left - Math.Min(tile.ActualWidth, tile.ActualHeight) * 1.25 / 34) < .001 &&
                edge.CornerRadius.Equals(tile.Tag) && !edge.IsHitTestVisible && RowRing() == null,
                "A loaded background square has a quiet grey ring that follows its own radius and scale.");

            prefs.ArcSidebar = true;
            await Refresh();
            var arc = Tile(square.Label);
            var arcEdge = (Border)arc.Template.FindName("Edge", arc);
            Check(SquareRing(square.Label) &&
                Math.Abs(arcEdge.BorderThickness.Left - Math.Min(arc.ActualWidth, arc.ActualHeight) * 1.25 / 34) < .001,
                "The Arc hairline cannot overwrite either the kept-awake brush or the ring thickness.");
            prefs.ArcSidebar = false;
            await Refresh();
            await rowPage.Execute("window.pinnedSleepState = 'same document'; sessionStorage.setItem('pinnedSleepState', 'same session');");
            window.Select(front);
            await Idle(window, token);
            var letterRing = RowRing();
            Check(letterRing != null && letterRing.BorderBrush.Opacity == (SystemParameters.HighContrast ? 1 : .2) &&
                letterRing.BorderThickness.Left == 1.25 && letterRing.Width == Letter(row.Label).Width + 4 &&
                Canvas.GetLeft(letterRing) == -2 && Canvas.GetTop(letterRing) == -2 && !letterRing.IsHitTestVisible,
                "A background row rings its letter two points out without taking up space or intercepting clicks.");
            var core = rowPage.Core!;
            Check(await window.PutToSleep(row, manual: true) == "kept awake for this site" && !core.IsSuspended,
                "The ring corresponds to the host exemption in the real suspension path.");

            prefs.RingsKeptAwakeTabs = false;
            await Refresh();
            Check(!SquareRing(square.Label) && RowRing() == null && !core.IsSuspended,
                "Turning off rings leaves the host exempt and the page running.");
            prefs.RingsKeptAwakeTabs = true;
            prefs.KeepAwake(row, false);
            var reason = await window.PutToSleep(row, manual: true);
            Check(reason == null && core.IsSuspended && !row.Waiting, "The loaded pin really suspended. " + reason);
            prefs.KeepAwake(row, true);
            prefs.DimWaitingPins = false;
            await Refresh();
            Check(core.IsSuspended && Letter(row.Label).Opacity == .45 && RowRing() == null,
                "A suspended pin stays dim and unringed even after its site is exempted again.");

            window.Select(row);
            await Idle(window, token);
            Check(!core.IsSuspended && ReferenceEquals(window.GetPage(row).Core, core) &&
                await rowPage.Execute("window.pinnedSleepState === 'same document' && sessionStorage.getItem('pinnedSleepState') === 'same session'") == "true" &&
                Letter(row.Label).Opacity == 1 && RowRing() == null,
                "Selecting the suspended pin restores its document and session without a ring on the active row.");

            prefs.SiteIcons = true;
            await Refresh();
            await rowPage.Execute("""
                (() => {
                    const canvas = document.createElement('canvas');
                    canvas.width = canvas.height = 32;
                    const paint = canvas.getContext('2d');
                    paint.fillStyle = '#d63648';
                    paint.fillRect(0, 0, 16, 32);
                    paint.fillStyle = '#315bd9';
                    paint.fillRect(16, 0, 16, 32);
                    const link = document.createElement('link');
                    link.rel = 'icon';
                    link.href = canvas.toDataURL();
                    document.head.append(link);
                })()
                """);
            await Poll(() => rowPage.Favicon, token, "The loopback page supplied a decoded favicon.");
            window.Select(front);
            await Idle(window, token);
            if (!SystemParameters.HighContrast)
                await Poll(() => RowRing()?.BorderBrush is ImageBrush { Opacity: .55 } brush ? brush : null, token,
                    "A background row uses the favicon's colour field at 55 percent opacity.");

            if (!SystemParameters.HighContrast)
            {
                // A coloured favicon must paint the perimeter only, even after a live switch.
                square.PinLetter = null;
                foreach (var page in new[] { squarePage, window.GetPage(front) })
                {
                    await page.Execute("""
                        (() => {
                            const link = document.createElement('link');
                            link.rel = 'icon';
                            const canvas = document.createElement('canvas'), ctx = canvas.getContext('2d');
                            canvas.width = canvas.height = 32;
                            ctx.fillStyle = '#ff0000';
                            ctx.fillRect(0,0,32,32);
                            link.href = canvas.toDataURL();
                            document.head.append(link);
                        })()
                        """);
                    await Poll(() => page.Favicon, token, "A loaded page has its own red icon.");
                }
                window.Select(row);
                await Idle(window, token);
                async Task CheckRings(bool enabled)
                {
                    prefs.RingsKeptAwakeTabs = enabled;
                    await Refresh();
                    if (enabled)
                        await Poll(() => Tile(square.Label).BorderBrush as ImageBrush, token, "A coloured square ring is ready.");
                    var button = Tile(square.Label);
                    var rim = (Border)button.Template.FindName("Edge", button);
                    var width = (int)Math.Round(rim.ActualWidth * 2);
                    var height = (int)Math.Round(rim.ActualHeight * 2);
                    var bitmap = new RenderTargetBitmap(width, height, 192, 192, PixelFormats.Pbgra32);
                    bitmap.Render(rim);
                    var pixels = new uint[width * height];
                    bitmap.CopyPixels(pixels, width * 4, 0);
                    Check(pixels[height / 2 * width + width / 2] == 0 &&
                        (pixels.Count(p => ((p >> 16) & 255) > 60 + (p & 255)) > 100) == enabled,
                        "A coloured square draws a red perimeter only when enabled and leaves the middle clear.");
                    Border? Ring(Tab item) => VisualChildren(Tile(item.Label)).OfType<Border>().SingleOrDefault(b =>
                        AutomationProperties.GetAutomationId(b) == "KeptAwakeMark");
                    if (enabled) await Poll(() => Ring(front)?.BorderBrush as ImageBrush, token, "Loose rows use the favicon brush.");
                    Check((Ring(front) != null) == enabled && Ring(row) == null, "Only the background loose row wears its ring.");
                }
                await CheckRings(true);
                await CheckRings(false);
                await CheckRings(true);
                square.PinLetter = "S";
                window.Select(front);
                await Idle(window, token);
            }

            var putDown = BrowserWindow.PrepareTabMenu(Tile(square.Label))!.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Close tab"));
            putDown.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await Idle(window, token);
            Check(square.PutDown && !window.HasLivePage(square) && Letter(square.Label).Opacity == .45 && !SquareRing(square.Label),
                "Putting down a pin dims its mark without treating it as a pin that has never been opened.");

            prefs.SiteIcons = false;
            var sharedTab = window.OpenSharedPin(shared);
            await WaitFor(window.GetPage(sharedTab), "/pin-sleep-shared", token);
            window.Select(front);
            await Idle(window, token);
            Check(Letter(shared.Title).Opacity == 1 && SquareRing(shared.Title),
                "A shared pin also rings once its kept-awake page is open behind another tab.");

            prefs.Sidebar = SidebarState.Icons;
            prefs.FoldToIcons = true;
            prefs.FoldStaysPut = prefs.HideSidebarUntilHover = prefs.OpenedIconPills = prefs.FloatingColumn = false;
            await Refresh();
            window.ShowEdgeColumn(true);
            await Idle(window, token);
            Check(window.IsFloatingColumn && VisualChildren(Tile(shared.Title)).OfType<Border>().Any(border =>
                border.ActualWidth == Metrics.iconTile && border.BorderBrush == Tile(shared.Title).BorderBrush &&
                border.BorderThickness.Left == Metrics.iconTile * 1.25 / 34), "An opened icon square keeps its ring on the icon tile.");
            prefs.OpenedIconPills = true;
            await Refresh();
            window.ShowEdgeColumn(true);
            await Idle(window, token);
            Check(window.IsFloatingColumn && !SquareRing(shared.Title), "An opened icon pill omits the ring around its square.");
            prefs.Layout = TabLayout.AcrossTop;
            await Refresh();
            Check(!SquareRing(shared.Title), "The across-top strip omits the sidebar's kept-awake ring.");

            prefs.KeepAwake(sharedTab, false);
            var sharedPage = window.GetPage(sharedTab);
            var sleepShared = BrowserWindow.PrepareTabMenu(Tile(shared.Title))!.Items.OfType<MenuItem>()
                .Single(item => Equals(item.Header, "Put Tab to Sleep"));
            Check(sleepShared.IsEnabled, "An open shared pin exposes the same sleep command as a regular pin.");
            sleepShared.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await Poll(() => sharedPage.Core?.IsSuspended == true ? sharedPage : null, token,
                "The first shared pin's menu did not suspend its live page.");

            app.Library(space.Profile).SharedPins.Remove(shared);
            prefs.Layout = TabLayout.Sidebar;
            prefs.Sidebar = SidebarState.Full;
            prefs.SiteIcons = false;
            square.PinLetter = "S";
            await Refresh();
            prefs.KeepAwake(square, false);
            // Folder rows must show a successful sleep even with both optional
            // dimming preferences off. Use the actual menu and WebView2 controller.
            prefs.PinFolders = true;
            prefs.DimSleepingTabs = prefs.DimWaitingPins = false;
            var folder = new TabGroup { PinFolder = true, Name = "Music" };
            space.Groups.Add(folder);
            row.GroupId = folder.Id;
            await Refresh();
            // Spotify has both responsive blank frames and a hidden,
            // script-disabled sandbox. Exercise this offline on every run.
            window.Select(row);
            await Idle(window, token);
            await rowPage.Execute("""
                window.blankReady = 0;
                for (const sandbox of [false, false, true]) {
                  const frame = document.createElement('iframe');
                  if (sandbox) frame.sandbox = 'allow-same-origin';
                  frame.hidden = true;
                  frame.onload = () => window.blankReady++;
                  document.body.append(frame);
                }
                """);
            await WaitForDocumentCheck(rowPage, "window.blankReady === 3", "The folder pin has mixed blank frames.", token);
            await Idle(window, token);
            Check(await rowPage.CheckSleep() == null, "Automatic sleep still requires answers from all frames.");
            async Task SleepFolderPin()
            {
                string? failure = null;
                void Status(string text) { if (text.StartsWith("Stays awake", StringComparison.Ordinal)) failure = text; }
                window.StatusAnnounced += Status;
                try
                {
                    var sleep = BrowserWindow.PrepareTabMenu(Tile(row.Label))!.Items.OfType<MenuItem>()
                        .Single(item => Equals(item.Header, "Put Tab to Sleep"));
                    sleep.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    await Poll(() => core.IsSuspended || failure != null ? rowPage : null, token,
                        "A folder pin suspends from its menu.");
                    Check(core.IsSuspended, "Folder pin failed to suspend. " + failure);
                    await Idle(window, token);
                }
                finally { window.StatusAnnounced -= Status; }
            }
            void CheckSleepingRow()
            {
                var button = Tile(row.Label);
                Check(window.Active != row && row.Suspended && row.GroupId == folder.Id &&
                    AutomationProperties.GetItemStatus(button) == "Sleeping" && Letter(row.Label).Opacity == .45 &&
                    VisualChildren(button).OfType<TextBlock>().Any(title => title.Text == row.Label && title.Opacity == .45),
                    "A sleeping folder pin stays in its folder and dims its icon and title.");
            }
            foreach (var foreground in new[] { true, false })
            {
                if (!foreground)
                {
                    window.Select(front);
                    await Idle(window, token);
                }
                await SleepFolderPin();
                CheckSleepingRow();
                await Refresh();
                CheckSleepingRow();
                window.Select(row);
                await Idle(window, token);
                Check(!core.IsSuspended && Letter(row.Label).Opacity == 1 && row.GroupId == folder.Id &&
                    await rowPage.Execute("window.pinnedSleepState") == "\"same document\"",
                    "Selecting a sleeping folder pin restores its original document and full-strength row.");
            }
            row.GroupId = null;
            space.Groups.Remove(folder);
            window.Select(square);
            var first = window.GetPage(square);
            await WaitFor(first, "/pin-sleep-square", token);
            await Idle(window, token);
            await first.Execute("""
                const thumbnail = document.createElement('video');
                thumbnail.muted = true;
                thumbnail.srcObject = document.createElement('canvas').captureStream();
                document.body.append(thumbnail);
                thumbnail.play();
                """);
            Check(await first.CheckSleep() is { Busy: "playing media" },
                "The first pin has a silent autoplay preview that still blocks automatic sleep.");
            async Task SleepFirst()
            {
                string? failure = null;
                void Status(string text) => failure = text;
                window.StatusAnnounced += Status;
                try
                {
                    var command = BrowserWindow.PrepareTabMenu(window.VisibleTabButton(square)!)!.Items.OfType<MenuItem>()
                        .Single(item => Equals(item.Header, "Put Tab to Sleep"));
                    command.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    await Poll(() => first.Core?.IsSuspended == true || failure != null ? first : null, token,
                        "The first ordinary pin did not finish its sleep command.");
                    Check(first.Core!.IsSuspended && window.Active != square, "The first ordinary pin must suspend. " + failure);
                    await Idle(window, token);
                    var tile = window.VisibleTabButton(square)!;
                    Check(AutomationProperties.GetItemStatus(tile) == "Sleeping" &&
                        VisualChildren(tile).OfType<Border>().Any(icon => icon.Child is TextBlock or Image && icon.Opacity == .45),
                        "The first sleeping pin should dim immediately.");
                }
                finally { window.StatusAnnounced -= Status; }
            }
            // A video site can tear down an ad frame as the selected page
            // becomes hidden. That changes the probe generation during sleep.
            await first.Execute("""
                const adFrame = document.createElement('iframe');
                adFrame.srcdoc = '<body></body>';
                adFrame.onload = () => window.adLoaded = true;
                document.body.append(adFrame);
                document.addEventListener('visibilitychange', () => {
                    if (document.hidden) adFrame.remove();
                }, {once:true});
                """);
            await WaitForDocumentCheck(first, "window.adLoaded && !document.hidden", "Active video pin has a child frame.", token);
            await Idle(window, token);
            await SleepFirst();
            window.Select(square);
            await Idle(window, token);
            Check(await first.Execute("!adFrame.isConnected") == "true", "The page removed its frame when hidden.");
            await first.Execute("thumbnail.muted = false;");
            await Idle(window, token);
            Check(!first.Core!.IsDocumentPlayingAudio, "A video-only stream has no sound even at full volume.");
            await SleepFirst();
            window.Select(square);
            await Idle(window, token);
            await first.Execute("thumbnail.pause(); thumbnail.srcObject.getTracks().forEach(t => t.stop()); thumbnail.remove();");
            await first.Execute("""
                const guardFrame = document.createElement('iframe');
                guardFrame.sandbox = 'allow-same-origin';
                guardFrame.hidden = true;
                guardFrame.src = 'about:blank';
                guardFrame.onload = () => window.guardReady = true;
                document.body.append(guardFrame);
                """);
            while (await first.Execute("window.guardReady === true") != "true") await Task.Delay(20, token);
            await Idle(window, token);
            Check(await first.CheckSleep() == null, "Automatic sleep still requires every document to answer.");
            await first.Execute("guardFrame.contentDocument.body.append(guardFrame.contentDocument.createElement('input'));");
            Check(await first.CheckSleep(manualPin: true) == null, "A nonempty sandbox must still veto manual sleep.");
            await first.Execute("guardFrame.contentDocument.body.replaceChildren();");
            await SleepFirst();
            window.Select(square);
            await Idle(window, token);
            await first.Execute("guardFrame.remove();");
            await Idle(window, token);
            var blank = window.OpenTab(focus: true);
            await Idle(window, token);
            await SleepFirst();
            Check(window.Active == blank, "Sleeping a background pin must leave New Tab selected.");
            window.Select(front);
            app.Library(space.Profile).SharedPins.Add(shared);
            await Refresh();
            window.Select(square, focus: false);
            var firstPane = window.GetPage(square);
            await WaitFor(firstPane, "/pin-sleep-square", token);
            window.Select(row, focus: false);
            await WaitFor(window.GetPage(row), "/pin-sleep-row", token);
            space.Splits.Add([square.Id, row.Id]);
            window.Select(square, focus: false);
            await Idle(window, token);
            Check(space.Panes.Count == 2, "The first pinned page is active inside a split.");
            var blocked = await window.PutToSleep(square, manual: true, leaveFront: true);
            Check(blocked == null && firstPane.Core?.IsSuspended == true &&
                window.Active != row && space.Splits.Any(split => split.SequenceEqual([square.Id, row.Id])),
                "Sleeping the first pinned pane leaves its split intact and selects a tab outside it. " + blocked);
            // Opt in to a real, signed-out YouTube pin without making the
            // ordinary suite depend on the network or a regional consent page.
            if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_YOUTUBE_PIN") == "1")
            {
                space.Splits.Clear();
                window.Select(square);
                await Idle(window, token);
                first.Core!.Navigate("https://www.youtube.com/");
                const string loaded = "location.hostname === 'www.youtube.com' && document.readyState === 'complete' && !!document.querySelector('ytd-app')";
                for (var n = 0; n < 180 && (first.Loading || await first.Execute(loaded) != "true"); n++)
                    await Task.Delay(150, token);
                Check(!first.Loading && await first.Execute(loaded) == "true",
                    "Expected the live YouTube app. Host " + new Uri(first.Core.Source).Host);
                await Task.Delay(1000, token);
                await SleepFirst();
                await Task.Delay(2500, token);
                Check(first.Core.IsSuspended && square.Suspended, "YouTube woke up after leaving the pin.");
            }
            if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_SPOTIFY_PIN") == "1")
            {
                space.Splits.Clear();
                space.Groups.Add(folder);
                row.GroupId = folder.Id;
                window.Select(row);
                await Refresh();
                core.Navigate("https://open.spotify.com/intl-fr/");
                const string loaded = "location.hostname === 'open.spotify.com' && document.readyState === 'complete' && !!document.querySelector('main')";
                for (var n = 0; n < 180 && (rowPage.Loading || await rowPage.Execute(loaded) != "true"); n++)
                    await Task.Delay(150, token);
                Check(!rowPage.Loading && await rowPage.Execute(loaded) == "true",
                    "Expected the live Spotify web player. Host " + new Uri(core.Source).Host);
                await Task.Delay(1000, token);
                await SleepFolderPin();
                await Task.Delay(2500, token);
                CheckSleepingRow();
                Check(core.IsSuspended, "Spotify woke up after leaving its folder pin.");
                window.Select(row);
                await Idle(window, token);
                Check(!core.IsSuspended && await rowPage.Execute(loaded) == "true", "The Spotify player wakes in place.");
                window.Select(front);
                await Idle(window, token);
                await SleepFolderPin();
                CheckSleepingRow();
                Check(window.Active == front, "Sleeping Spotify in the background leaves the active tab alone.");
            }
        }
        finally
        {
            (prefs.Layout, prefs.Sidebar, prefs.Narrowed, prefs.ListPins, prefs.ListedPinTiles,
                prefs.PinColours, prefs.DimSleepingTabs, prefs.DimWaitingPins, prefs.RingsKeptAwakeTabs,
                prefs.KeepsSitesAwake, prefs.AwakeSites, prefs.SiteNotifications, prefs.InstantMotion, prefs.SiteIcons,
                prefs.FoldToIcons, prefs.FoldStaysPut, prefs.HideSidebarUntilHover, prefs.OpenedIconPills, prefs.FloatingColumn, prefs.ArcSidebar, prefs.PinFolders) = previous;
            window.CloseRequested();
        }
    }
}
