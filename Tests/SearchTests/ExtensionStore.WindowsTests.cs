using System.Text;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseExtensionStore(App app, CancellationToken token)
    {
        const string id = "ddkjiahejlhfcafbddmgiahcphecmpfh";
        const string other = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string origin = "https://chromewebstore.google.com";
        const string results = "/search/notes";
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
        Check(ExtensionStore.IsStoreSource(new Uri(origin + results)) &&
            !ExtensionStore.IsStoreSource(new Uri("http://chromewebstore.google.com")),
            "The document bridge can initialize on HTTPS search results.");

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
            var add = VisualChildren(window).OfType<Button>().Single(button =>
                button.IsVisible && System.Windows.Automation.AutomationProperties.GetName(button) == "Add extension…");
            // Handle Click synchronously so the fixture can intercept the first document before WebView2 starts.
            add.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, add));
            Check(window.Active is { Url: ExtensionStore.Home }, "The Add extension button opens the Chrome Web Store.");

            var page = window.GetPage(window.Active!);
            var view = VisualChildren(page.View).OfType<WebView2CompositionControl>().Single();
            Check(view.CoreWebView2 is null, "The Store fixture must register before the first navigation.");
            var starts = new List<string>();
            view.CoreWebView2InitializationCompleted += (_, initialized) =>
            {
                if (!initialized.IsSuccess || view.CoreWebView2 is not { } core) return;
                core.NavigationStarting += (_, args) => starts.Add(args.Uri);
                core.AddWebResourceRequestedFilter(origin + "/*", CoreWebView2WebResourceContext.Document,
                    CoreWebView2WebResourceRequestSourceKinds.Document);
                core.WebResourceRequested += (_, args) =>
                {
                    var html = new MemoryStream(Encoding.UTF8.GetBytes($$"""
                        <!doctype html><link rel="icon" href="data:,">
                        <form id="search"><input type="search" aria-label="Search extensions"></form>
                        <a id="result" href="{{listing.AbsolutePath}}" hidden>Store fixture</a>
                        <section id="previous" hidden><h1>Store fixture</h1></section>
                        <section id="next" hidden><h1>Updated listing title</h1></section>
                        <script>
                          const form = document.querySelector('#search');
                          const result = document.querySelector('#result');
                          function render() {
                            result.hidden = !location.pathname.startsWith('/search/');
                            document.querySelector('#previous').hidden = location.pathname !== result.pathname;
                            document.querySelector('#next').hidden = true;
                          }
                          function show(path) { history.pushState(null, '', path); render(); }
                          form.addEventListener('submit', event => {
                            event.preventDefault();
                            show('/search/' + encodeURIComponent(form.elements[0].value));
                          });
                          result.addEventListener('click', event => {
                            event.preventDefault();
                            show(result.pathname);
                          });
                          addEventListener('popstate', render);
                          render();
                        </script>
                        """));
                    args.Response = app.Runtime.CreateWebResourceResponse(html, 200, "OK", "Content-Type: text/html; charset=utf-8");
                };
            };
            await WaitFor(page, new Uri(ExtensionStore.Home).AbsolutePath, token);
            Check(starts.SequenceEqual([ExtensionStore.Home]) && await page.Execute("document.querySelector('button') === null") == "true",
                "The Store opens the category once and leaves its search page untouched.");
            await page.Execute("document.querySelector('input').focus(); document.querySelector('input').value = 'notes';");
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

            await page.Execute("document.querySelector('form').requestSubmit()");
            await WaitFor(page, results, token);
            Check(starts.Count == 1 && await page.Execute("!document.querySelector('button') && document.activeElement?.value === 'notes'") == "true",
                "The same document shows search results while keeping the search field focused.");

            await page.Execute("document.querySelector('#result').click()");
            await WaitFor(page, listing.AbsolutePath, token);
            await WaitForDocumentCheck(page, "document.querySelector('#previous h1 + button')?.textContent === 'Add to Search'",
                "Search places its install action next to the Store listing title.", token);
            var revision = page.StoreLocationRevision;
            Check(page.StillOnStoreListing(id, revision), "The current listing accepts its own revision.");

            await page.Execute("document.querySelector('#previous').hidden = true; document.querySelector('#next').hidden = false;");
            await WaitForDocumentCheck(page, "document.querySelector('#next h1 + button')?.textContent === 'Add to Search'",
                "The install action follows the visible heading when the old view stays hidden in the document.", token);

            await page.Execute("history.back()");
            await WaitFor(page, results, token);
            await WaitForDocumentCheck(page, "document.querySelector('h1 + button') === null",
                "The action disappears when the Store returns to the search results.", token);
            await page.Execute("history.forward()");
            await WaitFor(page, listing.AbsolutePath, token);
            await WaitForDocumentCheck(page, "document.querySelector('#previous h1 + button')?.textContent === 'Add to Search'",
                "Going forward to the listing restores the install action.", token);
            Check(starts.Count == 1 && !page.StillOnStoreListing(id, revision) &&
                page.StillOnStoreListing(id, page.StoreLocationRevision),
                "Returning to a listing keeps the Store document but invalidates any install started on the earlier visit.");
        }
        finally
        {
            (app.Prefs.SettingsPage, app.Prefs.Layout) = (savedCategory, savedLayout);
            window.CloseRequested();
        }
    }
}
