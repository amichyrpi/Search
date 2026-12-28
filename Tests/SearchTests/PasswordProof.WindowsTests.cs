using System.Text;
using System.Text.Json;
using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal static partial class SmokeTest
{
    internal static async Task ExercisePasswordProof(App app, CancellationToken token)
    {
        Check(app.IsTest, "Password proof fixtures require Search's disposable test profile.");
        Check(TabPage.AccountListRoom(120, 150, 600) == (false, 436) &&
            TabPage.AccountListRoom(520, 550, 600) == (true, 506) &&
            TabPage.AccountListRoom(40, 70, 120) == (false, 140),
            "The field anchor picks the available side and preserves the minimum room.");
        const string origin = "https://127.0.0.1:44997";
        const string other = "https://127.0.0.1:44998";
        const string clear = "Array.from(document.querySelectorAll('input')).every(box => box.value === '')";
        const string filled = "document.querySelector('#name').value === 'synthetic-login' && " +
            "document.querySelector('#password').value === 'synthetic-password' && window.inputEvents === 0";
        const string secondFilled = "document.querySelector('#name').value === 'second-login' && " +
            "document.querySelector('#password').value === 'second-password' && window.inputEvents === 0";
        var saved = (app.Prefs.ProvePasswordFill, app.Prefs.PrivateTabsInSeparateWindow, app.Prefs.FillsPasswords);
        var liveHello = Environment.GetEnvironmentVariable("SEARCH_SMOKE_LIVE_HELLO") == "1";
        var space = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N") };
        var window = app.OpenWindow(new WindowSession { Width = 900, Height = 680, SpaceId = space.Id, Spaces = [space] }, show: false);
        window.ShowActivated = liveHello;
        window.ShowInTaskbar = liveHello;
        window.WindowStartupLocation = liveHello ? WindowStartupLocation.CenterScreen : WindowStartupLocation.Manual;
        if (!liveHello) window.Left = window.Top = -30000;
        window.Show();
        var protection = new PasswordManagerProtection();
        var store = new WindowsSavedLoginStore(Path.Combine(app.DataPath, "fill-" + Guid.NewGuid().ToString("N")),
            protection.Protect, protection.Unprotect);
        var proof = new PasswordProof();
        var prompts = 0;
        var grant = false;
        var nonGetRequests = 0;

        try
        {
            app.Prefs.ProvePasswordFill = true;
            var tab = window.Active!;
            var page = window.GetPage(tab);
            await page.StartAsync().WaitAsync(token);
            var core = page.Core!;
            Intercept(core);
            var site = SavedLoginSite.For(page.Profile, new Uri(origin), regular: true)!;
            store.Save(site, new("synthetic-login", "synthetic-password"));
            store.Save(site, new("second-login", "second-password"));
            var otherProfile = SavedLoginSite.For("other-profile", new Uri(origin), regular: true)!;
            store.Save(otherProfile, new("somebody-else", "separate-password"));
            await Open(page, origin, "/sign-in");
            Check(await page.Execute("typeof searchSavedLogins === 'undefined'") == "true",
                "The isolated password fill command is invisible to page scripts.");
            app.Prefs.FillsPasswords = false;
            Check(await Fill(page) == SavedLoginFillResult.Unavailable && prompts == 0 &&
                protection.SecretReads == 0 && await page.Execute(clear) == "true",
                "Disabling sign-in filling blocks account access before requesting verification.");
            app.Prefs.FillsPasswords = true;
            Check(await page.FillSavedLoginForSmoke(proof, store, SelectFirst, () =>
            {
                app.Prefs.FillsPasswords = false;
                app.Prefs.FillsPasswords = true;
                return Task.FromResult(true);
            }) == SavedLoginFillResult.SiteChanged && protection.SecretReads == 0 && await page.Execute(clear) == "true",
                "Turning filling off and back on invalidates pending account approval.");
            Check(await page.FillSavedLoginForSmoke(proof, store, (target, accounts) =>
            {
                Check(target == site && accounts.Select(row => row.UserName).SequenceEqual(new[] { "second-login", "synthetic-login" }),
                    "The chooser receives only the named accounts at this profile and origin.");
                return null;
            }, () => throw new InvalidOperationException("Cancellation requested proof.")) == SavedLoginFillResult.Cancelled &&
                protection.SecretReads == 0 && await page.Execute(clear) == "true",
                "Cancelling the account choice keeps the page empty and never opens a password.");
            Check(await Fill(page) == SavedLoginFillResult.VerificationFailed && prompts == 1 && protection.SecretReads == 0 &&
                await page.Execute(clear) == "true", "Denied proof leaves fields empty and never opens the saved login.");

            grant = true;
            Check(await Fill(page) == SavedLoginFillResult.Filled && prompts == 2 &&
                await page.Execute(filled) == "true", "Successful proof fills only the synthetic login into the selected form.");
            await Open(page, origin, "/again");
            Check(await page.FillSavedLoginForSmoke(proof, store, PickSecond, Verify).WaitAsync(token) ==
                SavedLoginFillResult.Filled && prompts == 2 &&
                await page.Execute(secondFilled) == "true",
                "A later fill uses the newly selected account even when it reuses proof in this window.");

            foreach (var path in new[] { "/get", "/foreign-action", "/submit-override", "/blank", "/read-only", "/unfocused", "/frame" })
            {
                await Open(page, origin, path);
                var rejected = await Fill(page);
                var empty = await page.Execute(clear) == "true";
                Check(rejected == SavedLoginFillResult.FieldsChanged && empty,
                    $"Search rejects {path} without filling fields (result {rejected}, empty {empty}).");
            }

            await Open(page, origin, "/masked-code");
            var beforeCode = protection.SecretReads;
            await page.Execute("document.getElementById('password').setAttribute('aria-label', 'SMS code')");
            Check(await Fill(page) == SavedLoginFillResult.FieldsChanged && protection.SecretReads == beforeCode &&
                await page.Execute(clear) == "true", "Even a masked SMS code marked current-password cannot receive a saved login.");

            await Open(page, origin, "/occupied");
            var reads = protection.SecretReads;
            Check(await Fill(page) == SavedLoginFillResult.FieldsChanged && protection.SecretReads == reads &&
                await page.Execute("document.querySelector('#password').value === 'synthetic-existing'") == "true",
                "A nonempty password field is left alone without opening the saved login.");

            await Open(page, other, "/sign-in");
            Check(await Fill(page) == SavedLoginFillResult.Unavailable && await page.Execute(clear) == "true",
                "The same host on another port cannot receive a saved login.");
            await Open(page, "http://127.0.0.1:44997", "/insecure");
            Check(await Fill(page) == SavedLoginFillResult.SiteChanged, "An HTTP page cannot initiate a saved login fill.");

            proof.Invalidate();
            await Open(page, origin, "/pending");
            var startedProof = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var pendingProof = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pendingFill = page.FillSavedLoginForSmoke(proof, store, SelectFirst, () =>
            {
                startedProof.TrySetResult();
                return pendingProof.Task;
            });
            await startedProof.Task.WaitAsync(token);
            await Open(page, origin, "/replaced");
            pendingProof.SetResult(true);
            Check(await pendingFill.WaitAsync(token) == SavedLoginFillResult.SiteChanged && await page.Execute(clear) == "true",
                "Navigating while consent is pending cancels the fill even at the same origin.");

            await Open(page, origin, "/stale-account");
            var selected = store.List(site).Single(row => row.UserName == "second-login");
            reads = protection.SecretReads;
            var stale = await page.FillSavedLoginForSmoke(proof, store, (_, _) => selected, () =>
            {
                Check(store.Remove(selected) &&
                    store.Save(site, new("second-login", "new-second-password")) == SavedPasswordWriteResult.Saved,
                    "The selected account is removed and a new one with the same username is added during consent.");
                return Task.FromResult(true);
            }).WaitAsync(token);
            Check(stale == SavedLoginFillResult.Unavailable && protection.SecretReads == reads && await page.Execute(clear) == "true",
                "A stale choice never reads or fills the replacement account or the other login.");
            proof.Invalidate();

            await Open(page, origin, "/changed-form");
            var result = await page.FillSavedLoginForSmoke(proof, store, SelectFirst, async () =>
            {
                await page.Execute("const field = document.querySelector('#password'); field.replaceWith(field.cloneNode());");
                await page.Execute("document.querySelector('#password').focus()");
                return true;
            }).WaitAsync(token);
            Check(result == SavedLoginFillResult.FieldsChanged && await page.Execute(clear) == "true",
                "Successful verification cannot fill a replacement password element.");

            app.Prefs.ProvePasswordFill = false;
            await Open(page, origin, "/proof-off");
            Check(await Fill(page) == SavedLoginFillResult.Filled && prompts == 2 && await page.Execute(filled) == "true",
                "The explicit fill uses no verification prompt when proof is off.");

            page.TestOfferStore = store;
            window.Activate();
            await Open(page, origin, "/inline");
            Check(await page.Execute("typeof __searchLoginOffer === 'undefined'") == "true" && Offers() == null,
                "Focusing a field by script never displays native account names.");
            reads = protection.SecretReads;
            await ClickField("name");
            var menu = await Poll(Offers, token, "A click on a sign-in name offers saved accounts.");
            Check(VisualChildren(menu).OfType<Button>().Count() == 2 && protection.SecretReads == reads &&
                await page.Execute(clear) == "true", "The login menu offers two matching accounts without opening a password.");
            await page.Execute("document.querySelector('#password').replaceWith(document.querySelector('#password').cloneNode())");
            Pick(menu);
            await Task.Delay(150, token);
            Check(protection.SecretReads == reads && await page.Execute(clear) == "true",
                "Replacing a field before a native choice invalidates the inline offer.");
            await ClickField("password");
            Pick(await Poll(Offers, token, "A password click reopens the picker."));
            for (var n = 0; n < 100 && await page.Execute(filled) != "true"; n++) await Task.Delay(20, token);
            Check(await page.Execute(filled) == "true" && Offers() == null, "A native account choice fills once without submitting.");
            await Open(page, origin, "/inline-keys");
            await ClickField("name");
            var keyed = await Poll(Offers, token, "A new login offers accounts for keyboard navigation.");
            bool Press(Key key)
            {
                var e = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window)!,
                    Environment.TickCount, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
                window.RaiseEvent(e);
                return e.Handled;
            }
            Check(!Press(Key.Up) && Press(Key.Down) && Press(Key.Up) && !Press(Key.Up),
                "Up starts with the page and moves the highlight from the first account back to the field.");
            Check(Press(Key.Down) && Press(Key.Down) && Press(Key.Down),
                "Down stops at the last matching account.");
            async Task Type(string text) => await core.CallDevToolsProtocolMethodAsync("Input.insertText",
                JsonSerializer.Serialize(new { text })).WaitAsync(token);
            await Type("SÝN");
            await Poll(() => keyed.IsVisible && VisualChildren(keyed).OfType<Button>().Count() == 1 ? keyed : null,
                token, "A prefix match ignores case and accents.");
            Check(Press(Key.Enter), "Return picks the account that stayed highlighted when the list narrowed.");
            const string chosen = "document.querySelector('#name').value === 'synthetic-login' && " +
                "document.querySelector('#password').value === 'synthetic-password'";
            for (var n = 0; n < 100 && await page.Execute(chosen) != "true"; n++) await Task.Delay(20, token);
            Check(await page.Execute(chosen) == "true" && Offers() == null,
                "The typed query is completed with the chosen login, without a submission.");
            await Open(page, origin, "/inline-narrow");
            await ClickField("name");
            var narrow = await Poll(Offers, token, "Another picker opens.");
            await Type("THÉ");
            await Poll(() => !narrow.IsVisible ? narrow : null, token, "A mid-name substring does not keep the list visible.");
            await page.Execute("document.querySelector('#name').select()");
            await Type("synt");
            await Poll(() => narrow.IsVisible && VisualChildren(narrow).OfType<Button>().Count() == 1 ? narrow : null,
                token, "Correcting a query restores matching rows.");
            reads = protection.SecretReads;
            await page.Execute("document.querySelector('#name').value = 'changed-by-page'");
            Pick(narrow);
            await Task.Delay(150, token);
            Check(protection.SecretReads == reads && await page.Execute("document.querySelector('#password').value") == "\"\"",
                "A script changing typed text invalidates the choice before a secret is opened.");
            await Open(page, origin, "/inline-proof");
            app.Prefs.ProvePasswordFill = true;
            reads = protection.SecretReads;
            await ClickField("password");
            var rejectedByHello = false;
            window.StatusAnnounced += message => rejectedByHello |= message.Contains("Windows Hello");
            Pick(await Poll(Offers, token, "A protected password field offers the picker."));
            await Poll(() => rejectedByHello ? window : null,
                token, "The fixture rejects a protected inline choice without a real Windows Hello prompt.");
            Check(protection.SecretReads == reads && await page.Execute(clear) == "true",
                "Rejected Windows Hello verification cannot open an inline password.");
            app.Prefs.ProvePasswordFill = false;
            await Open(page, origin, "/inline-dismiss");
            await ClickField("password");
            await Poll(Offers, token, "A fresh field receives offers.");
            await page.Execute("document.querySelector('#password').blur()");
            await Poll(() => Offers() == null ? page : null, token, "Blur dismisses the account menu.");
            app.Prefs.FillsPasswords = false;
            await ClickField("password");
            await Task.Delay(120, token);
            Check(Offers() == null && await page.Execute(clear) == "true", "The fill switch suppresses the native picker.");
            app.Prefs.FillsPasswords = true;

            foreach (var path in new[] { "/get", "/foreign-action", "/occupied", "/submit-override" })
            {
                await Open(page, origin, path);
                await ClickField("password");
                await Task.Delay(100, token);
                Check(Offers() == null, "Account names stay hidden on " + path);
            }

            Border? Offers() => VisualChildren(page.View).OfType<Border>().SingleOrDefault(item =>
                AutomationProperties.GetAutomationId(item) == "SavedLoginOffers");
            static void Pick(Border menu) => VisualChildren(menu).OfType<Button>().Single(button =>
                AutomationProperties.GetName(button) == "Fill synthetic-login").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            async Task ClickField(string field)
            {
                var rect = await page.Execute($"document.getElementById('{field}').getBoundingClientRect().toJSON()");
                using var bounds = JsonDocument.Parse(rect!);
                var x = bounds.RootElement.GetProperty("left").GetDouble() + 6;
                var y = bounds.RootElement.GetProperty("top").GetDouble() + 6;
                foreach (var (type, buttons) in new[] { ("mousePressed", 1), ("mouseReleased", 0) })
                    await core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent",
                        JsonSerializer.Serialize(new { type, button = "left", buttons, x, y, clickCount = 1 })).WaitAsync(token);
            }

            var savedGlass = app.Prefs.Glass;
            try
            {
                foreach (var glass in new[] { false, true })
                {
                    app.Prefs.Glass = glass;
                    window.RefreshPreferences();
                    await Open(page, origin, "/accounts-glass-" + glass);
                    await ClickField("name");
                    var picker = await Poll(Offers, token, "Accounts appear in either glass mode.");
                    await Idle(window, token);
                    Check(picker.ActualHeight is > 72 and < 175 && picker.ActualWidth is >= 240 and <= 360 &&
                        (picker.BorderBrush == window.LoginOfferEdge) == window.GlassActive,
                        "Two sign-ins take only their own space and follow the window material.");
                    Check(Press(Key.Escape), "Dismiss the account card before changing materials.");
                }

                window.ToggleLittle();
                try
                {
                    await Idle(window, token);
                    await Open(page, origin, "/little-accounts");
                    await ClickField("name");
                    var picker = await Poll(Offers, token, "Little mode shows its own account list.");
                    await Idle(window, token);
                    var bottom = double.Parse((await page.Execute("document.querySelector('#name').getBoundingClientRect().bottom"))!,
                        System.Globalization.CultureInfo.InvariantCulture);
                    Check(picker.BorderBrush != window.LoginOfferEdge &&
                        Math.Abs(picker.TranslatePoint(new Point(), window).Y -
                            page.View.TranslatePoint(new Point(0, bottom + 6), window).Y) < 2,
                        "Little mode keeps the picker solid and anchored below the field in page coordinates.");
                    Check(Press(Key.Escape), "Dismiss the Little picker.");
                }
                finally
                {
                    window.ToggleLittle();
                    await Idle(window, token);
                }
            }
            finally
            {
                app.Prefs.Glass = savedGlass;
                window.RefreshPreferences();
            }
            for (var i = 0; i < 38; i++) store.Save(site, new($"user{i:00}", "unused"));
            await Open(page, origin, "/many-accounts");
            await ClickField("name");
            var many = await Poll(Offers, token, "A long list opens.");
            await Idle(window, token);
            var viewer = VisualChildren(many).OfType<ScrollViewer>().Single();
            Check(many.ActualHeight > 300 && many.Margin.Top + many.ActualHeight <= page.View.ActualHeight - 7 &&
                viewer.VerticalOffset == 0 && viewer.ScrollableHeight > 0,
                "Many accounts use the available room below the field without exceeding the page.");
            for (var i = 0; i < 38; i++) Check(Press(Key.Down), "Arrow down walks the full list.");
            await Idle(window, token);
            Check(viewer.VerticalOffset > 500 && VisualChildren(many).OfType<TextBlock>()
                .Any(item => item.Text == origin && item.TranslatePoint(new Point(), many).Y > many.ActualHeight - 40),
                "The highlighted row scrolls into view while the sign-in origin stays at the foot.");
            await page.Execute("document.querySelector('form').style.cssText = 'position:fixed;bottom:25px;left:15px'");
            await ClickField("name");
            var low = await Poll(() => Offers() is { } menu && menu != many ? menu : null, token,
                "The picker reopens by the low field.");
            await Idle(window, token);
            var fieldTop = double.Parse((await page.Execute("document.querySelector('#name').getBoundingClientRect().top"))!,
                System.Globalization.CultureInfo.InvariantCulture);
            Check(low.TranslatePoint(new Point(), page.View).Y >= 7 && Math.Abs(low.TranslatePoint(new Point(), page.View).Y + low.ActualHeight - (fieldTop - 6)) < 2,
                "A field near the bottom places the picker six units above it.");
            await Type("synt");
            await Poll(() => low.ActualHeight is > 40 and < 100 ? low : null, token,
                "A filtered picker hugs the one remaining row.");
            Check(Math.Abs(low.TranslatePoint(new Point(), page.View).Y + low.ActualHeight - (fieldTop - 6)) < 2,
                "Narrowing the list preserves the field anchor.");
            Check(Press(Key.Escape) && Offers() == null, "Escape closes the list.");
            app.Prefs.PrivateTabsInSeparateWindow = false;
            var privateTab = window.OpenTab(Address.Blank, isPrivate: true);
            var privatePage = window.GetPage(privateTab);
            await privatePage.StartAsync().WaitAsync(token);
            Intercept(privatePage.Core!);
            await Open(privatePage, origin, "/private");
            Check(await Fill(privatePage) == SavedLoginFillResult.SiteChanged, "Private tabs cannot use saved Search logins.");
            Check(nonGetRequests == 0, "Filling a Search login did not submit the fixture form.");
        }
        finally
        {
            window.CloseRequested();
            (app.Prefs.ProvePasswordFill, app.Prefs.PrivateTabsInSeparateWindow, app.Prefs.FillsPasswords) = saved;
        }

        Task<SavedLoginFillResult> Fill(TabPage page) =>
            page.FillSavedLoginForSmoke(proof, store, SelectFirst, Verify).WaitAsync(token);

        Task<bool> Verify()
        {
            prompts++;
            return grant && liveHello ? VerifyWithWindowsHello() : Task.FromResult(grant);
        }

        async Task<bool> VerifyWithWindowsHello()
        {
            var active = window.Active;
            if (MessageBox.Show(window,
                "This check fills a synthetic login on a local test page. Continue to Windows Hello?",
                "Search Windows Hello verification", MessageBoxButton.OKCancel, MessageBoxImage.Information) != MessageBoxResult.OK)
                return false;
            await Idle(window, token);
            return await PasswordProofWindows.Verify(window, origin, () => !window.IsClosed && window.Active == active)
                .WaitAsync(token);
        }

        static SavedPasswordEntry SelectFirst(SavedLoginSite _, IReadOnlyList<SavedPasswordEntry> accounts) =>
            accounts.Single(row => row.UserName == "synthetic-login");

        SavedPasswordEntry? PickSecond(SavedLoginSite site, IReadOnlyList<SavedPasswordEntry> accounts)
        {
            var interaction = window.Dispatcher.InvokeAsync(() =>
            {
                var picker = window.OwnedWindows.Cast<Window>().Single(item => item.Title == "Choose a saved login");
                try
                {
                    var list = VisualChildren(picker).OfType<ListBox>().Single(item => AutomationProperties.GetName(item) == "Saved accounts");
                    var button = VisualChildren(picker).OfType<Button>().Single(item => Equals(item.Content, "Fill login"));
                    Check(list.Items.Count == 2 && list.SelectedItem is null && !button.IsEnabled,
                        "The fill picker requires a choice and never preselects an account.");
                    list.SelectedItem = accounts.Single(row => row.UserName == "second-login");
                    Check(button.IsEnabled, "An explicit account choice enables fill.");
                    button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                }
                finally { if (picker.IsVisible) picker.Close(); }
            }, DispatcherPriority.ApplicationIdle, token);
            var selected = SavedLoginPicker.Show(window, site, accounts);
            interaction.Task.GetAwaiter().GetResult();
            return selected;
        }

        async Task Open(TabPage page, string host, string path)
        {
            if (page.Tab.Url == Address.Blank) window.Navigate(host + path);
            else page.Core!.Navigate(host + path);
            await WaitFor(page, path, token);
            // Let the page finish its queued WebView focus and layout work before focusing the test field.
            await Idle(window, token);
            await page.Execute(path switch
            {
                "/unfocused" => "document.querySelector('#name').focus()",
                "/frame" => "document.querySelector('iframe').contentDocument?.querySelector('#password')?.focus()",
                _ => "document.querySelector('#password')?.focus()"
            });
        }

        void Intercept(CoreWebView2 core)
        {
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All,
                CoreWebView2WebResourceRequestSourceKinds.All);
            core.WebResourceRequested += (_, args) =>
            {
                var address = new Uri(args.Request.Uri);
                if (args.Request.Method != "GET") nonGetRequests++;
                var method = address.AbsolutePath == "/get" ? "get" : "post";
                var action = address.AbsolutePath == "/foreign-action" ? other + "/submit" : "/submit";
                var target = address.AbsolutePath == "/blank" ? "target='_blank'" : "";
                var readOnly = address.AbsolutePath == "/read-only" ? "readonly" : "";
                var existing = address.AbsolutePath == "/occupied" ? "value='synthetic-existing'" : "";
                var submitOverride = address.AbsolutePath == "/submit-override" ? "formaction='" + other + "/submit'" : "";
                var body = address.AbsolutePath == "/frame" ? "<iframe src='/nested'></iframe>" : $"""
                    <form method='{method}' action='{action}' {target}>
                    <input id='name' name='username' autocomplete='username'>
                    <input id='password' name='password' type='password' autocomplete='current-password' {readOnly} {existing}>
                    <button {submitOverride}>Sign in</button>
                    </form>
                    """;
                var html = "<!doctype html><meta charset='utf-8'>" + body +
                    "<script>window.inputEvents = 0; addEventListener('input', () => inputEvents++);</script>";
                var data = Encoding.UTF8.GetBytes(html);
                args.Response = core.Environment.CreateWebResourceResponse(new MemoryStream(data, writable: false),
                    200, "OK", "Content-Type: text/html; charset=utf-8\r\nCache-Control: no-store\r\n");
            };
        }
    }
}
