using System.Net;
using System.Net.Http;
using System.Windows.Media.Imaging;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private sealed class IconResponse(Task<HttpContent> body) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            new(HttpStatusCode.OK) { Content = await body.WaitAsync(token) };
    }

    private sealed class StreamingIcon(byte[] bytes) : MemoryStream(bytes, writable: false)
    {
        public override bool CanSeek => false;
        public long Consumed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            if (CanRead) Consumed = Position;
            base.Dispose(disposing);
        }
    }

    private static async Task ExerciseFaviconMemory(App app, string origin, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(25));
        token = limit.Token;
        var url = new Uri(origin + "/icon-memory");
        var profile = "Profile-" + Guid.NewGuid().ToString("N");
        var saved = app.Prefs.SiteIcons;
        app.Prefs.SiteIcons = false;
        var tab = new Tab { Url = url.AbsoluteUri };
        var space = new Workspace { Profile = profile, ActiveId = tab.Id, Tabs = [tab] };
        var window = app.OpenWindow(new WindowSession { Spaces = [space], SpaceId = space.Id });
        try
        {
            var page = window.GetPage(tab);
            await WaitFor(page, url.AbsolutePath, token);
            // Change the real browser icon while Search displays a letter.
            await page.Execute("""
                (() => {
                    const link = document.createElement('link');
                    link.rel = 'icon';
                    link.href = "/tab-icon.png";
                    document.head.append(link);
                })()
                """);
            await Poll(() => page.Core?.FaviconUri?.EndsWith("/tab-icon.png", StringComparison.Ordinal) == true ? page : null,
                token, "The loopback page installed a favicon.");
            Check(page.Favicon == null, "Letters mode does not request a decoded favicon.");
            app.Prefs.SiteIcons = true;
            window.RefreshPreferences();
            var icon = await Poll(() => page.Favicon as BitmapSource, token,
                "Selecting Site icons updates the current document without a reload.");
            Check(app.TileIcons.Cached(profile, url) == icon, "The normal page contributed its icon to this profile.");
            await Poll(() => VisualChildren(window).OfType<Image>().FirstOrDefault(image =>
                    image.IsVisible && image.Source == icon && image.Clip is RectangleGeometry),
                token, "The tab displays the real WebView2 icon with rounded corners.");
            await page.Execute("""
                (() => {
                    const canvas = document.createElement('canvas');
                    canvas.width = canvas.height = 32;
                    const image = canvas.getContext('2d');
                    image.fillStyle = '#ff0044';
                    image.fillRect(0,0,32,32);
                    document.querySelector('link[rel=icon]').href = canvas.toDataURL();
                })()
                """);
            var live = await Poll(() => page.Favicon != icon ? page.Favicon : null, token,
                "The document draws its unread badge.");
            Check(page.HasLiveIcon && app.TileIcons.Cached(profile, url) == icon, "The unread badge stays out of the site cache.");
            window.CacheHomeIcon(page);
            Check(app.TileIcons.Cached(profile, url) == icon, "Adding the page to Home cannot publish its live counter.");
            await page.Execute("history.pushState(null, '', '?view=all#messages')");
            await Poll(() => page.Source?.Fragment == "#messages" ? page : null, token, "A query and hash changed.");
            Check(page.Favicon == live, "A query or fragment keeps the live badge.");
            await page.Execute("history.pushState(null, '', '/other-inbox')");
            await Poll(() => page.Source?.AbsolutePath == "/other-inbox" && page.Favicon == null ? page : null,
                token, "An account path change drops the badge without a full navigation.");
            await Poll(() => page.Core?.FaviconUri?.StartsWith("data:", StringComparison.Ordinal) == true ? page : null,
                token, "WebView2 reannounces the badge on an in-document account switch.");
            await Idle(window, token);
            Check(page.Favicon == null && app.TileIcons.Cached(profile, url) == icon && tab.Url == origin + "/other-inbox",
                $"A stale icon cannot return after pushState: page {page.Favicon != null}, cached {app.TileIcons.Cached(profile, url) == icon}, path {tab.Url}.");
            await Poll(() => VisualChildren(window).OfType<Image>().FirstOrDefault(image =>
                    image.IsVisible && image.Source == icon && image.Clip is RectangleGeometry),
                token, "A tab without a live icon falls back to the ordinary cached site image.");
            await page.Execute("history.replaceState(null, '', '/icon-memory')");
            await page.Execute("document.querySelector('link[rel=icon]').href = document.createElement('canvas').toDataURL()");
            var restored = await Poll(() => page.Favicon, token, "Returning to the original page allows a new badge.");
            const string other = "Other profile";
            app.TileIcons.Keep(other, url, icon);
            app.ClearHistory(profile);
            Check(app.TileIcons.Cached(profile, url) == null && page.Favicon == restored &&
                app.TileIcons.Cached(other, url) == icon, "Clearing history releases only its decoded cache. Open pages retain their icons.");
            app.TileIcons.Forget(other);

            app.Prefs.SiteIcons = false;
            window.RefreshPreferences();
            await Idle(window, token);
            Check(!VisualChildren(window).OfType<Image>().Any(image => image.IsVisible && image.Source == restored),
                "Selecting Letters replaces an already loaded site icon in the tab.");
            app.Prefs.SiteIcons = true;
            window.RefreshPreferences();
            await Idle(window, token);
            var hidden = new Tab { Private = true, Url = origin + "/private-icon" };
            var privateSpace = new Workspace { Profile = profile, ActiveId = hidden.Id, Tabs = [hidden] };
            var privateWindow = app.OpenWindow(new WindowSession { Spaces = [privateSpace], SpaceId = privateSpace.Id });
            try
            {
                var privatePage = privateWindow.GetPage(hidden);
                await WaitFor(privatePage, "/private-icon", token);
                await privatePage.Execute("""
                    const icon = document.createElement('link');
                    icon.rel = 'icon';
                    icon.href = '/tab-icon.png';
                    document.head.append(icon);
                    """);
                await Poll(() => privatePage.Favicon, token, "A private document displays its own icon.");
                Check(app.TileIcons.Cached(profile, url) == null, "A private page never populates the regular icon cache.");
                app.Prefs.SiteIcons = false;
                privateWindow.RefreshPreferences();
                Check(privatePage.Favicon == null, "Letters release the decoded private image.");
                app.Prefs.SiteIcons = true;
                privateWindow.RefreshPreferences();
                await Poll(() => privatePage.Favicon, token, "The private controller can redraw after eviction.");
                Check(app.TileIcons.Cached(profile, url) == null, "Private redraw stays private.");
            }
            finally { privateWindow.CloseRequested(); }
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(icon));
            using var buffer = new MemoryStream();
            png.Save(buffer);
            var held = new TaskCompletionSource<HttpContent>(TaskCreationOptions.RunContinuationsAsynchronously);
            var cache = new Favicons(() => new IconResponse(held.Task));
            var request = cache.FetchOnce(profile, url, token);
            cache.Forget(profile);
            held.SetResult(new ByteArrayContent(buffer.ToArray()));
            Check(!await request && cache.Cached(profile, url) == null,
                "An outstanding response cannot restore an evicted icon.");

            // Start with a valid image so decoding alone cannot reject an oversized reply.
            var large = new byte[2 * 1024 * 1024];
            buffer.ToArray().CopyTo(large, 0);
            foreach (var declared in new[] { true, false })
            {
                using var source = new StreamingIcon(large);
                var content = new StreamContent(source);
                if (declared) content.Headers.ContentLength = large.Length;
                var oversized = new Favicons(() => new IconResponse(Task.FromResult<HttpContent>(content)));
                Check(!await oversized.FetchOnce(profile, url, token) && source.Consumed < large.Length &&
                    oversized.Cached(profile, url) == null, "Known and streamed icon sizes are bounded before decoding.");
            }
        }
        finally
        {
            app.Prefs.SiteIcons = saved;
            window.Close();
        }
    }
}
