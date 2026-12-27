using System.Windows.Automation;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseBookmarksBarUnderStrip(App app, CancellationToken token)
    {
        Check(app.IsTest, "Bookmark layout uses an isolated profile.");
        var prefs = app.Prefs;
        var saved = (prefs.Layout, prefs.Sidebar, prefs.ShowBookmarksBar, prefs.BookmarksNewTabOnly, prefs.BookmarksInSidebar,
            prefs.BookmarksIconsOnly, prefs.CompactTabStrip, prefs.LightsInFullScreen, prefs.MenuBarOverPage,
            prefs.AlwaysShowAddress, prefs.AddressAbovePage, prefs.HideSidebarUntilHover, prefs.PageCard, prefs.InstantMotion);
        prefs.Layout = TabLayout.AcrossTop;
        prefs.Sidebar = SidebarState.Full;
        prefs.ShowBookmarksBar = prefs.BookmarksIconsOnly = prefs.InstantMotion = true;
        prefs.BookmarksNewTabOnly = prefs.BookmarksInSidebar = prefs.CompactTabStrip = prefs.MenuBarOverPage = false;
        prefs.AlwaysShowAddress = prefs.AddressAbovePage = prefs.HideSidebarUntilHover = false;
        prefs.PageCard = false;
        var profile = "Profile-" + Guid.NewGuid().ToString("N");
        var names = new[] { "One", "Two", "Three" };
        foreach (var name in names) app.Library(profile).AddBookmark(name, $"https://{name.ToLowerInvariant()}.example/");
        var tab = new Tab { Url = "about:blank#bookmarks-layout" };
        var space = new Workspace { Profile = profile, ActiveId = tab.Id, Tabs = [tab] };
        var window = app.OpenWindow(new WindowSession { SpaceId = space.Id, Spaces = [space], Width = 1000, Height = 640 }, show: false);
        window.ShowActivated = window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -30000;
        window.Show();

        FrameworkElement? ById(string id) => VisualChildren(window).OfType<FrameworkElement>()
            .SingleOrDefault(item => item.IsVisible && AutomationProperties.GetAutomationId(item) == id);
        Rect Bounds(FrameworkElement element) => new(element.TranslatePoint(default, window), element.RenderSize);
        async Task Layout()
        {
            await Idle(window, token);
            window.UpdateLayout();
        }
        void CheckBar(double expectedTop, string variant)
        {
            var bar = VisualChildren(window).OfType<Grid>().Single(item => item.IsVisible && AutomationProperties.GetName(item) == "Bookmarks bar");
            var frame = Bounds(bar);
            Check(Math.Abs(frame.Top - expectedTop) <= .5 && Math.Abs(frame.Height - BookmarksBar.height) <= .5,
                $"{variant}: the bookmark band starts at {expectedTop}, actual bounds {frame}.");
            var marks = VisualChildren(bar).OfType<Button>().Where(button => button.IsVisible &&
                names.Contains(AutomationProperties.GetName(button))).ToArray();
            Check(marks.Select(AutomationProperties.GetName).SequenceEqual(names), $"{variant}: all three bookmarks are visible in order.");
            foreach (var mark in marks)
            {
                var button = Bounds(mark);
                Check(button.Top >= frame.Top && button.Bottom <= frame.Bottom + .5 &&
                    button.Bottom <= window.BookmarkPageTopForSmoke() + .5,
                    $"{variant}: {AutomationProperties.GetName(mark)} is inside the bar and above the page.");
            }
        }
        void CheckUnderStrip(double height, double inset, string variant)
        {
            var band = ById("TopTabBand");
            Check(band != null, $"{variant}: the tab strip is visible (layout {prefs.Layout}, column {prefs.Sidebar}, window {window.WindowState}, visible {window.IsVisible}).");
            var strip = Bounds(band!);
            Check(Math.Abs(strip.Height - height) <= .5 && Math.Abs(strip.Top - inset) <= .5,
                $"{variant}: the tab strip has the requested height and inset, actual bounds {strip}.");
            CheckBar(strip.Bottom, variant);
        }

        try
        {
            await Layout();
            var windowInset = Bounds(ById("TopTabBand")!).Top;
            CheckUnderStrip(52, windowInset, "normal window");
            prefs.CompactTabStrip = true;
            window.RefreshPreferences();
            await Layout();
            CheckUnderStrip(36, windowInset, "shorter tab strip");

            foreach (var (lights, overlays) in new[] { (false, false), (true, false), (false, true) })
            {
                prefs.CompactTabStrip = lights;
                prefs.LightsInFullScreen = lights;
                prefs.MenuBarOverPage = overlays;
                window.RefreshPreferences();
                window.ExecuteCommand("fullscreen");
                await Layout();
                Check(window.WindowFillsScreen, "The window entered fullscreen.");
                var height = lights ? 36 : 52;
                var strip = ById("TopTabBand") ?? throw new InvalidOperationException("The tab strip is missing in fullscreen.");
                var exit = VisualChildren(strip).OfType<Button>().Any(button => AutomationProperties.GetName(button) == "Exit full screen");
                Check(exit == lights, "The fullscreen window buttons follow their setting.");
                CheckUnderStrip(height, 0, "fullscreen before revealing commands");
                var commands = window.MenuBarPointerForSmoke(0) ?? throw new InvalidOperationException("Fullscreen commands did not reveal.");
                await Layout();
                var inset = lights || overlays ? 0 : commands.ActualHeight;
                Check(commands.ActualHeight > 0, "The native command strip occupies a visible band.");
                CheckUnderStrip(height, inset, $"fullscreen with commands revealed (buttons {lights}, overlay {overlays})");
                window.MenuBarPointerForSmoke(0, onBrowser: false);
                await Layout();
                CheckUnderStrip(height, 0, "fullscreen after hiding commands");
                window.ExecuteCommand("fullscreen");
                await Layout();
            }

            prefs.Layout = TabLayout.Sidebar;
            window.RefreshPreferences();
            await Layout();
            Check(ById("TopTabBand") == null && ById("PageToolbar") == null, "The column leaves no top strip or page toolbar.");
            var pageTop = Bounds(ById("PageCard")!).Top;
            CheckBar(pageTop, "beside the column without a page toolbar");
            prefs.PageCard = true;
            window.RefreshPreferences();
            await Layout();
            var floatingBar = VisualChildren(window).OfType<Grid>().Single(item =>
                item.IsVisible && AutomationProperties.GetName(item) == "Bookmarks bar");
            CheckBar(pageTop + Design.CardGap / 2, "floating above the page card");
            Check(Math.Abs(Bounds(ById("PageCard")!).Top - Bounds(floatingBar).Bottom - Design.CardGap / 2) <= .5,
                "The floating bookmarks bar shares the available space evenly above and below its buttons.");

            prefs.AddressAbovePage = prefs.AlwaysShowAddress = true;
            foreach (var (sidebar, autoHide, card) in new[]
            {
                (SidebarState.Full, false, false), (SidebarState.Full, false, true), (SidebarState.Hidden, false, false),
                (SidebarState.Full, true, false), (SidebarState.Full, true, true)
            })
            {
                (prefs.Sidebar, prefs.HideSidebarUntilHover, prefs.PageCard) = (sidebar, autoHide, card);
                window.RefreshPreferences();
                await Layout();
                var variant = $"column {sidebar}, hidden until hover {autoHide}, card {card}";
                Check(ById("TopTabBand") == null && ById("PageToolbar") is { ActualHeight: > 0 }, $"{variant}: only the address row is above the bar.");
                var toolbar = Bounds(ById("PageToolbar")!);
                CheckBar(toolbar.Bottom, variant);
                Check(window.BookmarkPageTopForSmoke() > toolbar.Bottom + BookmarksBar.height - .5,
                    $"{variant}: the live page starts below the address and bookmarks.");
            }
        }
        finally
        {
            window.CloseRequested();
            (prefs.Layout, prefs.Sidebar, prefs.ShowBookmarksBar, prefs.BookmarksNewTabOnly, prefs.BookmarksInSidebar,
                prefs.BookmarksIconsOnly, prefs.CompactTabStrip, prefs.LightsInFullScreen, prefs.MenuBarOverPage,
                prefs.AlwaysShowAddress, prefs.AddressAbovePage, prefs.HideSidebarUntilHover, prefs.PageCard, prefs.InstantMotion) = saved;
        }
    }
}

internal sealed partial class BrowserWindow
{
    internal double BookmarkPageTopForSmoke() => stage.TranslatePoint(default, this).Y;
}
