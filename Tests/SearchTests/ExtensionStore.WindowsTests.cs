using System.Text;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseExtensionStore(App app, CancellationToken token)
    {
        const string id = "ddkjiahejlhfcafbddmgiahcphecmpfh";
        const string other = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string origin = "https://chromewebstore.google.com";
        var listing = new Uri(origin + "/detail/store-fixture/" + id);
        var sameListing = new Uri(listing + "?hl=fr");
        Check(ExtensionStore.ListingId(listing, sameListing) == id, "The Store action takes the ID from the current HTTPS listing.");
        foreach (var sender in new[] { origin + "/detail/" + other, ExtensionStore.Home,
                     "https://chromewebstore.google.com.example.org/detail/" + id,
                     "https://chromewebstore.google.com:444/detail/" + id,
                     "https://user@chromewebstore.google.com/detail/" + id,
                     "http://chromewebstore.google.com/detail/" + id })
            Check(ExtensionStore.ListingId(listing, new Uri(sender)) == null, "The Store action rejects a different listing or origin.");
        Check(ExtensionStore.ListingId(new Uri(ExtensionStore.Home), listing) == null,
            "A Store category page cannot request an install.");

        var (savedCategory, savedLayout) = (app.Prefs.SettingsPage, app.Prefs.Layout);
        app.Prefs.Layout = TabLayout.Sidebar;
        var space = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N") };
        var window = app.OpenWindow(new WindowSession { SpaceId = space.Id, Spaces = [space] }, show: false);
        window.ShowActivated = window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -30000;
        window.Show();
        try
        {
            window.ShowSettingsCategory("Extensions");
            await Idle(window, token);
            Invoke(window, "Add extension…");
            await Poll(() => window.Active is { Url: ExtensionStore.Home } tab ? tab : null, token,
                "The Add extension button did not open the Chrome Web Store.");

            var page = window.GetPage(window.Active!);
            await page.StartAsync().WaitAsync(token);
            var core = page.Core ?? throw new InvalidOperationException("WebView2 failed to initialize the Store fixture.");
            core.AddWebResourceRequestedFilter(listing.AbsoluteUri, CoreWebView2WebResourceContext.Document,
                CoreWebView2WebResourceRequestSourceKinds.Document);
            core.WebResourceRequested += (_, args) =>
            {
                if (args.Request.Uri != listing.AbsoluteUri) return;
                var html = new MemoryStream(Encoding.UTF8.GetBytes("""
                    <!doctype html><h1>Store fixture</h1>
                    <input type="search" aria-label="Search extensions">
                    <script>
                      window.resizes = 0;
                      addEventListener('resize', () => resizes++);
                    </script>
                    """));
                args.Response = app.Runtime.CreateWebResourceResponse(html, 200, "OK", "Content-Type: text/html; charset=utf-8");
            };
            page.Navigate(listing);
            await WaitFor(page, listing.AbsolutePath, token);
            await WaitForDocumentCheck(page, "document.querySelector('h1 + button')?.textContent === 'Add to Search'",
                "Search places its install action next to the Store listing title.", token);
            await page.Execute("document.querySelector('input').focus(); document.querySelector('input').value = 'notes';");
            var view = VisualChildren(page.View).OfType<Microsoft.Web.WebView2.Wpf.WebView2CompositionControl>().Single();
            var presentation = PresentationSource.FromVisual(view);
            var sourceChanges = 0;
            SourceChangedEventHandler change = (_, _) => sourceChanges++;
            PresentationSource.AddSourceChangedHandler(view, change);
            try
            {
                window.RefreshColumn();
                await Idle(window, token);
                Check(presentation != null && PresentationSource.FromVisual(view) == presentation && sourceChanges == 0 &&
                    await page.Execute("document.activeElement?.value") == "\"notes\"",
                    "Chrome refresh leaves the Store WebView mounted and its search field focused.");
            }
            finally
            {
                PresentationSource.RemoveSourceChangedHandler(view, change);
            }

            await page.Execute("""
                const heading = document.createElement('h1');
                heading.textContent = 'New listing title';
                const old = document.querySelector('h1');
                old.remove();
                document.body.append(heading);
                """);
            await WaitForDocumentCheck(page, "document.querySelector('h1 + button')?.textContent === 'Add to Search'",
                "The install action follows a replacement heading when the listing renders again.", token);

            await page.Execute("history.pushState(null, '', '/category/extensions');");
            await WaitForDocumentCheck(page, "document.querySelector('h1 + button') === null",
                "The action disappears when the Store navigates to a category within the same document.", token);
            await page.Execute("history.back();");
            await WaitForDocumentCheck(page, "document.querySelector('h1 + button')?.textContent === 'Add to Search'",
                "Going back to the listing in the same document restores the install action.", token);
        }
        finally
        {
            (app.Prefs.SettingsPage, app.Prefs.Layout) = (savedCategory, savedLayout);
            window.CloseRequested();
        }
    }
}
