using System.Text;
using System.Text.Json;
using System.Windows.Automation;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseSavedAddressRows(App app, CancellationToken token)
    {
        Check(app.IsTest && !File.Exists(Path.Combine(app.DataPath, "SavedAddresses.dat")),
            "Address rows require a fresh disposable profile.");
        var fixture = new SavedAddress
        {
            Name = "Fixture Person", Street = "10 Example Lane\nSuite 2", City = "Example City",
            PostalCode = "12345-6789", Country = "GB", Region = "Sample Region", Email = "fixture@example.test"
        };
        var postal = fixture.Offer("postal-code")!;
        Check(postal.Title == fixture.PostalCode && postal.Id == "saved-" + fixture.Id.ToString("D") &&
            fixture.Offer("street-address")?.Id == postal.Id && postal.Values["given-name"] == "Fixture" &&
            postal.Values["address-line1"] == "10 Example Lane" && postal.Values["address-line2"] == "Suite 2" &&
            postal.Values["country-name"].Length > 0 && fixture.Offer("tel") == null && new SavedAddress().IsEmpty,
            "Saved-address rows keep their identity across fields and omit missing details.");
        const string origin = "https://127.0.0.1:44997";
        var previous = app.Prefs.FillsSavedAddresses;
        var space = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N") };
        var window = app.OpenWindow(new WindowSession { Width = 1040, Height = 730, SpaceId = space.Id, Spaces = [space] }, show: false);
        window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -30000;
        window.Show();
        try
        {
            var page = window.GetPage(window.Active!);
            await page.StartAsync().WaitAsync(token);
            var core = page.Core!;
            var native = core.Profile.IsGeneralAutofillEnabled;
            core.AddWebResourceRequestedFilter(origin + "/*", CoreWebView2WebResourceContext.All,
                CoreWebView2WebResourceRequestSourceKinds.All);
            core.WebResourceRequested += (_, args) =>
            {
                const string body = """
                    <!doctype html><meta charset="utf-8"><style>input,textarea,select{width:180px;height:24px}</style>
                    <form id="ship">
                    <input id="zip" autocomplete="shipping postal-code" maxlength="5">
                    <input id="first" autocomplete="shipping given-name">
                    <input id="short" autocomplete="shipping name" maxlength="3">
                    <textarea id="street" autocomplete="shipping street-address"></textarea>
                    <input id="suite" autocomplete="shipping address-line2">
                    <input id="typed" autocomplete="shipping address-level2" value="Already typed">
                    <select id="country" autocomplete="shipping country">
                      <option value="FR">France</option><option value="GB">United Kingdom</option>
                    </select>
                    <select id="region" autocomplete="shipping address-level1">
                      <option value="Other">Other</option><option value="" selected>Choose</option>
                      <option value="Sample Region">Sample Region</option>
                    </select>
                    <input id="different" autocomplete="billing name">
                    <input id="other" autocomplete="shipping name" form="another">
                    <input id="switched" autocomplete="shipping name">
                    <input id="moved" autocomplete="shipping address-line1">
                    <input id="changed" autocomplete="shipping address-line1">
                    <fieldset disabled><input id="inactive" autocomplete="shipping name"></fieldset>
                    <input id="readonly" aria-readonly="true" autocomplete="shipping name">
                    <input id="mail" autocomplete="shipping email">
                    </form><form id="another"></form>
                    <script>
                      document.getElementById('zip').addEventListener('input', () => {
                        document.getElementById('switched').autocomplete = 'billing name';
                        document.getElementById('moved').setAttribute('form', 'another');
                        document.getElementById('changed').autocomplete = 'shipping address-level2';
                      });
                    </script>
                    """;
                args.Response = core.Environment.CreateWebResourceResponse(
                    new MemoryStream(Encoding.UTF8.GetBytes(body)), 200, "OK", "Content-Type: text/html; charset=utf-8");
            };
            Check(SavedAddresses.Keep(app.DataPath, fixture), "Save the synthetic address in the disposable profile.");
            app.Prefs.FillsSavedAddresses = true;
            window.Activate();
            window.Navigate(origin + "/address");
            await WaitFor(page, "/address", token);
            await Idle(window, token);
            Check(await page.Execute(CardCheckoutFixture) == "true",
                "Checkout fills revalidate field identities, skip hidden, gift and changed boxes, handle expiry shapes and leave the security code empty.");
            async Task<Button> PostalOffer()
            {
                using var rect = JsonDocument.Parse((await page.Execute("document.getElementById('zip').getBoundingClientRect().toJSON()"))!);
                var x = rect.RootElement.GetProperty("left").GetDouble() + 6;
                var y = rect.RootElement.GetProperty("top").GetDouble() + 6;
                foreach (var (type, buttons) in new[] { ("mousePressed", 1), ("mouseReleased", 0) })
                    await core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent",
                        JsonSerializer.Serialize(new { type, button = "left", buttons, x, y, clickCount = 1 })).WaitAsync(token);
                return await Poll(() => VisualChildren(page.View).OfType<Button>().SingleOrDefault(item =>
                    AutomationProperties.GetAutomationId(item) == postal.Id), token, "A postal code offers the saved address.");
            }
            var stale = await PostalOffer();
            await page.Execute("document.getElementById('zip').autocomplete = 'billing postal-code'");
            stale.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Idle(window, token);
            await Task.Delay(150, token);
            Check(await page.Execute("['zip','different','first'].every(id => document.getElementById(id).value === '')") == "true",
                "Changing the address section retires an open pick even when the field kind stays the same.");
            await page.Execute("document.getElementById('zip').autocomplete = 'shipping postal-code'");
            var offer = await PostalOffer();
            Check(VisualChildren(offer).OfType<TextBlock>().Any(label => label.Text == postal.Title) &&
                core.Profile.IsGeneralAutofillEnabled == native, "The selected address row leaves browser autofill alone.");
            offer.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForDocumentCheck(page, """
                (() => {
                  const value = id => document.getElementById(id).value;
                  return value('zip') === '12345' && value('first') === 'Fixture' &&
                    value('street') === '10 Example Lane\nSuite 2' && value('suite') === 'Suite 2' &&
                    value('typed') === 'Already typed' && value('country') === 'GB' && value('region') === 'Sample Region' &&
                    value('mail') === 'fixture@example.test' &&
                    ['short','different','other','switched','moved','changed','inactive','readonly'].every(id => value(id) === '');
                })()
                """, "An address pick respects form ownership, live field roles, shipping groups and short fields.", token);
        }
        finally
        {
            window.CloseRequested();
            app.Prefs.FillsSavedAddresses = previous;
            SavedAddresses.Remove(app.DataPath, fixture.Id);
        }
    }

    // Exercise the same checkout script in the synthetic page, with a stub for
    // the isolated world's trusted-click check. No real card or Hello prompt.
    private const string CardCheckoutFixture = """
        (() => {
          const form = document.createElement('form');
          form.innerHTML = `
            <input id="pan" autocomplete="cc-number">
            <input id="expires" autocomplete="cc-exp" placeholder="MM / YY">
            <input id="compact" autocomplete="cc-exp" maxlength="4">
            <input id="shortYear" autocomplete="cc-exp-year" maxlength="2">
            <input id="holder" autocomplete="cc-name" value="Already typed">
            <input id="relabel" autocomplete="cc-name">
            <input id="trap" autocomplete="cc-number" hidden>
            <input id="gift" aria-label="Gift card number">
            <input id="code" autocomplete="cc-csc">
            <select id="month" aria-label="Expiry month"><option value="">MM</option><option value="8">08</option></select>
            <select id="year" aria-label="Expiry year"><option value="">YYYY</option><option value="2029">2029</option></select>`;
          document.body.append(form);
          const box = id => form.querySelector('#' + id);
          const values = JSON.stringify({'cc-number':'4242424242424242','cc-exp-month':'08','cc-exp-year':'2029',
            'cc-name':'Sample Person','cc-csc':'never'});
          const key = 'contact:fixture';
          globalThis.searchSavedLogins = {cardTarget:id => id === key};
          const prepare =
        """ + TabPage.PreparePaymentCard + """
          ;
          try {
            box('code').focus();
            if (prepare(key)) return false;
            box('gift').focus();
            if (prepare(key)) return false;
            box('pan').focus();
            if (prepare('wrong') || !prepare(key) || searchPaymentPick.kinds(key).includes('cc-csc') ||
                searchPaymentPick.fill('wrong', values)) return false;
            box('pan').autocomplete = 'cc-name';
            if (searchPaymentPick.fill(key, values)) return false;
            box('pan').autocomplete = 'cc-number';
            if (!prepare(key)) return false;
            box('pan').addEventListener('input', () => box('relabel').autocomplete = 'email');
            return searchPaymentPick.fill(key, values) && box('pan').value === '4242424242424242' &&
              box('expires').value === '08 / 29' && box('compact').value === '0829' && box('shortYear').value === '29' &&
              box('month').value === '8' && box('year').value === '2029' && box('holder').value === 'Already typed' &&
              ['relabel','trap','gift','code'].every(id => box(id).value === '') && document.activeElement === box('code');
          } finally {
            form.remove();
            delete globalThis.searchSavedLogins;
            delete globalThis.searchPaymentPick;
          }
        })()
        """;
}
