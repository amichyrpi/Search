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
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        token = limit.Token;
        const string origin = "https://127.0.0.1:44996";
        var file = Path.Combine(app.DataPath, "Contact.dat");
        Check(app.IsTest && !File.Exists(file), "Contact checks require a fresh disposable profile.");
        var prefs = app.Prefs;
        var savedAddress = new SavedAddress { Name = "Fixture Person", Email = "fixture@example.test", Street = "10 Example Lane" };
        var before = (prefs.FillsContacts, prefs.FillsPasswords, prefs.FillsSavedAddresses);
        var space = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N") };
        var window = app.OpenWindow(new WindowSession { Width = 900, Height = 680, SpaceId = space.Id, Spaces = [space] }, show: false);
        window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -30000;
        window.Show();
        try
        {
            prefs.FillsContacts = prefs.FillsPasswords = prefs.FillsSavedAddresses = false;
            var tab = window.Active!;
            var page = window.GetPage(tab);
            await page.StartAsync().WaitAsync(token);
            var core = page.Core!;
            core.AddWebResourceRequestedFilter(origin + "/*", CoreWebView2WebResourceContext.All,
                CoreWebView2WebResourceRequestSourceKinds.All);
            core.WebResourceRequested += (_, args) =>
            {
                const string body = """
                    <!doctype html><meta charset="utf-8"><style>input{display:block;width:220px;height:24px}</style>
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
                    </form>
                    <form><label for="first">First name</label><input id="first" autocomplete="off">
                    <label for="address">Email</label><input id="address" type="email">
                    <input id="other" name="friend_email"></form>
                    """;
                args.Response = core.Environment.CreateWebResourceResponse(
                    new MemoryStream(Encoding.UTF8.GetBytes(body)), 200, "OK", "Content-Type: text/html");
            };
            var details = new Dictionary<string, string>
            {
                ["given-name"] = "Ada", ["family-name"] = "Lovelace", ["tel"] = "+44 20 7946 0000",
                ["address-line1"] = "12 St James's Square", ["email"] = "ada@example.test",
                ["postal-code"] = "SW1Y 4JH", ["country"] = "gb", ["country-name"] = "United Kingdom"
            };
            details["address-line2"] = "Flat 3";
            details["tel-label"] = "Mobile";
            details["email:1"] = "ada@engines.test";
            details["email-label:1"] = "Work";
            MeCard.Save(app.DataPath, details);
            var saved = MeCard.Read(app.DataPath);
            var emails = MeCard.Offers(saved, "email").ToArray();
            Check(emails.Select(o => o.Title).SequenceEqual(["ada@example.test", "ada@engines.test"]) &&
                emails[1].Detail == "Ada Lovelace · Work" && emails[1].Values["postal-code"] == "SW1Y 4JH" &&
                !emails[1].Values.ContainsKey("organization") && !emails[1].Values.ContainsValue("ada@example.test") &&
                !emails[1].Values.ContainsValue("Work"), "Each offer carries only the chosen values, without labels.");
            Check(MeCard.Offers(saved, "tel").Single().Detail == "Ada Lovelace · Mobile" &&
                MeCard.Offers(saved, "tel-national").Single().Title == "20 7946 0000" &&
                MeCard.Offers(saved, "street-address").Single().Title == "12 St James's Square, Flat 3" &&
                MeCard.Offers(saved, "country").Single().Title == "United Kingdom" &&
                !MeCard.Offers([], "email").Any(), "Contact summaries follow the type of the focused box.");
            saved["address-line1:2"] = "A second address";
            Check(MeCard.Offers(saved, "name").Last().Values["address-line1"] == "A second address" &&
                !MeCard.Offers(saved, "name").Last().Values.ContainsKey("postal-code"),
                "Choosing another address never borrows missing fields from the first.");
            Check(MeCard.Read(app.DataPath)["email"] == details["email"] &&
                !Encoding.UTF8.GetString(File.ReadAllBytes(file)).Contains(details["email"]),
                "Windows account protection round trips the disposable card without plaintext.");
            window.Activate();
            window.Navigate(origin + "/checkout");
            await WaitFor(page, "/checkout", token);
            await Idle(window, token);
            Check(await page.Execute("typeof searchSavedLogins === 'undefined' && typeof __searchLoginOffer === 'undefined'") == "true",
                "Only Search's isolated world has access to the contact bridge.");
            await Click("full");
            await Task.Delay(150, token);
            Check(Offer() == null, "A stored card alone cannot enable contact offers.");
            prefs.FillsContacts = true;
            await Click("other");
            await Task.Delay(150, token);
            Check(Offer() == null, "A friend's email never receives the contact offer.");
            await Click("full");
            Check(await page.Execute("document.activeElement.id") == "\"full\"", "Trusted click focused the name input.");
            var stale = await Poll(Offer, token, "A shipping name offers your contact card.");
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
            await Click("first");
            (await Poll(Offer, token, "Labels identify related fields with autocomplete off."))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForDocumentCheck(page, """
                document.getElementById('first').value === 'Ada' &&
                document.getElementById('address').value === 'ada@example.test' &&
                document.getElementById('other').value === ''
                """, "Label-based fill stays within the form.", token);
            await page.Execute("document.getElementById('mail').value = ''");
            await Click("mail");
            var work = await Poll(() => VisualChildren(page.View).OfType<Button>().SingleOrDefault(item =>
                AutomationProperties.GetName(item) == "Fill contact details" &&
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
            await Click("billing");
            var removed = await Poll(Offer, token, "An explicit billing click gets its own offer.");
            MeCard.Save(app.DataPath, []);
            removed.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Task.Delay(100, token);
            Check(!File.Exists(file) && await page.Execute("document.getElementById('billing').value === ''") == "true",
                "Deleting a card also invalidates an open offer.");

            prefs.FillsContacts = false;
            prefs.FillsSavedAddresses = true;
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

            Button? Offer() => VisualChildren(page.View).OfType<Button>().SingleOrDefault(item =>
                AutomationProperties.GetName(item) == "Fill contact details");
            async Task Click(string field)
            {
                using var rect = JsonDocument.Parse((await page.Execute(
                    $"document.getElementById('{field}').getBoundingClientRect().toJSON()"))!);
                var x = rect.RootElement.GetProperty("left").GetDouble() + 6;
                var y = rect.RootElement.GetProperty("top").GetDouble() + 6;
                foreach (var (type, buttons) in new[] { ("mousePressed", 1), ("mouseReleased", 0) })
                    await core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent",
                        JsonSerializer.Serialize(new { type, button = "left", buttons, x, y, clickCount = 1 })).WaitAsync(token);
            }
        }
        finally
        {
            window.CloseRequested();
            (prefs.FillsContacts, prefs.FillsPasswords, prefs.FillsSavedAddresses) = before;
            MeCard.Save(app.DataPath, []);
            SavedAddresses.Remove(app.DataPath, savedAddress.Id);
        }
    }
}
