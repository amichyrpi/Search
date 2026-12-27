using System.Windows.Automation;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseSitePanelStyles(App app, string origin, CancellationToken token)
    {
        Check(app.IsTest && new Uri(origin).IsLoopback, "Site panel style tests require a disposable loopback profile.");
        var window = app.OpenWindow(new WindowSession { Width = 1080, Height = 720 });
        var profile = window.CurrentProfile;
        var address = new Uri(origin + "/site-panel-style");
        var other = new UriBuilder(address) { Host = "localhost" }.Uri;
        var host = SiteStyles.Host(address)!;
        var previous = app.Styles.Written(host, window.Library);
        var enabled = app.Prefs.SitesStyles;
        const string display = "getComputedStyle(document.querySelector('p')).display";
        try
        {
            app.Prefs.SitesStyles = true;
            await app.SetSiteStyle(host, "p { display: none }", profile);
            var tab = window.OpenTab(address.AbsoluteUri);
            await WaitFor(window.GetPage(tab), address.AbsolutePath, token);
            window.ShowWebPanel(tab);
            var web = await CheckPanel(address, "none");
            Check(await web.ExecuteScriptAsync("window.earlySiteStyle") == "true",
                "The site panel has its sheet before the page's first script.");
            await web.ExecuteScriptAsync("window.stylePanelProbe = 1");
            await app.SetSiteStyle(host, "p { display: inline }", profile);
            await CheckPanel(address, "inline");
            Check(await web.ExecuteScriptAsync("window.stylePanelProbe") == "1", "A live edit does not reload the site panel.");
            app.Prefs.SitesStyles = false;
            await app.Restyle();
            await CheckPanel(address, "block");
            app.Prefs.SitesStyles = true;
            await app.Restyle();
            await CheckPanel(address, "inline");

            web.Navigate(other.AbsoluteUri);
            await CheckPanel(other, "block");
            Check(await web.ExecuteScriptAsync("window.earlySiteStyle") == "false", "The sheet is scoped to its exact host.");
            await app.SetSiteStyle(host, "", profile);
            web.GoBack();
            await CheckPanel(address, "block");

            await app.SetSiteStyle(host, "p { display: none }", profile);
            web.Navigate(new Uri(other, "/site-panel-style-redirect").AbsoluteUri);
            await CheckPanel(address, "none");
            Check(await web.ExecuteScriptAsync("window.earlySiteStyle") == "true",
                "Document-start styling uses the redirect destination's host.");
        }
        finally
        {
            window.CloseRequested();
            app.Prefs.SitesStyles = enabled;
            await app.SetSiteStyle(host, previous, profile);
        }

        async Task<CoreWebView2> CheckPanel(Uri url, string expected)
        {
            for (var attempt = 0; attempt < 160; attempt++)
            {
                var panel = VisualChildren(window).OfType<DockPanel>().FirstOrDefault(view => view.IsVisible &&
                    AutomationProperties.GetAutomationId(view) == "WebsiteSidePanel");
                if (panel != null && VisualChildren(panel).OfType<WebView2CompositionControl>().Single().CoreWebView2 is { } core &&
                    core.Source == url.AbsoluteUri && await core.ExecuteScriptAsync("document.readyState") == "\"complete\"" &&
                    await core.ExecuteScriptAsync(display) == "\"" + expected + "\"") return core;
                await Task.Delay(35, token);
            }
            throw new InvalidOperationException($"Expected {expected} in the site panel at {url}.");
        }
    }
}
