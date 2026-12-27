using System.Windows.Automation;
using System.Windows.Media.Imaging;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseBookmarkIconArrival(App app, CancellationToken token)
    {
        Check(app.IsTest, "Favicon adoption uses isolated profiles and synthetic pixels.");
        var prefs = app.Prefs;
        var saved = (prefs.Layout, prefs.Sidebar, prefs.SiteIcons, prefs.ShowBookmarksBar, prefs.BookmarksInSidebar,
            prefs.BookmarksNewTabOnly, prefs.HideSidebarUntilHover, prefs.HomePage, prefs.HomeTiles);
        prefs.Layout = TabLayout.Sidebar;
        prefs.Sidebar = SidebarState.Full;
        prefs.SiteIcons = prefs.ShowBookmarksBar = true;
        prefs.BookmarksNewTabOnly = prefs.HideSidebarUntilHover = prefs.HomeTiles = false;
        prefs.HomePage = "";
        var profile = "Profile-" + Guid.NewGuid().ToString("N");
        var other = "Profile-" + Guid.NewGuid().ToString("N");
        var library = app.Library(profile);
        var page = new Uri("https://bookmark-icon-arrival.example/article");
        var iconOrigin = new Uri(page, "/favicon.png");
        library.AddBookmark("Icon arrival", page.AbsoluteUri);

        var pixels = Enumerable.Repeat(0xff235bccu, 16 * 16).ToArray();
        var bitmap = BitmapSource.Create(16, 16, 96, 96, PixelFormats.Bgra32, null, pixels, 16 * 4);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var buffer = new MemoryStream();
        encoder.Save(buffer);
        var png = buffer.ToArray();

        BrowserWindow? window = null;
        var arrivals = 0;
        ImageSource? announced = null;
        var cache = app.TileIcons;
        var origin = page.GetLeftPart(UriPartial.Authority);
        void Arrived(string changedProfile, string changedOrigin)
        {
            if (changedProfile != profile || changedOrigin != origin) return;
            arrivals++;
            announced = cache.Cached(profile, page);
        }
        cache.Arrived += Arrived;
        try
        {
            var tab = new Tab();
            var space = new Workspace { Profile = profile, ActiveId = tab.Id, Tabs = [tab] };
            window = app.OpenWindow(new WindowSession { SpaceId = space.Id, Spaces = [space], Width = 900, Height = 640 });
            foreach (var side in new[] { false, true })
            {
                // Re-create the letter fallback after clearing the imported/cached icon.
                app.ClearHistory(profile);
                prefs.BookmarksInSidebar = side;
                window.RefreshPreferences();
                await Idle(window, token);
                window.UpdateLayout();
                var area = VisualChildren(window).OfType<FrameworkElement>().Single(element => element.IsVisible &&
                    AutomationProperties.GetName(element) == (side ? "Sidebar bookmarks" : "Bookmarks bar"));
                Button Mark() => VisualChildren(area).OfType<Button>().Single(button =>
                    button.IsVisible && AutomationProperties.GetName(button) == "Icon arrival");
                static Image? Icon(Button button) => VisualChildren(button).OfType<Image>().SingleOrDefault();
                var mark = Mark();
                var size = mark.RenderSize;
                var before = arrivals;
                Check(cache.Cached(profile, page, library) == null && Icon(mark) == null, "The visible bookmark starts with its letter fallback.");

                cache.Adopt(other, iconOrigin, app.Library(other), png);
                cache.Adopt(profile, new Uri("https://unrelated-bookmark.example/favicon.png"), library, png);
                Check(arrivals == before && Icon(mark) == null, "Other profiles and origins leave the bookmark's letter in place.");
                cache.Adopt(profile, iconOrigin, library, [0x89, 0x50, 0x4e, 0x47]);
                Check(arrivals == before && Icon(mark) == null, "An incomplete image does not announce an icon.");

                cache.Adopt(profile, iconOrigin, library, png);
                cache.Adopt(profile, page, library, png);
                await Idle(window, token);
                window.UpdateLayout();
                Check(arrivals == before + 1 && announced is BitmapSource && cache.Cached(profile, page) == announced,
                    "Adopting a PNG publishes the newly cached origin exactly once, including when imported again.");
                Check(Mark() == mark && mark.RenderSize == size && Icon(mark)?.Source == announced,
                    $"The existing {(side ? "sidebar" : "horizontal bar")} bookmark updates without input or a size change.");
            }
        }
        finally
        {
            cache.Arrived -= Arrived;
            if (window is { IsClosed: false }) window.CloseRequested();
            app.ClearHistory(profile);
            app.ClearHistory(other);
            (prefs.Layout, prefs.Sidebar, prefs.SiteIcons, prefs.ShowBookmarksBar, prefs.BookmarksInSidebar,
                prefs.BookmarksNewTabOnly, prefs.HideSidebarUntilHover, prefs.HomePage, prefs.HomeTiles) = saved;
        }
    }
}
