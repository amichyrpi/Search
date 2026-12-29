using System.Text;
using System.Text.Json;
using System.Windows.Automation;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseCardSave(App app, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(25));
        token = limit.Token;
        const string origin = "https://127.0.0.1:44997";
        const string form = """
            <!doctype html><meta charset="utf-8">
            <form method="post" action="/receipt">
                <input type="tel" autocomplete="cc-number" value="4242424242424242">
                <input autocomplete="cc-name" value="Synthetic Cardholder">
                <input autocomplete="cc-exp" value="08/99">
                <input autocomplete="cc-csc" value="123">
                <button id="submit" type="submit">Pay</button>
            </form>
            """;
        var previousSetting = app.Prefs.FillsSavedAddresses;
        var space = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N") };
        var window = app.OpenWindow(new WindowSession { Width = 900, Height = 680, SpaceId = space.Id, Spaces = [space] }, show: false);
        window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -30000;
        window.Show();
        try
        {
            var approvals = 0;
            var proved = false;
            var store = new SavedCards(Path.Combine(app.DataPath, "checkout-card-fixture"));
            var page = window.GetPage(window.Active!);
            page.TestCheckoutCards = store;
            page.TestCheckoutCardProof = new();
            page.TestCheckoutCardVerification = () => { approvals++; return Task.FromResult(proved); };
            app.Prefs.FillsSavedAddresses = true;
            await page.StartAsync().WaitAsync(token);
            var core = page.Core!;
            var readySignals = 0;
            var submitSignals = 0;
            core.GetDevToolsProtocolEventReceiver("Runtime.bindingCalled").DevToolsProtocolEventReceived += (_, args) =>
            {
                using var notification = JsonDocument.Parse(args.ParameterObjectAsJson);
                var call = notification.RootElement;
                if (call.GetProperty("name").GetString() != "__searchCheckoutCard") return;
                if (call.GetProperty("payload").GetString() == "ready") readySignals++;
                else submitSignals++;
            };
            core.AddWebResourceRequestedFilter(origin + "/*", CoreWebView2WebResourceContext.All,
                CoreWebView2WebResourceRequestSourceKinds.All);
            core.WebResourceRequested += (_, args) =>
            {
                var html = args.Request.Method == "POST" ? "<!doctype html><title>Fixture receipt</title>" : form;
                args.Response = core.Environment.CreateWebResourceResponse(new MemoryStream(Encoding.UTF8.GetBytes(html)),
                    200, "OK", "Content-Type: text/html; charset=utf-8");
            };

            window.Activate();
            await VisitForm();
            Check(window.IsActive && readySignals == 1, "The active checkout document reports the isolated watcher is ready.");
            Check(await page.Execute("typeof __searchCheckoutCard === 'undefined'") == "true",
                "The checkout binding is not visible to the website.");
            await page.Execute("document.forms[0].dispatchEvent(new SubmitEvent('submit', { bubbles: true, submitter: document.querySelector('button') }))");
            Check(Offer() == null && store.List().Length == 0, "A synthetic submit event cannot offer or save a card.");

            await Type("cc-exp", "08/99");
            await page.Execute("document.querySelector('[autocomplete=cc-number]').dispatchEvent(new Event('input',{bubbles:true}))");
            await Submit();
            Check(Offer() == null && submitSignals == 0, "A real submit cannot offer a page-provided number with a fabricated edit.");
            await VisitForm();
            await EnterCard();
            await page.Execute("document.querySelector('[autocomplete=cc-number]').value = '5555555555554444'");
            await Submit();
            Check(Offer() == null && submitSignals == 0, "A number replaced by script after a trusted edit stays out of the save prompt.");
            await VisitForm();
            await EnterCard();
            await Submit();
            Check(submitSignals == 1, "One trusted card submission reached the isolated checkout binding.");
            var button = await Poll(Offer, token, "A trusted checkout POST offers to save its card after navigation.");
            Check(store.List().Length == 0 && approvals == 0, "Offering to save a card does not store it or request proof.");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Idle(window, token);
            Check(store.List().Length == 0 && approvals == 1, "Declining proof leaves the vault empty.");

            proved = true;
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Poll(() => store.List().SingleOrDefault(), token, "After explicit acceptance and proof the card is saved.");
            Check(Offer() == null && approvals == 2, "The prompt closes after saving the card.");
            var saved = store.List().Single();
            Check(saved.Brand == "Visa" && saved.LastFour == "4242" && saved.Expiry == new CardExpiry(8, 2099),
                "The saved card uses the same masked metadata as manually added cards.");

            await VisitForm();
            await EnterCard();
            await Submit();
            Check(Offer() == null && submitSignals == 2 && store.List().Length == 1 && approvals == 2,
                "The same brand, last four digits and expiry do not prompt again.");
            app.Prefs.FillsSavedAddresses = false;
            page.ApplyPreferences();
            await VisitForm();
            await EnterCard("5555555555554444");
            await Submit();
            await Idle(window, token);
            Check(Offer() == null && submitSignals == 2 && store.List().Length == 1,
                "Disabling saved contact details disables checkout-save prompts.");

            app.Prefs.FillsSavedAddresses = true;
            page.ApplyPreferences();
            await VisitForm();
            await EnterCard("5555555555554444");
            await Submit();
            var never = await Poll(() => VisualChildren(page.View).OfType<Button>().SingleOrDefault(item =>
                AutomationProperties.GetName(item) == "Never offer to save payment cards on this site"), token,
                "The checkout prompt can be dismissed permanently for the site.");
            never.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await VisitForm();
            await EnterCard("5555555555554444");
            await Submit();
            Check(Offer() == null && store.List().Length == 1 && submitSignals == 3,
                "Opting out for this site disables its save prompt even when saved contact details are on.");

            Button? Offer() => VisualChildren(page.View).OfType<Button>().SingleOrDefault(item =>
                AutomationProperties.GetName(item) == "Save this payment card");
            async Task VisitForm()
            {
                window.Navigate(origin + "/checkout");
                await WaitFor(page, "/checkout", token);
                await Idle(window, token);
            }
            async Task EnterCard(string number = "4242424242424242")
            {
                await Type("cc-number", number);
                await Type("cc-name", "Synthetic Cardholder");
                await Type("cc-exp", "08/99");
            }
            async Task Type(string field, string text)
            {
                await page.Execute($"(() => {{ const box = document.querySelector('[autocomplete={field}]'); box.value = ''; box.focus(); }})()");
                await core.CallDevToolsProtocolMethodAsync("Input.insertText", JsonSerializer.Serialize(new { text })).WaitAsync(token);
            }
            async Task Submit()
            {
                using var rect = JsonDocument.Parse((await page.Execute("document.querySelector('button').getBoundingClientRect().toJSON()"))!);
                var x = rect.RootElement.GetProperty("left").GetDouble() + 6;
                var y = rect.RootElement.GetProperty("top").GetDouble() + 6;
                foreach (var (type, buttons) in new[] { ("mousePressed", 1), ("mouseReleased", 0) })
                    await core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent",
                        JsonSerializer.Serialize(new { type, button = "left", buttons, x, y, clickCount = 1 })).WaitAsync(token);
                await WaitFor(page, "/receipt", token);
            }
        }
        finally
        {
            window.CloseRequested();
            app.Prefs.FillsSavedAddresses = previousSetting;
        }
    }
}
