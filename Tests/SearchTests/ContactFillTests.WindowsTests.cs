using System.Text;
using System.Text.Json;
using System.Windows.Automation;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseContactFill(App app, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(50));
        token = limit.Token;
        const string origin = "https://127.0.0.1:44996";
        const string paymentOrigin = origin;
        const string merchant = "https://shop.example.org";
        const string checkout = "https://checkout.example.org";
        const string provider = "https://pay.example.org";
        const string crossSite = "https://js.stripe.com";
        const string unrelated = "https://unrelated.test";
        var shop = new Uri("https://www.example.org");
        foreach (var allowed in new[] { "https://checkout.example.org", "https://js.stripe.com",
            "https://assets.braintreegateway.com", "https://checkoutshopper-live-us.adyen.com" })
            Check(TabPage.PaymentOriginAllowed(shop, new Uri(allowed)), "Approved payment frame " + allowed);
        foreach (var blocked in new[] { "http://js.stripe.com", "https://js.stripe.com.other.example",
            "https://stripe.com", "https://js.stripe.com:8080", "https://checkoutshopper-test.else.adyen.com",
            "https://ads.example", "https://shop.example@ads.example" })
            Check(!TabPage.PaymentOriginAllowed(shop, new Uri(blocked)), "Reject unrelated payment frame " + blocked);
        Check(app.IsTest && !File.Exists(Path.Combine(app.DataPath, "SavedAddresses.dat")),
            "Address checks require a fresh disposable profile.");
        var prefs = app.Prefs;
        var home = new SavedAddress
        {
            Name = "Ada Lovelace", Street = "12 St James's Square\nFlat 3", City = "London",
            Phone = "+44 20 7946 0000", Country = "GB", PostalCode = "SW1Y 4JH", Email = "ada@example.test"
        };
        var office = home with { Id = Guid.NewGuid(), Email = "ada@engines.test", Street = "Office" };
        var savedAddress = new SavedAddress { Name = "Fixture Person", Email = "fixture@example.test", Street = "10 Example Lane" };
        var cardDirectory = Path.Combine(app.DataPath, "card-fill-fixture-" + Guid.NewGuid().ToString("N"));
        var cardStore = new SavedCards(cardDirectory);
        var savedCard = cardStore.Keep(new CardSecret("4242424242424242", "Fixture Cardholder", new CardExpiry(8, 2029)), "Test card")!;
        var cardProof = new PasswordProof();
        var cardApprovals = 0;
        var before = (prefs.FillsPasswords, prefs.FillsSavedAddresses, prefs.PrivateTabsInSeparateWindow);
        var space = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N") };
        var window = app.OpenWindow(new WindowSession { Width = 900, Height = 680, SpaceId = space.Id, Spaces = [space] }, show: false);
        window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -30000;
        window.Show();
        try
        {
            prefs.FillsPasswords = prefs.FillsSavedAddresses = false;
            var tab = window.Active!;
            var page = window.GetPage(tab);
            await page.StartAsync().WaitAsync(token);
            var core = page.Core!;
            page.TestPaymentCardStore = cardStore;
            page.TestPaymentCardProof = cardProof;
            page.TestPaymentCardVerify = (_, site, current) =>
            {
                cardApprovals++;
                return Task.FromResult(site.Origin == origin && current());
            };
            core.AddWebResourceRequestedFilter(origin + "/*", CoreWebView2WebResourceContext.All,
                CoreWebView2WebResourceRequestSourceKinds.All);
            core.AddWebResourceRequestedFilter("https://127.0.0.1:44998/*", CoreWebView2WebResourceContext.All,
                CoreWebView2WebResourceRequestSourceKinds.All);
            foreach (var fixture in new[] { merchant, checkout, provider, unrelated, crossSite })
                core.AddWebResourceRequestedFilter(fixture + "/*", CoreWebView2WebResourceContext.All,
                    CoreWebView2WebResourceRequestSourceKinds.All);
            var interceptedProvider = false;
            core.WebResourceRequested += (_, args) =>
            {
                var address = new Uri(args.Request.Uri);
                if (address.AbsoluteUri == crossSite + "/payment?fixture") interceptedProvider = true;
                var body = address.AbsolutePath == "/provider-checkout"
                    ? """
                    <!doctype html><meta charset="utf-8">
                    <iframe id="payment-frame" src="https://unrelated.test/payment" style="width:240px;height:150px"></iframe>
                    <input id="outside" autocomplete="cc-number">
                    <script>
                      addEventListener('message', e => {
                        const frame = document.getElementById('payment-frame').contentWindow;
                        if (e.source !== frame && e.source !== frame[0]) return;
                        if (e.data.startsWith('click')) window.fixtureClick = e.origin + ':' + e.data;
                        else window.fixtureStatus = e.origin + ':' + e.data;
                      });
                    </script>
                    """
                    : address.AbsolutePath == "/wrapper"
                    ? """
                    <!doctype html><meta charset="utf-8"><style>body{margin:0}iframe{border:0;width:230px;height:145px}</style>
                    <iframe></iframe><input id="wrapper-pan" autocomplete="cc-number">
                    <script>
                      const child = document.querySelector('iframe');
                      if (location.search === '?opaque') child.setAttribute('sandbox', 'allow-scripts');
                      child.src = 'https://pay.example.org/payment' + location.search;
                      if (location.search === '?local') {
                        const sibling = document.createElement('iframe');
                        sibling.src = '/payment?sibling';
                        document.body.append(sibling);
                        addEventListener('message', e => {
                          if (e.origin === 'https://shop.example.org' && e.source === parent && e.data === 'replace-child')
                            child.src = '/payment?local-new';
                        });
                      }
                    </script>
                    """
                    : address.AbsolutePath == "/payment"
                    ? """
                    <!doctype html><meta charset="utf-8"><style>input{display:block;width:180px;height:24px}</style>
                    <form id="payment"><input id="frame-cvv" autocomplete="cc-csc">
                    <input id="frame-pan" autocomplete="cc-number"><input id="frame-exp" autocomplete="cc-exp">
                    <input id="frame-name" autocomplete="cc-name"></form>
                    <input id="frame-email" type="email" autocomplete="email" style="position:absolute;left:198px;top:8px;width:20px">
                    <script>
                      if (location.hostname !== '127.0.0.1') {
                        const field = id => document.getElementById('frame-' + id).value;
                        const report = state => top.postMessage(state, 'https://shop.example.org');
                        addEventListener('load', () => report('ready' + location.search));
                        addEventListener('click', event => {
                          if (event.isTrusted && event.target.id === 'frame-pan' && document.activeElement === event.target)
                            report('click' + location.search);
                          if (event.isTrusted && event.target.id === 'frame-email' && document.activeElement === event.target)
                            report('click-email' + location.search);
                        });
                        addEventListener('input', () => {
                          if (location.search === '?local-new' && (parent.document.getElementById('wrapper-pan').value ||
                              [...parent.frames[1].document.querySelectorAll('input')].some(box => box.value)))
                            return report('wrong-frame');
                          report(field('pan') === '4242424242424242' && field('name') === 'Fixture Cardholder' &&
                            field('exp') === '08/29' && !field('cvv') && !field('email') ? 'filled' : 'edited');
                        });
                      }
                    </script>
                    """
                    : """
                    <!doctype html><meta charset="utf-8"><style>input{display:block;width:220px;height:24px}</style>
                    <iframe id="payment-frame" src="https://127.0.0.1:44996/payment" style="width:240px;height:150px"></iframe>
                    <form id="checkout">
                    <input id="full" autocomplete="shipping name">
                    <input id="mail" type="email" autocomplete="email">
                    <input id="phone" autocomplete="shipping tel-national">
                    <input id="street" autocomplete="shipping address-line1">
                    <input id="zip" autocomplete="shipping postal-code" value="typed">
                    <select id="country" autocomplete="shipping country">
                    <option value="">Choose…</option><option value="GB">United Kingdom</option></select>
                    <input id="billing" autocomplete="billing name">
                    <input id="hidden" style="opacity:0" autocomplete="email">
                    <input id="gone" style="position:absolute;left:-9999px" autocomplete="tel">
                    <div id="payment" style="display:flex"><style>#payment input{width:60px}</style>
                    <input id="cvv" type="tel" autocomplete="cc-csc" required>
                    <input id="pan" type="tel" autocomplete="cc-number" required>
                    <input id="expiry" autocomplete="cc-exp" required>
                    <input id="holder" autocomplete="cc-name" required>
                    <input id="marked" autocomplete="section-checkout billing cc-number" required>
                    <input id="retagged" autocomplete="shipping name" required>
                    </div>
                    </form>
                    <form><label for="first">First name</label><input id="first" autocomplete="off">
                    <label for="address">Email</label><input id="address" type="email">
                    <input id="other" name="friend_email"></form>
                    """;
                args.Response = core.Environment.CreateWebResourceResponse(
                    new MemoryStream(Encoding.UTF8.GetBytes(body)), 200, "OK", "Content-Type: text/html");
            };
            Check(SavedAddresses.Keep(app.DataPath, home), "Store a synthetic shipping address.");
            window.Activate();
            window.Navigate(origin + "/checkout");
            await WaitFor(page, "/checkout", token);
            await Idle(window, token);
            Check(await page.Execute("typeof searchSavedLogins === 'undefined' && typeof __searchLoginOffer === 'undefined'") == "true",
                "Only Search's isolated world has access to the contact bridge.");
            Check(await page.Execute("isSecureContext && location.protocol === 'https:'") == "true",
                "The payment-card checkout fixture runs in a secure top-level HTTPS document.");
            await Click("full");
            await Task.Delay(150, token);
            Check(Offer() == null, "Saving an address alone cannot enable offers.");
            prefs.FillsSavedAddresses = true;
            foreach (var field in new[] { "cvv", "pan", "expiry", "holder", "marked" })
            {
                await Click(field);
                await Task.Delay(100, token);
                Check(await page.Execute("document.activeElement.id") == JsonSerializer.Serialize(field) && Offer() == null,
                    "Payment fields never offer a saved address, including phone-shaped inputs and misleading contact hints.");
            }
            await Click("pan");
            var staleCard = await Poll(() => VisualChildren(page.View).OfType<Button>().SingleOrDefault(item =>
                AutomationProperties.GetName(item) == "Fill " + savedCard.Title), token,
                "A focused secure payment field offers the saved synthetic card.");
            await page.Execute("document.getElementById('pan').autocomplete = 'section-changed cc-number'");
            await ChooseCard(staleCard);
            Check(await page.Execute("document.getElementById('pan').value === ''") == "true",
                "Changing the focused payment field after the chooser appears blocks the stale card selection.");
            Check(cardApprovals == 1, $"The stale explicit selection reaches approved proof before rechecking fields (approvals: {cardApprovals}).");
            await page.Execute("document.getElementById('pan').autocomplete = 'cc-number'");
            await Click("pan");
            var cardOffer = await Poll(() => VisualChildren(page.View).OfType<Button>().SingleOrDefault(item =>
                AutomationProperties.GetName(item) == "Fill " + savedCard.Title), token,
                "A fresh payment click offers the card again.");
            await ChooseCard(cardOffer);
            Check(cardApprovals == 2, $"The synthetic proof callback approves each explicit card selection once (approvals: {cardApprovals}).");
            await WaitForDocumentCheck(page, "document.getElementById('pan').value === '4242424242424242' && " +
                "document.getElementById('holder').value === 'Fixture Cardholder' && " +
                "document.getElementById('expiry').value === '08/29' && document.getElementById('cvv').value === ''",
                "Explicit card selection fills only the number, name and expiry fields, never the security code.", token);

            // Exercise a new proof, independent of the preceding one-minute checkout grant.
            cardProof.Invalidate();
            window.Navigate(origin + "/checkout-frame");
            await WaitFor(page, "/checkout-frame", token);
            await page.Execute("document.getElementById('payment-frame').src = 'https://127.0.0.1:44998/payment'");
            await WaitForFrameLoaded(core, "https://127.0.0.1:44998", token);
            await ClickPaymentFrame();
            await Task.Delay(150, token);
            Check(CardOffer() == null, "A secure cross-origin frame without an approved payment origin gets no card offer.");
            await page.Execute($"document.getElementById('payment-frame').src = '{paymentOrigin}/payment'");
            await WaitForFrameLoaded(core, paymentOrigin, token);
            prefs.FillsSavedAddresses = false;
            await ClickPaymentFrame();
            await Task.Delay(150, token);
            Check(CardOffer() == null, "The disabled cards and addresses preference blocks payment-frame offers.");
            prefs.FillsSavedAddresses = true;
            await ClickPaymentFrame();
            var moved = await Poll(CardOffer, token, "A visible embedded checkout offers a card.");
            await page.Execute("document.getElementById('payment-frame').style.marginLeft='100px'");
            await ChooseCard(moved);
            await WaitForFrameDocumentCheck(core, paymentOrigin, "document.getElementById('frame-pan').value === ''",
                "A frame that moved after the picker opened does not receive card data.", token);
            Check(cardApprovals == 3, "The moved frame was rechecked after proof.");
            cardProof.Invalidate();
            await ClickPaymentFrame();
            var frameOffer = await Poll(CardOffer, token,
                "A trusted click in the explicitly permitted secure payment frame offers the synthetic card.");
            await ChooseCard(frameOffer);
            await WaitForFrameDocumentCheck(core, paymentOrigin, "document.getElementById('frame-pan').value === '4242424242424242' && " +
                "document.getElementById('frame-name').value === 'Fixture Cardholder' && " +
                "document.getElementById('frame-exp').value === '08/29' && document.getElementById('frame-cvv').value === ''",
                "The approved frame fill stays in that payment form and leaves its CVC empty.", token);
            Check(cardApprovals == 4, "The payment-frame card selection uses the explicit proof callback.");

            // Run SEARCH_SMOKE_CONTACT_FILL with WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS
            // containing --isolate-origins=https://pay.example.org to require a separate renderer.
            // Every response is intercepted above, including the unrelated negative control.
            cardProof.Invalidate();
            window.Navigate(merchant + "/provider-checkout");
            await WaitFor(page, "/provider-checkout", token);
            await WaitForDocumentCheck(page, $"window.fixtureStatus === '{unrelated}:ready'",
                "The unrelated HTTPS frame loaded in the intercepted checkout.", token);
            await ClickPaymentFrame(unrelated + ":click");
            await Task.Delay(200, token);
            Check(CardOffer() == null && cardApprovals == 4, "An unrelated provider cannot request card proof.");
            await page.Execute($"document.getElementById('payment-frame').src = '{provider}/payment'");
            await WaitForDocumentCheck(page, $"window.fixtureStatus === '{provider}:ready'",
                "The approved HTTPS provider loaded in the intercepted checkout.", token);
            var isolatedOrigins = Environment.GetEnvironmentVariable("WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS")?
                .Split(' ').Where(arg => arg.StartsWith("--isolate-origins=", StringComparison.Ordinal))
                .SelectMany(arg => arg["--isolate-origins=".Length..].Split(',')).ToArray() ?? [];
            var forceSeparate = isolatedOrigins.Contains(provider);
            if (forceSeparate)
                await Poll(() => page.TestPaymentProviderReady(provider + "/payment") ? page : null, token,
                    "The provider has its own verified DevTools session and isolated world.");
            var replaced = false;
            page.TestPaymentCardVerify = async (_, site, current) =>
            {
                cardApprovals++;
                if (site.Origin != merchant || !current()) return false;
                if (!replaced)
                {
                    await page.Execute($"document.getElementById('payment-frame').src = '{provider}/payment?replacement'");
                    await WaitForDocumentCheck(page, $"window.fixtureStatus === '{provider}:ready?replacement'",
                        "The provider document was replaced during verification.", token);
                    replaced = true;
                }
                return true;
            };
            await ClickPaymentFrame(provider + ":click");
            var prior = await Poll(CardOffer, token, "A trusted provider click offers the fixture card.");
            await ChooseCard(prior);
            Check(replaced && cardApprovals == 5 && await page.Execute($"window.fixtureStatus === '{provider}:ready?replacement'") == "true",
                "A same-origin replacement during proof gets no card data.");
            if (forceSeparate)
                await Poll(() => page.TestPaymentProviderReady(provider + "/payment?replacement") ? page : null, token,
                    "The replacement provider has a fresh isolated world.");
            await ClickPaymentFrame(provider + ":click?replacement");
            var fresh = await Poll(CardOffer, token, "A new trusted click offers the card in the replacement document.");
            await ChooseCard(fresh);
            await WaitForDocumentCheck(page, $"window.fixtureStatus === '{provider}:filled' && !document.getElementById('outside').value",
                "Only the selected provider gets the number, name and expiry. Its CVC and the merchant field stay empty.", token);
            Check(cardApprovals == 6, "The stale approval cannot grant a subsequent provider fill.");

            // Same approved leaf, first behind an unrelated host, then inside a
            // merchant checkout. Isolating both checkout and provider exercises
            // two nested renderer boundaries and their independent coordinates.
            cardProof.Invalidate();
            await page.Execute($"document.getElementById('payment-frame').src = '{unrelated}/wrapper?blocked'");
            await WaitForDocumentCheck(page, $"window.fixtureStatus === '{provider}:ready?blocked'",
                "The approved provider loaded under an unrelated ancestor.", token);
            await ClickPaymentFrame(provider + ":click?blocked");
            await Task.Delay(200, token);
            Check(CardOffer() == null && Offer() == null && cardApprovals == 6 &&
                !page.TestPaymentProviderReady(provider + "/payment?blocked"),
                "An unrelated ancestor blocks both the provider session and the card picker.");
            await page.Execute($"document.getElementById('payment-frame').src = '{checkout}/wrapper?nested'");
            await WaitForDocumentCheck(page, $"window.fixtureStatus === '{provider}:ready?nested'",
                "The nested checkout loaded the approved provider.", token);
            if (forceSeparate)
                await Poll(() => page.TestPaymentProviderReady(provider + "/payment?nested") ? page : null, token,
                    "The nested provider has its own verified isolated world.");
            if (isolatedOrigins.Contains(checkout))
                await Poll(() => page.TestPaymentProviderReady(checkout + "/wrapper?nested") ? page : null, token,
                    "The outer checkout has a separate verified session.");
            await ClickPaymentFrame(provider + ":click-email?nested", offsetX: 210, offsetY: 20);
            await Task.Delay(200, token);
            Check(CardOffer() == null && Offer() == null && cardApprovals == 6,
                "Even an approved nested provider cannot request a saved email address.");
            await ClickPaymentFrame(provider + ":click?nested");
            var nested = await Poll(CardOffer, token, "A trusted click inside a nested checkout offers the card.");
            await page.Execute("document.getElementById('payment-frame').style.marginLeft='100px'");
            await ChooseCard(nested);
            Check(cardApprovals == 7 && await page.Execute($"window.fixtureStatus === '{provider}:ready?nested'") == "true",
                "Moving the outer checkout invalidates the inner provider's selection after proof.");
            await page.Execute("window.fixtureClick = ''");
            await ClickPaymentFrame(provider + ":click?nested");
            await ChooseCard(await Poll(CardOffer, token, "A fresh click can select the repositioned nested provider."));
            await WaitForDocumentCheck(page, $"window.fixtureStatus === '{provider}:filled' && !document.getElementById('outside').value",
                "Nested fill reaches only the approved provider and leaves its CVC empty.", token);
            Check(cardApprovals == 8, "An invalidated nested selection cannot grant a later fill.");

            // Same-origin children of the isolated provider have their own
            // execution contexts, but no separate DevTools target or session.
            cardProof.Invalidate();
            await page.Execute($"document.getElementById('payment-frame').src = '{provider}/wrapper?opaque'");
            await WaitForDocumentCheck(page, "window.fixtureStatus === 'null:ready?opaque'",
                "The sandboxed frame has an opaque origin despite its approved URL.", token);
            await ClickPaymentFrame("null:click?opaque");
            await Task.Delay(200, token);
            Check(CardOffer() == null && Offer() == null && cardApprovals == 8 &&
                !page.TestPaymentProviderReady(provider + "/wrapper?opaque", provider + "/payment?opaque"),
                "An opaque checkout frame cannot offer a card or request proof.");
            await page.Execute($"document.getElementById('payment-frame').src = '{provider}/wrapper?local'");
            await WaitForDocumentCheck(page, $"window.fixtureStatus === '{provider}:ready?local'",
                "The provider loaded a child on its own origin.", token);
            if (forceSeparate)
                await Poll(() => LocalReady("local") && LocalReady("sibling") ? page : null, token,
                    "Both local children have distinct verified worlds in the same remote session.");
            page.TestPaymentCardVerify = async (_, site, current) =>
            {
                if (site.Origin != merchant || !current()) return false;
                if (++cardApprovals == 9)
                {
                    await page.Execute($"document.getElementById('payment-frame').contentWindow.postMessage('replace-child', '{provider}')");
                    await WaitForDocumentCheck(page, $"window.fixtureStatus === '{provider}:ready?local-new'",
                        "Only the provider's local child navigated during proof.", token);
                }
                return true;
            };
            await ClickPaymentFrame(provider + ":click?local");
            await ChooseCard(await Poll(CardOffer, token, "A trusted click in the provider's local child offers a card."));
            Check(cardApprovals == 9 && await page.Execute($"window.fixtureStatus === '{provider}:ready?local-new'") == "true",
                "Replacing a local child during verification invalidates its card selection.");
            if (forceSeparate)
                await Poll(() => LocalReady("local-new") && !LocalReady("local") && LocalReady("sibling") ? page : null, token,
                    "The replacement child has a fresh isolated world alongside its sibling.");
            await ClickPaymentFrame(provider + ":click?local-new");
            await ChooseCard(await Poll(CardOffer, token, "The new local document needs a fresh click and selection."));
            await WaitForDocumentCheck(page, $"window.fixtureStatus === '{provider}:filled' && !document.getElementById('outside').value",
                "Only the selected local child is filled. The merchant, wrapper, sibling, email and CVC stay empty.", token);
            Check(cardApprovals == 10, "A replaced local child cannot reuse its stale approval.");

            // Same-site frames don't exercise the provider allowlist. Use the same
            // intercepted HTML on an approved, cross-site origin with no provider SDK.
            cardProof.Invalidate();
            await page.Execute($"document.getElementById('payment-frame').src = '{crossSite}/payment?fixture'");
            await WaitForDocumentCheck(page, $"window.fixtureStatus === '{crossSite}:ready?fixture'",
                "The cross-site payment fixture loaded.", token);
            Check(interceptedProvider, "Only the locally served checkout fixture can receive test data.");
            await Poll(() => page.TestPaymentProviderReady(crossSite + "/payment?fixture") ? page : null, token,
                "The cross-site renderer must finish binding its isolated world before the first click.");
            await ClickPaymentFrame(crossSite + ":click?fixture");
            await ChooseCard(await Poll(CardOffer, token, "An approved cross-site provider can offer saved cards."));
            await WaitForDocumentCheck(page, $"window.fixtureStatus === '{crossSite}:filled' && !document.getElementById('outside').value",
                "The approved provider receives the selected fields without a security code or merchant fill.", token);
            Check(cardApprovals == 11, "The cross-site selection verifies the merchant before filling.");

            bool LocalReady(string query) => page.TestPaymentProviderReady(provider + "/wrapper?local", provider + "/payment?" + query);

            // Verify address isolation on a fresh form with no values from the card test.
            window.Navigate(origin + "/checkout-address");
            await WaitFor(page, "/checkout-address", token);
            await page.Execute("""
                document.getElementById('checkout').addEventListener('input', event => {
                    if (event.target.id === 'full') {
                        document.getElementById('retagged').autocomplete = 'cc-name';
                    }
                });
                """);
            await Click("other");
            await Task.Delay(150, token);
            Check(Offer() == null, "A friend's email never receives the contact offer.");
            await Click("full");
            Check(await page.Execute("document.activeElement.id") == "\"full\"", "Trusted click focused the name input.");
            var stale = await Poll(Offer, token, "A shipping name offers the saved address.");
            await page.Execute("document.getElementById('full').replaceWith(document.getElementById('full').cloneNode())");
            stale.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Task.Delay(100, token);
            Check(await page.Execute("document.getElementById('mail').value === ''") == "true", "No fill after a field swap.");
            await Click("full");
            (await Poll(Offer, token, "Replacement requires a fresh click.")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForDocumentCheck(page, """
                (() => {
                    const value = id => document.getElementById(id).value;
                    return value('full') === 'Ada Lovelace' && value('mail') === 'ada@example.test' &&
                        value('phone') === '20 7946 0000' && value('street') === "12 St James's Square" &&
                        value('zip') === 'typed' && value('country') === 'GB' &&
                        ['billing','gone','hidden','first','address'].every(id => value(id) === '');
                })()
                """, "Shipping fills empty visible fields and leaves billing, typed and unrelated values alone.", token);
            Check(await page.Execute("""
                document.getElementById('retagged').autocomplete === 'cc-name' &&
                [...document.querySelectorAll('#payment input')].every(box => box.validity.valueMissing)
                """) == "true", "No address detail reaches payment boxes, even when a page changes one during a fill.");
            await Click("first");
            (await Poll(Offer, token, "Labels identify related fields with autocomplete off."))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForDocumentCheck(page, """
                document.getElementById('first').value === 'Ada' &&
                document.getElementById('address').value === 'ada@example.test' &&
                document.getElementById('other').value === ''
                """, "Label-based fill stays within the form.", token);
            await page.Execute("document.getElementById('mail').value = ''");
            Check(SavedAddresses.Keep(app.DataPath, office), "Store a second address.");
            await Click("mail");
            var work = await Poll(() => VisualChildren(page.View).OfType<Button>().SingleOrDefault(item =>
                AutomationProperties.GetName(item) == "Fill saved address" &&
                VisualChildren(item).OfType<TextBlock>().Any(label => label.Text == "ada@engines.test")),
                token, "A second email is selectable.");
            window.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window)!,
                Environment.TickCount, Key.LeftShift) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            foreach (var type in new[] { "rawKeyDown", "keyUp" })
                await core.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", JsonSerializer.Serialize(
                    new { type, key = "Shift", code = "ShiftLeft", windowsVirtualKeyCode = 16 })).WaitAsync(token);
            await Idle(window, token);
            Check(work.IsVisible, "Pressing Shift keeps the contact picker open for a single-field fill.");
            work.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForDocumentCheck(page, "document.getElementById('mail').value === 'ada@engines.test'",
                "The second email fills from its own offer.", token);
            SavedAddresses.Remove(app.DataPath, office.Id);
            await Click("billing");
            var removed = await Poll(Offer, token, "An explicit billing click gets its own offer.");
            SavedAddresses.Remove(app.DataPath, home.Id);
            removed.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Task.Delay(100, token);
            Check(await page.Execute("document.getElementById('billing').value === ''") == "true",
                "Deleting an address also invalidates an open offer.");

            Check(SavedAddresses.Keep(app.DataPath, savedAddress), "Saved a synthetic billing address.");
            await Click("billing");
            var firstOffer = await Poll(Offer, token, "A saved address is available without a contact card.");
            prefs.FillsSavedAddresses = false;
            prefs.FillsSavedAddresses = true;
            firstOffer.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Task.Delay(100, token);
            Check(await page.Execute("document.getElementById('billing').value === ''") == "true",
                "Re-enabling the address book never revives a stale offer.");
            await Click("billing");
            (await Poll(Offer, token, "A new click offers the saved billing address."))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForDocumentCheck(page, """
                document.getElementById('billing').value === 'Fixture Person' &&
                document.getElementById('full').value === 'Ada Lovelace' &&
                document.getElementById('mail').value === 'ada@engines.test'
                """, "Saved billing details do not overwrite existing shipping details.", token);

            // Reuse the enabled preference and populated test vault. Only the
            // browsing mode changes, and both inputs must really receive focus.
            prefs.PrivateTabsInSeparateWindow = false;
            var privatePage = window.GetPage(window.OpenTab(Address.Blank, isPrivate: true));
            await privatePage.StartAsync().WaitAsync(token);
            var privateCore = privatePage.Core!;
            Check(privateCore.Profile.IsInPrivateModeEnabled, "Checkout privacy requires an InPrivate controller.");
            privatePage.TestPaymentCardStore = cardStore;
            privatePage.TestPaymentCardProof = cardProof;
            privatePage.TestPaymentCardVerify = page.TestPaymentCardVerify;
            privateCore.AddWebResourceRequestedFilter(origin + "/*", CoreWebView2WebResourceContext.All,
                CoreWebView2WebResourceRequestSourceKinds.All);
            privateCore.WebResourceRequested += (_, args) =>
                args.Response = privateCore.Environment.CreateWebResourceResponse(new MemoryStream(
                    """
                    <!doctype html><style>body{padding:40px}input{display:block;width:240px;height:40px}</style>
                    <form><input id="pan" autocomplete="cc-number"><input id="billing" autocomplete="billing name"></form>
                    <script>
                    addEventListener('click', event => { if (event.isTrusted) window.clicked = event.target.id; });
                    requestAnimationFrame(() => requestAnimationFrame(() => window.painted = true));
                    </script>
                    """u8.ToArray()),
                    200, "OK", "Content-Type: text/html");
            window.Navigate(origin + "/private-checkout");
            await WaitFor(privatePage, "/private-checkout", token);
            privatePage.FocusPage();
            await Idle(window, token);
            await WaitForDocumentCheck(privatePage, "window.painted && document.hasFocus() && innerWidth > 400",
                "The InPrivate checkout received focus and a viewport.", token);
            foreach (var field in new[] { "pan", "billing" })
            {
                await Click(field, privatePage);
                await WaitForDocumentCheck(privatePage, $"window.clicked === '{field}' && document.activeElement.id === '{field}'",
                    "The private checkout click did not focus " + field + ". State " +
                    await privatePage.Execute("[window.clicked, document.activeElement.id, innerWidth, innerHeight, document.elementFromPoint(54, 54)?.id]"), token);
                await Task.Delay(150, token);
                Check(!VisualChildren(privatePage.View).OfType<Button>().Any(item =>
                        AutomationProperties.GetName(item) == "Fill " + savedCard.Title ||
                        AutomationProperties.GetName(item) == "Fill saved address"),
                    "Private checkout hides saved cards and addresses on " + field);
            }

            Button? Offer() => VisualChildren(page.View).OfType<Button>().SingleOrDefault(item =>
                AutomationProperties.GetName(item) == "Fill saved address");
            Button? CardOffer() => VisualChildren(page.View).OfType<Button>().SingleOrDefault(item =>
                AutomationProperties.GetName(item) == "Fill " + savedCard.Title);
            async Task ChooseCard(Button offer)
            {
                // Task.Delay can resume a tick before the production guard's
                // deadline. Measure with the same clock, then wait for the full
                // proof and field recheck before clicking or changing a form.
                var start = Environment.TickCount64;
                while (Environment.TickCount64 - start < TabPage.MinimumPaymentOfferAge)
                    await Task.Delay(25, token);
                Check(window.IsActive && offer.IsVisible && offer == CardOffer() && !page.TestPaymentFillPending,
                    "The selection still belongs to the active checkout and its visible card offer.");
                offer.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Poll(() => !page.TestPaymentFillPending ? page : null, token, "The card proof and field checks completed.");
            }
            async Task ClickPaymentFrame(string? expectedClick = null, double offsetX = 40, double offsetY = 53)
            {
                await Idle(window, token);
                Check(window.IsActive && !page.TestPaymentFillPending, "The checkout is active before the frame click.");
                using var rect = JsonDocument.Parse((await page.Execute(
                    "document.getElementById('payment-frame').getBoundingClientRect().toJSON()"))!);
                var x = rect.RootElement.GetProperty("left").GetDouble() + offsetX;
                var y = rect.RootElement.GetProperty("top").GetDouble() + offsetY;
                await core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent",
                    JsonSerializer.Serialize(new { type = "mouseMoved", x, y })).WaitAsync(token);
                foreach (var (type, buttons) in new[] { ("mousePressed", 1), ("mouseReleased", 0) })
                    await core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent",
                        JsonSerializer.Serialize(new { type, button = "left", buttons, x, y, clickCount = 1 })).WaitAsync(token);
                if (expectedClick != null)
                    await WaitForDocumentCheck(page, $"window.fixtureClick === '{expectedClick}'",
                        "A trusted click reached and focused the intended payment field in " + expectedClick, token);
            }
            async Task Click(string field, TabPage? target = null)
            {
                target ??= page;
                using var rect = JsonDocument.Parse((await target.Execute(
                    $"document.getElementById('{field}').getBoundingClientRect().toJSON()"))!);
                var x = rect.RootElement.GetProperty("left").GetDouble() + rect.RootElement.GetProperty("width").GetDouble() / 2;
                var y = rect.RootElement.GetProperty("top").GetDouble() + rect.RootElement.GetProperty("height").GetDouble() / 2;
                await target.Core!.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent",
                    JsonSerializer.Serialize(new { type = "mouseMoved", x, y })).WaitAsync(token);
                foreach (var (type, buttons) in new[] { ("mousePressed", 1), ("mouseReleased", 0) })
                    await target.Core!.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent",
                        JsonSerializer.Serialize(new { type, button = "left", buttons, x, y, clickCount = 1 })).WaitAsync(token);
            }
        }

        finally
        {
            window.CloseRequested();
            (prefs.FillsPasswords, prefs.FillsSavedAddresses, prefs.PrivateTabsInSeparateWindow) = before;
            SavedAddresses.Remove(app.DataPath, home.Id);
            SavedAddresses.Remove(app.DataPath, office.Id);
            SavedAddresses.Remove(app.DataPath, savedAddress.Id);
            if (Directory.Exists(cardDirectory)) Directory.Delete(cardDirectory, recursive: true);
        }
    }

    private static async Task WaitForFrameLoaded(CoreWebView2 core, string frameOrigin, CancellationToken token)
    {
        for (var attempt = 0; attempt < 80; attempt++)
        {
            using var tree = JsonDocument.Parse(await core.CallDevToolsProtocolMethodAsync("Page.getFrameTree", "{}").WaitAsync(token));
            if (Find(tree.RootElement.GetProperty("frameTree")) is { } frame &&
                frame.GetProperty("url").GetString()?.StartsWith(frameOrigin + "/payment", StringComparison.Ordinal) == true)
                return;
            await Task.Delay(50, token);
        }
        Check(false, $"The loopback fixture frame loaded at {frameOrigin}.");

        static JsonElement? Find(JsonElement node)
        {
            var frame = node.GetProperty("frame");
            if (node.TryGetProperty("childFrames", out var children))
                foreach (var child in children.EnumerateArray())
                {
                    var found = Find(child);
                    if (found != null) return found;
                }
            return frame.GetProperty("url").GetString()?.Contains("/payment", StringComparison.Ordinal) == true
                ? frame : null;
        }
    }

    private static async Task WaitForFrameDocumentCheck(CoreWebView2 core, string frameOrigin, string expression,
        string message, CancellationToken token)
    {
        for (var attempt = 0; attempt < 80; attempt++)
        {
            using var tree = JsonDocument.Parse(await core.CallDevToolsProtocolMethodAsync("Page.getFrameTree", "{}").WaitAsync(token));
            var frame = tree.RootElement.GetProperty("frameTree").GetProperty("childFrames").EnumerateArray()
                .Select(item => item.GetProperty("frame")).SingleOrDefault(item =>
                    item.GetProperty("url").GetString()?.StartsWith(frameOrigin + "/payment", StringComparison.Ordinal) == true);
            if (frame.ValueKind == JsonValueKind.Undefined)
            {
                await Task.Delay(50, token);
                continue;
            }
            using var world = JsonDocument.Parse(await core.CallDevToolsProtocolMethodAsync("Page.createIsolatedWorld",
                JsonSerializer.Serialize(new { frameId = frame.GetProperty("id").GetString(), worldName = "Card smoke assertion" })).WaitAsync(token));
            var contextId = world.RootElement.GetProperty("executionContextId").GetInt32();
            using var result = JsonDocument.Parse(await core.CallDevToolsProtocolMethodAsync("Runtime.evaluate",
                JsonSerializer.Serialize(new { expression, contextId, returnByValue = true })).WaitAsync(token));
            if (result.RootElement.GetProperty("result").TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.True)
            {
                Check(true, message);
                return;
            }
            await Task.Delay(50, token);
        }
        Check(false, message);
    }
}
