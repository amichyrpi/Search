using System.Text;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseExtensionStore(App app, CancellationToken token)
    {
        const string id = "abcdefghijklmnopabcdefghijklmnop";
        const string other = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string origin = "https://chromewebstore.google.com";
        const string results = "/search/notes";
        const string logo = origin + "/productlogos/chrome/logo.svg";
        var listing = new Uri(origin + "/detail/store-fixture/" + id);
        var nextListing = new Uri(origin + "/detail/other-fixture/" + other);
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
        (string Profile, string Id)? blockedInstall = null;
        try
        {
            window.ShowSettingsCategory("Extensions");
            await Idle(window, token);
            var groups = VisualChildren(window).OfType<StackPanel>().Where(group =>
                group.IsVisible && System.Windows.Automation.AutomationProperties.GetAutomationId(group) == "SettingsGroup").ToArray();
            Check(groups.Length >= 3 && groups.Zip(groups.Skip(1)).All(pair =>
                pair.Second.TranslatePoint(new Point(), window).Y - pair.First.TranslatePoint(new Point(), window).Y
                    >= pair.First.ActualHeight + 12), "Extension cards have a visible gap between their rounded borders.");
            var link = VisualChildren(window).OfType<TextBox>().Single(box =>
                box.IsVisible && System.Windows.Automation.AutomationProperties.GetName(box) == "Paste a link to an extension, or its id");
            var submit = VisualChildren(window).OfType<Button>().Single(button =>
                button.IsVisible && System.Windows.Automation.AutomationProperties.GetName(button) == "Add extension from link");
            Check(!submit.IsEnabled, "An empty extension link cannot start an install.");
            link.Text = "https://chromewebstore.google.com.example.org/detail/" + id;
            Check(!submit.IsEnabled, "The inline installer rejects lookalike domains.");
            link.Text = id;
            Check(submit.IsEnabled, "A Chrome extension ID is enough.");
            link.Text = sameListing.AbsoluteUri;
            Check(submit.IsEnabled, "The inline installer accepts a Store listing with a locale query.");
            var profileForSettings = await window.BrowserProfile().WaitAsync(token);
            var reserved = (profileForSettings!.ProfileName, id);
            Check(app.ExtensionInstalls.Add(reserved), "Reserve the download in this test profile.");
            try
            {
                submit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, submit));
                for (int attempt = 0; attempt < 100 && link.IsReadOnly; attempt++) await Task.Delay(20, token);
                Check(!link.IsReadOnly && submit.IsEnabled && link.Text == sameListing.AbsoluteUri &&
                    VisualChildren(window).OfType<TextBlock>().Any(label => label.Text == "This extension is already being installed."),
                    "Duplicate installs keep the inline entry intact and do not download another copy.");
            }
            finally { app.ExtensionInstalls.Remove(reserved); }
            var add = VisualChildren(window).OfType<Button>().Single(button =>
                button.IsVisible && System.Windows.Automation.AutomationProperties.GetName(button) == "Open the Store");
            // Handle Click synchronously so the fixture can intercept the first document before WebView2 starts.
            add.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, add));
            Check(window.Active is { Url: ExtensionStore.Home }, "Open the Store loads the Chrome Web Store in a tab.");

            var page = window.GetPage(window.Active!);
            var view = VisualChildren(page.View).OfType<WebView2CompositionControl>().Single();
            Check(view.CoreWebView2 is null, "The Store fixture must register before the first navigation.");
            var starts = new List<string>();
            var unexpected = new List<string>();
            var installRequest = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            view.CoreWebView2InitializationCompleted += (_, initialized) =>
            {
                if (!initialized.IsSuccess || view.CoreWebView2 is not { } core) return;
                core.NavigationStarting += (_, args) => starts.Add(args.Uri);
                core.WebMessageReceived += (_, args) =>
                {
                    if (args.WebMessageAsJson.Contains("\"kind\":\"storeAdd\"", StringComparison.Ordinal))
                        installRequest.TrySetResult(args.Source);
                };
                core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All,
                    CoreWebView2WebResourceRequestSourceKinds.All);
                core.WebResourceRequested += (_, args) =>
                {
                    if (args.Request.Uri == logo)
                    {
                        var image = new MemoryStream(Encoding.UTF8.GetBytes("<svg xmlns='http://www.w3.org/2000/svg'/>"));
                        args.Response = app.Runtime.CreateWebResourceResponse(image, 200, "OK", "Content-Type: image/svg+xml");
                        return;
                    }
                    if (args.Request.Uri != ExtensionStore.Home)
                    {
                        unexpected.Add(args.Request.Uri);
                        args.Response = app.Runtime.CreateWebResourceResponse(new MemoryStream(), 404, "Not Found", "");
                        return;
                    }
                    var html = new MemoryStream(Encoding.UTF8.GetBytes($$"""
                        <!doctype html><link rel="icon" href="data:,">
                        <form id="search">
                          <input type="search" aria-label="Search extensions">
                          <button type="button" aria-label="Search suggestions" hidden>Suggestions</button>
                        </form>
                        <div id="results" hidden>
                          <a id="result" href="{{listing.AbsolutePath}}">Store fixture</a>
                        </div>
                        <section id="first" hidden lang="fr">
                          <div class="listing-header">
                            <h1>Store fixture</h1>
                            <div class="install" jscontroller="ri2s0b">
                              <div data-is-touch-wrapper="true">
                                <button id="native"><span>Ajouter à Google&nbsp;Chrome</span></button>
                              </div>
                            </div>
                            <button id="share">Partager</button>
                          </div>
                          <a href="{{nextListing.AbsolutePath}}">Other fixture</a>
                        </section>
                        <section id="second" hidden><h1>Other fixture</h1>
                          <div class="install"><button disabled>Add to Chrome</button></div>
                        </section>
                        <section id="fallback" hidden><h1>Updated listing title</h1></section>
                        <div role="dialog" id="other-dialog">Store help</div>
                        <script>
                          const style = new CSSStyleSheet();
                          style.replaceSync(`
                            .listing-header { display: grid; grid: "title install" "share share" / 1fr auto; align-items: center; }
                            .listing-header h1 { grid-area: title; margin: 0; }
                            .listing-header .install { grid-area: install; }
                            .listing-header .contents { display: contents; }
                            #share { grid-area: share; justify-self: start; }
                          `);
                          document.adoptedStyleSheets = [...document.adoptedStyleSheets, style];
                          const form = document.querySelector('#search');
                          const input = form.elements[0];
                          const suggestions = form.elements[1];
                          input.addEventListener('input', () => { suggestions.hidden = !input.value; });
                          function showPromo() {
                            document.querySelector('#promo')?.remove();
                            const promo = document.createElement('div');
                            promo.id = 'promo';
                            promo.setAttribute('role', 'dialog');
                            promo.innerHTML = '<img src="{{logo}}"><button>Switch to Chrome</button>';
                            document.body.append(promo);
                            promo.querySelector('button').focus();
                          }
                          function render() {
                            document.querySelector('#results').hidden = !location.pathname.startsWith('/search/');
                            document.querySelector('#first').hidden = location.pathname !== '{{listing.AbsolutePath}}';
                            document.querySelector('#second').hidden = location.pathname !== '{{nextListing.AbsolutePath}}';
                            document.querySelector('#fallback').hidden = true;
                          }
                          function show(path) { history.pushState(null, '', path); render(); }
                          form.addEventListener('submit', event => {
                            event.preventDefault();
                            show('/search/' + encodeURIComponent(input.value));
                            showPromo();
                          });
                          document.addEventListener('click', event => {
                            const link = event.target.closest('a');
                            if (!link) return;
                            event.preventDefault();
                            show(link.pathname);
                          });
                          addEventListener('popstate', render);
                          render();
                        </script>
                        """));
                    args.Response = app.Runtime.CreateWebResourceResponse(html, 200, "OK",
                        "Content-Type: text/html; charset=utf-8\r\nContent-Security-Policy: style-src 'none'");
                };
            };
            await WaitFor(page, new Uri(ExtensionStore.Home).AbsolutePath, token);
            const string noInstall = "!Array.from(document.querySelectorAll('button')).some(button => button.textContent === 'Add to Search')";
            Check(starts.SequenceEqual([ExtensionStore.Home]) && await page.Execute(noInstall) == "true",
                "The Store opens the category once without an install action.");
            var core = page.Core!;
            await page.Execute("input.focus()");
            await core.CallDevToolsProtocolMethodAsync("Input.insertText", """{"text":"nts"}""");
            await page.Execute("input.setSelectionRange(1, 1)");
            Check(await page.Execute("document.activeElement === input && input.value === 'nts' && input.selectionStart === 1") == "true",
                "The fixture starts with a partially typed search and a caret in the input.");
            await page.Execute("showPromo()");
            Check(await page.Execute("""
                document.activeElement === input && input.value === 'nts' && input.selectionStart === 1 &&
                  !document.querySelector('#promo').checkVisibility() && document.querySelector('#other-dialog').checkVisibility()
                """) == "true", "The Chrome promotion cannot appear over the Store or take focus from a partially typed search.");
            var presentation = PresentationSource.FromVisual(view);
            var sourceChanges = 0;
            SourceChangedEventHandler change = (_, _) => sourceChanges++;
            PresentationSource.AddSourceChangedHandler(view, change);
            try
            {
                window.RefreshColumn();
                await Idle(window, token);
                await core.CallDevToolsProtocolMethodAsync("Input.insertText", """{"text":"o"}""");
                await page.Execute("input.setSelectionRange(3, 3)");
                await core.CallDevToolsProtocolMethodAsync("Input.insertText", """{"text":"e"}""");
                Check(presentation != null && PresentationSource.FromVisual(view) == presentation && sourceChanges == 0 &&
                    await page.Execute("document.activeElement === input && input.value === 'notes' && !suggestions.hidden") == "true",
                    "Chrome refresh leaves the Store WebView mounted and its search field focused.");
            }
            finally
            {
                PresentationSource.RemoveSourceChangedHandler(view, change);
            }

            await core.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent",
                """{"type":"keyDown","key":"Enter","code":"Enter","windowsVirtualKeyCode":13,"text":"\r"}""");
            await core.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent",
                """{"type":"keyUp","key":"Enter","code":"Enter","windowsVirtualKeyCode":13}""");
            await WaitFor(page, results, token);
            Check(starts.Count == 1 && await page.Execute(noInstall +
                " && document.activeElement === input && input.value === 'notes' && !document.querySelector('#promo').checkVisibility()") == "true",
                "The same document shows search results while keeping the search field focused.");

            await page.Execute("document.querySelector('#result').click()");
            await WaitFor(page, listing.AbsolutePath, token);
            await WaitForDocumentCheck(page, ActionAt("#first .install"),
                "Search replaces the enabled French Chrome button with one action in the install slot.", token);
            Check(await page.Execute("""
                (() => {
                    const box = document.querySelector('#first .install button[data-search-store-action]').getBoundingClientRect();
                    const title = document.querySelector('#first h1').getBoundingClientRect();
                    const share = document.querySelector('#share').getBoundingClientRect();
                    return box.left >= title.right && box.bottom <= share.top &&
                        document.querySelector('#share').checkVisibility() && document.activeElement === input;
                })()
                """) == "true", "The action stays in the title row above Share and leaves the search field focused.");
            await page.Execute("document.getElementById('native').removeAttribute('data-search-store-native')");
            await WaitForDocumentCheck(page, ActionAt("#first .install") +
                " && !document.getElementById('native').checkVisibility({ visibilityProperty: true })",
                "Hydrating the existing button cannot bring back a second visible install action.", token);
            await page.Execute("""
                const searchAction = document.querySelector('#first .install button[data-search-store-action]');
                searchAction.focus();
                const storeButton = document.querySelector('#native');
                const translated = document.createElement('button');
                translated.textContent = 'Добавить в Хром';
                translated.disabled = true;
                storeButton.replaceWith(translated);
                """);
            await WaitForDocumentCheck(page, ActionAt("#first .install") + """

                && document.activeElement === searchAction
                && document.querySelector('#first .install button[data-search-store-action]') === searchAction
                """, "A rewritten Chrome button in another language keeps the same focused Search action.", token);
            await page.Execute("translated.disabled = false; translated.parentElement.classList.add('contents');");
            await WaitForDocumentCheck(page, ActionAt("#first .install") + " && document.activeElement === searchAction",
                "Enabling the native control and changing its wrapper layout keeps it hidden and preserves keyboard focus.", token);
            var revision = page.StoreLocationRevision;
            Check(page.StillOnStoreListing(id, revision), "The current listing accepts its own revision.");
            // Reserve this fixture ID so even a trusted click cannot start a download.
            var installKey = (core.Profile.ProfileName, id);
            Check(app.ExtensionInstalls.Add(installKey), "The offline fixture reserves the installation in its disposable profile.");
            blockedInstall = installKey;
            const string action = "document.querySelector('#first .install button[data-search-store-action]')";
            await page.Execute(action + ".click()");
            await Idle(window, token);
            Check(!installRequest.Task.IsCompleted, "A script-generated click on the Store action cannot request an install.");
            using (var position = JsonDocument.Parse((await page.Execute($$"""
                (() => {
                  const box = {{action}}.getBoundingClientRect();
                  return { x: box.x + box.width / 2, y: box.y + box.height / 2 };
                })()
                """))!))
            {
                var x = position.RootElement.GetProperty("x").GetDouble();
                var y = position.RootElement.GetProperty("y").GetDouble();
                foreach (var type in new[] { "mousePressed", "mouseReleased" })
                    await core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent",
                        JsonSerializer.Serialize(new { type, x, y, button = "left", clickCount = 1 }));
            }
            Check(await installRequest.Task.WaitAsync(TimeSpan.FromSeconds(5), token) == listing.AbsoluteUri,
                "A trusted click on the visible action sends an install request from the current listing.");

            await page.Execute("document.querySelector('#first a').click()");
            await WaitFor(page, nextListing.AbsolutePath, token);
            await WaitForDocumentCheck(page, ActionAt("#second .install"),
                "The install action moves to the second listing while the first stays hidden in the document.", token);
            Check(!page.StillOnStoreListing(id, revision) && page.StillOnStoreListing(other, page.StoreLocationRevision),
                "Only the current listing and visit can request an install.");

            await page.Execute("history.back()");
            await WaitFor(page, listing.AbsolutePath, token);
            await WaitForDocumentCheck(page, ActionAt("#first .install"),
                "Going back to the first listing restores its install action.", token);
            await page.Execute("document.querySelector('#first').hidden = true; document.querySelector('#fallback').hidden = false;");
            await WaitForDocumentCheck(page, "document.querySelector('#fallback h1 + button')?.textContent === 'Add to Search'",
                "The install action follows the visible heading when a listing re-renders without its Chrome button.", token);
            await page.Execute("""
                searchAction.focus();
                const lateInstall = document.createElement('div');
                lateInstall.className = 'install';
                lateInstall.innerHTML = '<button>Ajouter à Google&nbsp;Chrome</button>';
                document.querySelector('#fallback').append(lateInstall);
                """);
            await WaitForDocumentCheck(page, ActionAt("#fallback .install") + " && document.activeElement === searchAction",
                "A late French button in older markup takes the place of the heading fallback without losing focus.", token);
            await page.Execute("history.back()");
            await WaitFor(page, results, token);
            await WaitForDocumentCheck(page, noInstall,
                "The action disappears when the Store returns to the search results.", token);
            await page.Execute("history.forward()");
            await WaitFor(page, listing.AbsolutePath, token);
            await WaitForDocumentCheck(page, ActionAt("#first .install"),
                "Going forward to the listing restores the install action.", token);
            Check(starts.Count == 1 && !page.StillOnStoreListing(id, revision) &&
                page.StillOnStoreListing(id, page.StoreLocationRevision),
                "Returning to a listing keeps the Store document but invalidates any install started on the earlier visit.");
            var fixtureFolder = Directory.CreateDirectory(Path.Combine(app.DataPath, "store-button-fixture")).FullName;
            await File.WriteAllTextAsync(Path.Combine(fixtureFolder, "manifest.json"),
                """{"manifest_version":3,"name":"Store Button Fixture","version":"1"}""", token);
            var extension = await core.Profile.AddBrowserExtensionAsync(fixtureFolder).WaitAsync(token);
            var installedListing = "/detail/store-fixture/" + extension.Id;
            await page.Execute("history.replaceState(null, '', " + JsonSerializer.Serialize(installedListing) + ");");
            await WaitFor(page, installedListing, token);
            var catalog = window.CurrentExtensions;
            app.RegisterExtension(catalog, extension, fixtureFolder);
            await WaitForDocumentCheck(page, action + "?.textContent === 'Remove from Search'",
                "The installed extension has a Remove from Search action.", token);
            await app.RemoveProfileExtension(extension, catalog);
            await WaitForDocumentCheck(page, action + "?.textContent === 'Add to Search'",
                "Removing from the current profile restores Add to Search without reloading.", token);
            Check(unexpected.Count == 0, "The Store fixture uses only its in-memory document and logo.");
        }
        finally
        {
            (app.Prefs.SettingsPage, app.Prefs.Layout) = (savedCategory, savedLayout);
            window.CloseRequested();
            if (blockedInstall is { } key) app.ExtensionInstalls.Remove(key);
        }

        static string ActionAt(string selector) => $$"""
            document.querySelector('{{selector}} button[data-search-store-action]')?.textContent === 'Add to Search' &&
              document.querySelector('{{selector}} button[data-search-store-action]').checkVisibility() &&
              document.querySelector('{{selector}} button[data-search-store-native]') !== null &&
              Array.from(document.querySelectorAll('{{selector}} button:not([data-search-store-action])')).every(button =>
                !button.checkVisibility({ visibilityProperty: true })) &&
              document.querySelectorAll('button[data-search-store-action]').length === 1
            """;
    }
}
