using System.Text;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal static partial class SmokeTest
{
    // Interactive, disposable profile only. No password store or synthetic
    // acceptance here. Only browser autofill on a fresh document can pass.
    private static async Task ExerciseNativePasswordSave(App app, CancellationToken token)
    {
        Check(app.IsTest, "Native save requires a disposable test profile.");
        const string origin = "https://127.0.0.1:44997";
        const string username = "fixture@example.test";
        var password = Guid.NewGuid().ToString("N") + "!a1A";
        var space = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N") };
        var window = app.OpenWindow(new WindowSession { Width = 900, Height = 660, SpaceId = space.Id, Spaces = [space] }, show: false);
        window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        window.ShowInTaskbar = window.ShowActivated = true;
        window.Show();
        var trace = Path.Combine(app.DataPath, "native-save.txt");
        try
        {
            var page = window.GetPage(window.Active!);
            await page.StartAsync().WaitAsync(token);
            var core = page.Core!;
            Check(core.Profile.IsPasswordAutosaveEnabled && !core.Profile.IsInPrivateModeEnabled,
                "The disposable profile offers to save passwords.");
            var submitted = false;
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All,
                CoreWebView2WebResourceRequestSourceKinds.All);
            core.WebResourceRequested += (_, args) =>
            {
                const string heading = """
                    <!doctype html><meta charset="utf-8"><title>Search disposable login test</title>
                    <style>body{font:17px Segoe UI;padding:42px;background:#202124;color:white;line-height:1.55}
                    input,button{display:block;font:inherit;margin:12px 0;padding:7px 12px}a{color:#abd7ff}</style>
                    <h2>Search disposable login test</h2>Only synthetic data is used. Do not enter your own password.
                    """;
                const string form = """
                    <form action="/accepted" method="post">
                    <input type="email" name="username" autocomplete="username" required>
                    <input type="password" name="password" autocomplete="current-password" required>
                    <button>Sign in</button></form>
                    """;
                var content = "";
                if (args.Request.Uri == origin + "/login" && args.Request.Method == "GET")
                    content = heading + form;
                if (args.Request.Uri == origin + "/accepted" && args.Request.Method == "POST")
                {
                    submitted = true;
                    content = heading + """
                        <p>If WebView2 offers to save this test sign-in, choose <b>Save</b>.</p>
                        <p>The check runs automatically after a minute. You can also start it below.</p>
                        <a href="/verify">Check saved sign-in</a>
                        """;
                }
                if (submitted && args.Request.Uri == origin + "/verify" && args.Request.Method == "GET")
                    content = heading + "<p>If needed, click the email field and select the saved test account. Leave the fields empty if no account appears.</p>" + form;
                args.Response = core.Environment.CreateWebResourceResponse(new MemoryStream(Encoding.UTF8.GetBytes(content)),
                    content.Length > 0 ? 200 : 404, content.Length > 0 ? "OK" : "Not Found",
                    "Content-Type: text/html; charset=utf-8\r\nCache-Control: no-store\r\nContent-Security-Policy: default-src 'none'; style-src 'unsafe-inline'; form-action 'self'");
            };
            window.Activate();
            core.Navigate(origin + "/login");
            await WaitFor(page, "/login", token);
            Check(page.Source?.AbsoluteUri == origin + "/login", "The login stays on the loopback fixture.");
            foreach (var (name, value) in new[] { ("username", username), ("password", password) })
            {
                await page.Execute($"document.querySelector('[name={name}]').focus()");
                await core.CallDevToolsProtocolMethodAsync("Input.insertText", JsonSerializer.Serialize(new { text = value })).WaitAsync(token);
            }
            foreach (var type in new[] { "rawKeyDown", "char", "keyUp" })
                await core.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", JsonSerializer.Serialize(new
                    { type, key = "Enter", code = "Enter", windowsVirtualKeyCode = 13, text = type == "char" ? "\r" : "" })).WaitAsync(token);
            await WaitFor(page, "/accepted", token);
            Check(submitted, "The synthetic form was submitted.");
            File.AppendAllText(trace, "Synthetic sign-in submitted. Waiting for native Save.\n");
            var wait = System.Diagnostics.Stopwatch.StartNew();
            while (page.Source?.AbsoluteUri == origin + "/accepted" && wait.Elapsed < TimeSpan.FromMinutes(1))
                await Task.Delay(200, token);
            if (page.Source?.AbsoluteUri == origin + "/accepted") core.Navigate(origin + "/verify");
            await WaitFor(page, "/verify", token);
            Check(page.Source?.AbsoluteUri == origin + "/verify", "The verification form belongs to the test origin.");
            File.AppendAllText(trace, "Checking autofill in the new form.\n");
            for (var attempt = 0; attempt < 120; attempt++)
            {
                if (page.Source?.AbsoluteUri != origin + "/verify") break;
                if (await page.Execute($$"""
                    document.querySelector('[name=username]').value === '{{username}}' &&
                    document.querySelector('[name=password]:autofill')?.value === '{{password}}'
                    """) == "true") return;
                await Task.Delay(250, token);
            }
            throw new InvalidOperationException("WebView2 did not autofill the saved synthetic login.");
        }
        finally { if (!window.IsClosed) window.CloseRequested(); }
    }

    internal static async Task ExerciseStrongPasswords(App app, CancellationToken token)
    {
        Check(app.IsTest, "Strong password fixtures require Search's disposable test profile.");
        var submissionOnly = Environment.GetEnvironmentVariable("SEARCH_SMOKE_STRONG_PASSWORDS") == "1";
        const string origin = "https://127.0.0.1:44997";
        const string foreign = "https://127.0.0.1:44998";
        const string password = "<input type='password' id='candidate' name='candidate' autocomplete='new-password'>";
        const string confirm = "<input type='password' id='confirmation' name='confirmation' autocomplete='new-password'>";
        const string fixtureSecret = "synthetic-existing-field";
        const string occupied = "<input type='password' id='candidate' autocomplete='new-password' value='" + fixtureSecret + "'>";
        const string current = "<input type='password' id='current' name='current' autocomplete='current-password' value='" + fixtureSecret + "'>";
        const string empty = "document.querySelector('#candidate').value === ''";
        var saved = (app.Prefs.GeneratesPasswords, app.Prefs.PrivateTabsInSeparateWindow, app.Prefs.FillsPasswords, app.Prefs.SavePasswords);
        var space = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N") };
        var window = app.OpenWindow(new WindowSession { Width = 900, Height = 680, SpaceId = space.Id, Spaces = [space] }, show: false);
        window.ShowActivated = false;
        window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -30000;
        window.Show();
        var nonGetRequests = 0;
        string? submittedBody = null;
        try
        {
            var tab = window.Active!;
            var page = window.GetPage(tab);
            await page.StartAsync().WaitAsync(token);
            var core = page.Core!;
            Intercept(core);
            window.RefreshPreferences();
            app.Prefs.GeneratesPasswords = false;
            await Open(page, origin, "/signup");
            Check(!await Offer(page), "The password offer is absent with the setting off.");

            app.Prefs.GeneratesPasswords = true;
            app.Prefs.SavePasswords = false;
            Check(!await Offer(page), "A disabled save switch blocks generation.");
            app.Prefs.SavePasswords = true;
            window.RefreshPreferences();
            app.Prefs.FillsPasswords = false;
            Check(!await Offer(page), "A disabled Fill in sign-ins switch blocks generation.");
            app.Prefs.FillsPasswords = true;
            await Open(page, origin, "/synthetic");
            await page.Execute("const box = document.querySelector('#candidate'); box.focus(); " +
                "box.dispatchEvent(new MouseEvent('contextmenu', {bubbles:true}));");
            Check(await page.Execute("typeof searchStrongPasswords === 'undefined'") == "true" &&
                await page.StrongPasswordCommandForSmoke() is null, "Page script cannot create a password offer.");
            Check(await Offer(page) && await page.Execute(empty) == "true",
                "Opening and dismissing the offer does not fill a password.");
            Check(await Offer(page, expectFilled: true), "The focused new-password field exposes the command.");
            await Filled(page, "document.querySelector('#confirmation').value === candidate", 2);
            if (submissionOnly)
            {
                await AcceptGeneratedSubmission(page);
                return;
            }

            if (!submissionOnly)
            {
                window.Activate();
                await Open(page, origin, "/inline");
                await page.Execute("document.getElementById('candidate').click()");
                Check(Inline() == null, "A synthetic click never offers password generation.");
                await RightClick(page, 19, leftOnly: true);
                var first = await Poll(Inline, token, "A click offers a strong password below the field.");
                app.Prefs.SavePasswords = false;
                app.Prefs.SavePasswords = true;
                first.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Task.Delay(100, token);
                Check(await page.Execute(empty) == "true", "Re-enabling saving cannot revive an old password offer.");
                await RightClick(page, 19, leftOnly: true);
                var currentOffer = await Poll(Inline, token, "The next click creates a fresh password offer.");
                currentOffer.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                for (var i = 0; i < 80 && await page.Execute(empty) == "true"; i++)
                    await Task.Delay(25, token);
                await Filled(page, "document.querySelector('#confirmation').value === candidate", 2);
                Check(Inline() == null, "The password offer closes on selection.");
            }

            Button? Inline() => VisualChildren(page.View).OfType<Button>().SingleOrDefault(item =>
                System.Windows.Automation.AutomationProperties.GetName(item) == StrongPasswords.MenuLabel);

            window.Activate();
            await Open(page, origin, "/native");
            var menu = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (submissionOnly)
            {
                Check(await Offer(page, expectFilled: true),
                    "WebView2's trusted edit gesture offers generation on the synthetic registration form.");
            }
            else
            {
                core.ContextMenuRequested += SelectSuggestion;
                try
                {
                    await RightClick(page, 19);
                    Check(await menu.Task.WaitAsync(TimeSpan.FromSeconds(4), token),
                        "The native WebView2 edit menu offers generation on a registration form.");
                    for (var i = 0; i < 80 && await page.Execute(empty) == "true"; i++)
                        await Task.Delay(25, token);
                    await Filled(page, "document.querySelector('#confirmation').value === candidate", 2);
                }
                finally { core.ContextMenuRequested -= SelectSuggestion; }
            }
            await Filled(page, "document.querySelector('#confirmation').value === candidate", 2);
            await AcceptGeneratedSubmission(page);
            Check(nonGetRequests == 1, "Only the explicit synthetic secure signup reached the loopback submit handler.");
            if (submissionOnly) return;

            async void SelectSuggestion(object? sender, CoreWebView2ContextMenuRequestedEventArgs args)
            {
                using var hold = args.GetDeferral();
                try
                {
                    // The production handler probes the isolated world before inserting its item.
                    for (var i = 0; i < 64; i++)
                    {
                        var command = args.MenuItems.SingleOrDefault(item => item.Label == StrongPasswords.MenuLabel);
                        if (command != null)
                        {
                            args.SelectedCommandId = command.CommandId;
                            menu.TrySetResult(true);
                            return;
                        }
                        await Task.Delay(25, token);
                    }
                    menu.TrySetResult(false);
                }
                catch (Exception error) { menu.TrySetException(error); }
                finally { args.Handled = true; }
            }

            await Open(page, origin, "/change");
            Check(!await Offer(page, y: 19), "The current-password input never offers a generated password.");
            Check(await Offer(page, expectFilled: true, y: 59), "The new-password input in a password change offers generation.");
            await Filled(page, $$"""
                document.querySelector('#current').value === '{{fixtureSecret}}' &&
                document.querySelector('#confirmation').value === document.querySelector('#candidate').value
                """, 2);

            foreach (var path in new[] { "/current", "/blanket", "/code", "/occupied", "/readonly", "/short", "/too-long", "/second-current",
                         "/hidden-confirm", "/hidden-parent", "/ambiguous", "/three", "/get", "/bad-method", "/foreign", "/override" })
            {
                await Open(page, origin, path);
                Check(!await Offer(page), "The password offer is absent in fixture " + path);
            }

            await Open(page, origin, "/frame");
            Check(!await Offer(page), "A cross-origin iframe never exposes the password offer.");

            await Open(page, origin, "/pattern");
            Check(await Offer(page, expectFilled: false), "A password pattern is checked when the user selects the offer.");
            Check(await page.Execute(empty) == "true", "An incompatible pattern leaves the field empty.");

            await Open(page, origin, "/signup");
            Check(await Offer(page, expectFilled: false, beforeSelection: async () =>
            {
                await page.Execute("document.querySelector('#candidate').hidden = true;");
            }) && await page.Execute(empty) == "true", "The selected command declines a newly hidden field even if CSS keeps it visible.");

            await Open(page, origin, "/signup");
            Check(await Offer(page, expectFilled: false, beforeSelection: async () =>
            {
                await page.Execute("const box = document.querySelector('#candidate'); " +
                    "box.replaceWith(box.cloneNode()); document.querySelector('#candidate').focus();");
            }), "The command can be selected after the field has been replaced.");
            Check(await page.Execute(empty) == "true", "Selection never fills a replacement field.");

            Check(await Offer(page, expectFilled: false, beforeSelection: () =>
            {
                app.Prefs.GeneratesPasswords = false;
                return Task.CompletedTask;
            }) && await page.Execute(empty) == "true", "Turning generation off invalidates an open offer.");
            app.Prefs.GeneratesPasswords = true;

            await Open(page, "http://127.0.0.1:44997", "/insecure");
            Check(!await Offer(page), "An HTTP page never exposes the password offer.");

            app.Prefs.PrivateTabsInSeparateWindow = false;
            var privateTab = window.OpenTab(Address.Blank, isPrivate: true);
            var privatePage = window.GetPage(privateTab);
            await privatePage.StartAsync().WaitAsync(token);
            Intercept(privatePage.Core!);
            window.RefreshPreferences();
            await Open(privatePage, origin, "/signup");
            Check(!await Offer(privatePage), "A private tab never exposes the password offer.");
            Check(core.Profile.IsPasswordAutosaveEnabled == app.Prefs.SavePasswords &&
                !privatePage.Core!.Profile.IsPasswordAutosaveEnabled,
                "WebView2 owns saving according to the existing profile preferences.");
            Check(nonGetRequests == 1, "Only the explicit synthetic secure signup reached the loopback submit handler.");
        }
        finally
        {
            window.CloseRequested();
            (app.Prefs.GeneratesPasswords, app.Prefs.PrivateTabsInSeparateWindow, app.Prefs.FillsPasswords, app.Prefs.SavePasswords) = saved;
        }

        void Intercept(CoreWebView2 core)
        {
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All,
                CoreWebView2WebResourceRequestSourceKinds.All);
            core.WebResourceRequested += (_, args) =>
            {
                var address = new Uri(args.Request.Uri);
                if (args.Request.Method != "GET")
                {
                    nonGetRequests++;
                    if (address.AbsolutePath == "/submit" && args.Request.Method == "POST" && args.Request.Content != null)
                    {
                        using var body = new MemoryStream();
                        args.Request.Content.CopyTo(body);
                        submittedBody = Encoding.UTF8.GetString(body.ToArray());
                    }
                }
                var form = address.AbsolutePath switch
                {
                    "/signup" or "/framed" or "/insecure" => Form(password),
                    "/synthetic" => Form(password + confirm + "<input name='username' value='synthetic-generated-login'>"),
                    "/native" or "/inline" => Form(password + confirm + "<input name='username' value='synthetic-generated-login'>"),
                    "/too-long" => Form(password.Replace("<input", "<input minlength='32'")),
                    "/second-current" => Form(password + current),
                    "/hidden-confirm" => Form(password + confirm.Replace("<input", "<input hidden")),
                    "/hidden-parent" => Form(password + "<div hidden style='display:block'>" + confirm + "</div>"),
                    "/ambiguous" => Form(password + "<input type='password' value='mine'>"),
                    "/three" => Form(password + confirm + confirm),
                    "/change" => Form(current + password + confirm),
                    "/current" => Form(password.Replace("new-password", "current-password")),
                    "/blanket" => Form(password + "<input autocomplete='new-password'>"),
                    "/code" => Form(password.Replace("id='candidate'", "id='candidate' aria-label='SMS verification code'")),
                    "/occupied" => Form(occupied),
                    "/readonly" => Form(password.Replace("<input", "<input readonly")),
                    "/short" => Form(password.Replace("<input", "<input maxlength='5'")),
                    "/get" => Form(password, method: "get"),
                    "/bad-method" => Form(password, method: " post "),
                    "/foreign" => Form(password, action: foreign + "/submit"),
                    "/override" => Form(password + "<button formaction='" + foreign + "/submit'>Continue</button>"),
                    "/pattern" => Form(password.Replace("<input", "<input pattern='[0-9]+'")),
                    "/frame" => "<iframe src='" + foreign + "/framed' style='border:0'></iframe>",
                    _ => ""
                };
                var html = "<!doctype html><meta charset='utf-8'>" +
                    "<style>body{margin:0} input{box-sizing:border-box;display:block;width:220px;height:38px;margin-bottom:2px}</style>" +
                    form + "<script>window.inputEvents = 0; addEventListener('input', () => inputEvents++);" +
                    (address.AbsolutePath == "/native" ? "" : "addEventListener('contextmenu', event => event.preventDefault());") +
                    "</script>";
                var data = Encoding.UTF8.GetBytes(html);
                args.Response = core.Environment.CreateWebResourceResponse(new MemoryStream(data, writable: false),
                    200, "OK", "Content-Type: text/html; charset=utf-8\r\nCache-Control: no-store\r\n");
            };
        }

        async Task AcceptGeneratedSubmission(TabPage page)
        {
            await page.Execute("document.querySelector('form').requestSubmit()");
            await Poll(() => submittedBody, token, "The synthetic secure signup is submitted to the loopback fixture.");

            // WebView2 owns its native password-save UI and does not expose an acceptance
            // event. Exercise Search's existing explicit saved-login store as the safe,
            // app-owned acceptance path, using only the captured loopback fixture POST.
            var submitted = ParseForm(submittedBody!);
            Check(submitted.GetValueOrDefault("username") == "synthetic-generated-login" &&
                submitted.GetValueOrDefault("candidate") is { Length: StrongPasswords.Length } &&
                submitted.GetValueOrDefault("candidate") == submitted.GetValueOrDefault("confirmation"),
                "The loopback POST contains the generated password and matching confirmation from the submitted form.");
            var submittedUser = submitted["username"];
            var generated = submitted["candidate"];
            var saveSite = SavedLoginSite.For("Generated-password-fixture-" + Guid.NewGuid().ToString("N"),
                new Uri(origin), regular: true)!;
            var saveStore = new WindowsSavedLoginStore(Path.Combine(app.DataPath, "generated-password-" + Guid.NewGuid().ToString("N")));
            Check(app.Prefs.SavePasswords && saveStore.Save(saveSite, new(submittedUser, generated)) == SavedPasswordWriteResult.Saved,
                "Explicit fixture acceptance stores the submitted generated login under the matching secure origin.");
            var accepted = saveStore.List(saveSite).Single();
            var readBack = saveStore.Read(accepted);
            Check(readBack is { } stored && stored.UserName == submittedUser && stored.Password == generated,
                "The accepted synthetic generated login can be read back through the existing saved-login store.");
            Check(nonGetRequests == 1, "Only the explicit synthetic secure signup reached the loopback submit handler.");
        }

        async Task Open(TabPage page, string host, string path)
        {
            page.Core!.Navigate(host + path);
            await WaitFor(page, path, token);
            await Idle(window, token);
            Check(page.Source?.GetLeftPart(UriPartial.Authority) == host, "The fixture retained its requested origin.");
        }

        async Task Filled(TabPage page, string extra, int count)
        {
            var result = $$"""
                (() => {
                  const candidate = document.querySelector('#candidate').value;
                  return candidate.length === {{StrongPasswords.Length}} && /[a-z]/.test(candidate) &&
                    /[A-Z]/.test(candidate) && /[0-9]/.test(candidate) && /[^a-zA-Z0-9]/.test(candidate) &&
                    window.inputEvents === {{count}} && ({{extra}});
                })()
                """;
            Check(await page.Execute(result) == "true", "The selected offer filled the expected synthetic password fields.");
        }

        async Task<bool> Offer(TabPage page, bool? expectFilled = null, int y = 19, Func<Task>? beforeSelection = null)
        {
            await RightClick(page, y);
            if (await page.StrongPasswordCommandForSmoke() is not { } use) return false;
            if (expectFilled is { } shouldFill)
            {
                if (beforeSelection != null) await beforeSelection();
                Check(await use() == shouldFill, "The selection command revalidated its original form and field.");
                Check(!await use(), "The selection command can be used only once.");
            }
            return true;
        }

        async Task RightClick(TabPage page, int y, bool leftOnly = false)
        {
            var core = page.Core!;
            await Mouse("mousePressed", "left", 1);
            await Mouse("mouseReleased", "left", 0);
            if (leftOnly) return;
            await Mouse("mousePressed", "right", 2);
            await Mouse("mouseReleased", "right", 0);

            async Task Mouse(string type, string button, int buttons) =>
                await core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent",
                    JsonSerializer.Serialize(new { type, button, buttons, x = 35, y, clickCount = 1 })).WaitAsync(token);
        }

        static string Form(string controls, string method = "post", string action = "/submit") =>
            $"<form method='{method}' action='{action}'>{controls}<button>Create account</button></form>";

        static Dictionary<string, string> ParseForm(string body) => body.Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Split('=', 2))
            .Where(pair => pair.Length == 2)
            .ToDictionary(pair => Uri.UnescapeDataString(pair[0].Replace('+', ' ')),
                pair => Uri.UnescapeDataString(pair[1].Replace('+', ' ')), StringComparer.Ordinal);
    }
}

internal sealed partial class TabPage
{
    internal Task<Func<Task<bool>>?> StrongPasswordCommandForSmoke()
    {
        if (!app.IsTest || Source?.IsLoopback != true || Core is not { } core)
            throw new InvalidOperationException("Strong password fixtures require a loopback test page.");
        return RequestStrongPasswordCommand(core, ++strongPasswordMenu, mainFrame: true);
    }
}
