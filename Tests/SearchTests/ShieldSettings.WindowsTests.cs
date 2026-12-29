using System.Net;
using System.Net.Sockets;
using System.Windows.Automation;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseShieldSettings(App app, CancellationToken token)
    {
        if (!app.IsTest) throw new InvalidOperationException("Shield tests require the test profile.");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(45));
        token = limit.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var serving = Serve(listener, token);
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var site = $"http://child.shield.localhost:{port}";
        var separate = $"http://other-shield.localhost:{port}";
        var list = $"https://localhost:{port}/shield-list";
        var prefs = app.Prefs;
        var saved = (prefs.Shield, prefs.UsesCustomFilters, prefs.CustomFilters, prefs.PausedShieldSites, prefs.FilterSubscriptions);
        prefs.Shield = prefs.UsesCustomFilters = true;
        prefs.CustomFilters = "##.custom-slot\n/shield-block$xhr\n@@/shield-block/allow$xhr";
        prefs.PausedShieldSites = [];
        prefs.FilterSubscriptions = [list];
        var sample = new Library();
        sample.Sites["zoom-only.example"] = new() { Zoom = 1.25 };
        sample.Sites["matches-default.example"] = new() { BlockAds = true };
        sample.Sites["exception.example"] = new() { BlockAds = false };
        var script = PageScripts.DocumentStart(prefs, sample, "", null, "fixture");
        Check(!script.Contains("zoom-only.example") && !script.Contains("matches-default.example") &&
            script.Contains("exception.example"), "The page receives only the sites that override the current Shield setting.");
        var isolated = PageScripts.DocumentStart(prefs, sample, "private.example", new() { BlockAds = false }, "fixture");
        Check(!isolated.Contains("exception.example") && isolated.Contains("private.example"),
            "Private pages use only the current private site's Shield exception.");
        using (var seed = new FilterService(app.DataPath, (_, _) => Task.FromResult("/cached-shield-rule$xhr")))
            await seed.Update(prefs).WaitAsync(token);
        await app.Filters.Update(prefs, cacheOnly: true).WaitAsync(token);

        var space = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N") };
        var window = app.OpenWindow(new WindowSession { Width = 1040, Height = 730, Spaces = [space], SpaceId = space.Id }, show: false);
        window.ShowActivated = false;
        window.Show();
        try
        {
            var tab = window.OpenTab(site + "/shield-settings");
            var page = window.GetPage(tab);
            await WaitFor(page, "/shield-settings", token);
            window.ShowWebPanel(tab);
            var panel = await Poll(() => VisualChildren(window).OfType<WebView2CompositionControl>()
                .FirstOrDefault(view => AutomationProperties.GetName(view) == "Side panel website")?.CoreWebView2, token,
                "The website panel did not initialize.");
            await WaitForPanel("!!document.querySelector('.adsbygoogle')", "The website panel loads the fixture.");
            await SetUp(page.Core!);
            await SetUp(panel);
            await WaitForDocumentCheck(page, "hidden('.adsbygoogle') && hidden('.custom-slot')",
                "Built-in and custom cosmetic rules apply to the main tab.", token);
            await WaitForPanel("hidden('.adsbygoogle') && hidden('.custom-slot')",
                "Built-in and custom cosmetic rules apply to the website panel.");
            await Requests(page.Core!, "[403,200,403]");
            await Requests(panel, "[403,200,403]");

            var outside = window.GetPage(window.OpenTab(separate + "/shield-unrelated"));
            await WaitFor(outside, "/shield-unrelated", token);
            window.OpenSettings();
            await Idle(window, token);
            var settings = VisualChildren(window).OfType<WpfSettings>().Single();
            settings.SwitchTo("Privacy");
            await Idle(window, token);
            Check(VisualChildren(settings).OfType<TextBlock>().Any(label => label.Text.StartsWith("Last updated ", StringComparison.Ordinal)),
                "A restored subscription displays the last successful update.");
            var subscription = Entry("Filter list URL");
            Check(!Action("Add list").IsEnabled, "An empty subscription cannot be added.");
            subscription.Text = list + "#duplicate";
            Check(!Action("Add list").IsEnabled, "A normalized duplicate subscription cannot be added.");
            subscription.Text = "http://localhost/filters";
            Check(!Action("Add list").IsEnabled, "An HTTP subscription cannot be added.");

            var hostname = Entry("Site");
            hostname.Text = ".";
            Check(!Action("Add site").IsEnabled, "An invalid paused site cannot be added.");
            hostname.Text = " HTTPS://*.Shield.Localhost.:443/settings ";
            Check(Action("Add site").IsEnabled, "A site address can be normalized and added inline.");
            Click(Action("Add site"));
            Check(prefs.PausedShieldSites.SequenceEqual(["shield.localhost"]), "Shield stores the normalized paused host.");
            Entry("Site").Text = "www.shield.localhost";
            Check(!Action("Add site").IsEnabled, "The same paused host cannot be added twice.");

            await Requests(page.Core!, "[200,200,200]");
            await Requests(panel, "[200,200,200]");
            await Requests(outside.Core!, "[403,200,403]");
            await WaitForDocumentCheck(page, "!hidden('.custom-slot')", "Pausing a parent site removes the custom sheet from its subdomain.", token);
            await WaitForPanel("!hidden('.custom-slot')", "Pausing a parent site removes the custom sheet from the website panel.");

            panel.Reload();
            await WaitForPanel("typeof hidden === 'undefined' && !!document.querySelector('.adsbygoogle')",
                "The website panel reloads after the parent site is paused.");
            await SetUp(panel);
            await WaitForPanel("!hidden('.adsbygoogle') && !hidden('.custom-slot')",
                "Reloading a paused website panel also removes its built-in cosmetic rules.");

            Click(Action("Remove shield.localhost from sites Shield is off for"));
            Check(prefs.PausedShieldSites.Count == 0, "Removing a pause resumes Shield.");
            await Requests(panel, "[403,200,403]");
            await WaitForPanel("hidden('.custom-slot')", "Resuming Shield restores custom styles in the open website panel.");
            SetShield(false);
            await Requests(page.Core!, "[200,200,200]");
            await Requests(panel, "[200,200,200]");
            await WaitForDocumentCheck(page, "!hidden('.custom-slot')", "The global toggle removes custom rules from the open tab.", token);
            await WaitForPanel("!hidden('.custom-slot')", "The global toggle removes custom rules from the open website panel.");

            SetShield(true);
            await Requests(page.Core!, "[403,200,403]");
            await Requests(panel, "[403,200,403]");
            await WaitForDocumentCheck(page, "hidden('.custom-slot')", "The global toggle restores custom rules in the open tab.", token);
            await WaitForPanel("hidden('.custom-slot')", "The global toggle restores custom rules in the open website panel.");

            Click(Action("Remove " + list));
            await Requests(panel, "[403,200,200]");
            await Requests(page.Core!, "[403,200,200]");
            Check(!Action("Update filter subscriptions").IsEnabled, "Update now is unavailable after the last subscription is removed.");

            var toggle = VisualChildren(settings).OfType<CheckBox>().Single(box =>
                AutomationProperties.GetName(box) == "Use my own filters");
            toggle.IsChecked = false;
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Requests(panel, "[200,200,200]");
            await WaitForPanel("!hidden('.custom-slot')", "Disabling custom filters removes the active panel sheet.");
            await WaitForDocumentCheck(page, "hidden('.adsbygoogle') && !hidden('.custom-slot')",
                "Disabling custom filters leaves built-in cosmetics in place.", token);

            void SetShield(bool enabled)
            {
                var control = VisualChildren(settings).OfType<CheckBox>().Single(box =>
                    AutomationProperties.GetName(box) == "Block ads and trackers");
                control.IsChecked = enabled;
                control.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(prefs.Shield == enabled, "The Privacy switch updates the global Shield preference.");
            }

            TextBox Entry(string name) => VisualChildren(settings).OfType<TextBox>()
                .Single(box => AutomationProperties.GetName(box) == name);
            Button Action(string name) => VisualChildren(settings).OfType<Button>()
                .Single(button => AutomationProperties.GetName(button) == name);
            static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            static Task<string> SetUp(CoreWebView2 core) => core.ExecuteScriptAsync("""
                document.body.insertAdjacentHTML('beforeend', '<div class="custom-slot">A custom slot</div>');
                window.hidden = selector => getComputedStyle(document.querySelector(selector)).display === 'none';
                """);

            async Task WaitForPanel(string expression, string description)
            {
                for (var attempt = 0; attempt < 160; attempt++)
                {
                    if (await panel.ExecuteScriptAsync(expression).WaitAsync(token) == "true") return;
                    await Task.Delay(25, token);
                }
                throw new InvalidOperationException(description);
            }

            async Task Requests(CoreWebView2 core, string expected)
            {
                await core.ExecuteScriptAsync("""
                    window.shieldRequests = null;
                    Promise.all(['/shield-block', '/shield-block/allow', '/cached-shield-rule'].map(async path =>
                        (await fetch(path, {cache:'no-store'})).status))
                        .then(codes => window.shieldRequests = codes)
                        .catch(error => window.shieldRequests = String(error));
                    """).WaitAsync(token);
                string result;
                do
                {
                    await Task.Delay(25, token);
                    result = await core.ExecuteScriptAsync("window.shieldRequests").WaitAsync(token);
                } while (result == "null");
                Check(result == expected, $"Shield on {core.Source} returned {result}. Expected {expected}.");
            }
        }
        finally
        {
            if (!window.IsClosed) window.CloseRequested();
            (prefs.Shield, prefs.UsesCustomFilters, prefs.CustomFilters, prefs.PausedShieldSites, prefs.FilterSubscriptions) = saved;
            await app.Filters.Update(prefs, cacheOnly: true);
            await limit.CancelAsync();
            try { await serving; }
            catch (OperationCanceledException) { }
        }
    }
}
