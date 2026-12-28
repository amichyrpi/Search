using Microsoft.Web.WebView2.Wpf;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseSitePanelScripts(App app, string origin, CancellationToken token)
    {
        var folder = app.PageScriptsFolder.Folder;
        Check(app.IsTest && new Uri(origin).IsLoopback && !Directory.Exists(folder) &&
            string.Equals(Path.GetDirectoryName(folder), Path.GetFullPath(app.DataPath), StringComparison.OrdinalIgnoreCase),
            "The panel fixture requires an empty disposable scripts directory.");
        Directory.CreateDirectory(folder);
        var previous = app.Prefs.UserScripts;
        var window = app.OpenWindow(new WindowSession(), show: false);
        try
        {
            ShowCloakedFixture(window);
            await File.WriteAllTextAsync(Path.Combine(folder, "content.js"), """
                // ==UserScript==
                // @match http://127.0.0.1/site-panel-*
                // @exclude http://127.0.0.1/site-panel-skip
                // ==/UserScript==
                window.privatePanel = true;
                document.body.dataset.panelSeen = 'once';
                """, token);
            await File.WriteAllTextAsync(Path.Combine(folder, "page.js"), """
                // ==UserScript==
                // @match http://127.0.0.1/site-panel-*
                // @exclude http://127.0.0.1/site-panel-skip
                // @inject-into page
                // @run-at document-start
                // ==/UserScript==
                window.panelStarts = (window.panelStarts || 0) + 1;
                window.panelBeforeDOM = document.readyState === 'loading';
                """, token);
            app.Prefs.UserScripts = true;
            await app.ReloadPageScripts();
            var tab = window.OpenTab(origin + "/site-panel-style");
            await WaitFor(window.GetPage(tab), "/site-panel-style", token);
            window.ShowWebPanel(tab);
            var core = await Poll(() => VisualChildren(window).OfType<WebView2CompositionControl>()
                .FirstOrDefault(view => System.Windows.Automation.AutomationProperties.GetName(view) ==
                    "Side panel website")?.CoreWebView2, token, "Missing panel controller.");
            await Matches("/site-panel-style", true);
            await core.AddScriptToExecuteOnDocumentCreatedAsync("window.unrelated = 1");
            core.Navigate(origin + "/site-panel-skip");
            await Matches("/site-panel-skip", false);
            core.Navigate(new UriBuilder(origin) { Host = "localhost", Path = "/site-panel-style-redirect" }.Uri.AbsoluteUri);
            await Matches("/site-panel-style", true);
            app.Prefs.UserScripts = false;
            await app.ReloadPageScripts();
            core.Navigate(origin + "/site-panel-off");
            await Matches("/site-panel-off", false);
            Check(await core.ExecuteScriptAsync("window.unrelated") == "1", "Other panel registrations survive a script reload.");

            async Task Matches(string path, bool enabled)
            {
                var expected = enabled
                    ? "window.panelStarts === 1 && window.panelBeforeDOM && !window.privatePanel && document.body.dataset.panelSeen === 'once'"
                    : "!window.panelStarts && !window.privatePanel && !document.body.dataset.panelSeen";
                for (var n = 0; n < 180; n++)
                {
                    if (core.Source == origin + path && await core.ExecuteScriptAsync(
                        "document.readyState === 'complete' && location.pathname === '" + path + "' && " + expected) == "true") return;
                    await Task.Delay(35, token);
                }
                throw new InvalidOperationException($"Unexpected panel registrations at {path}, enabled={enabled}.");
            }
        }
        finally
        {
            window.CloseRequested();
            app.Prefs.UserScripts = previous;
            await app.ReloadPageScripts();
        }
    }
}
