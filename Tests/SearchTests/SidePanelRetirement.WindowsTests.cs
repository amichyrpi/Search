using System.Windows.Automation;
using Microsoft.Web.WebView2.Wpf;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static void ShowPanelFixture(BrowserWindow window)
    {
        window.ShowActivated = window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Top = window.Left = -30000;
        window.Show();
    }

    private static async Task ExercisePanelLifecycle(App app, string origin, CancellationToken token)
    {
        Check(app.IsTest && new Uri(origin).IsLoopback, "Use only disposable windows and local panels.");
        var prefs = app.Prefs;
        var saved = (prefs.CloseButton, prefs.PrivateTabsInSeparateWindow, prefs.ProfilesInOneWindow,
            prefs.SaveHistory, prefs.RestoreSession, prefs.UsesSpaces);
        prefs.PrivateTabsInSeparateWindow = prefs.ProfilesInOneWindow = prefs.SaveHistory = prefs.RestoreSession = false;
        prefs.UsesSpaces = true;
        var first = app.OpenWindow(new WindowSession { Width = 1080, Height = 750 }, show: false);
        var space = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N") };
        var second = app.OpenWindow(new WindowSession { Width = 1080, Height = 750,
            Spaces = [space], SpaceId = space.Id }, show: false);
        ShowPanelFixture(first);
        ShowPanelFixture(second);
        try
        {
            ExerciseScriptLittleWindow(app);
            await ExerciseScriptProfiles(app, first, second, token);
            var (tab, panel) = await Open(first, "/panel-first");
            await ExercisePanelKeys(first, tab, panel, origin, token);
            var (_, otherPanel) = await Open(second, "/panel-second");
            var otherCore = otherPanel.CoreWebView2!;
            var hidden = first.OpenTab(origin + "/panel-private", isPrivate: true);
            await Idle(first, token);
            Check(hidden.Private && !panel.IsVisible && panel.CoreWebView2 is { IsMuted: true } &&
                first.WebPanelCommands().Single().Item1 == "Close Side Panel",
                "A private foreground tab holds the regular panel out of view and mutes it.");
            first.CloseRequested();
            await Idle(second, token);
            Check(first.IsClosed && !first.CloseWebPanel() && first.WebPanelCommands().Count == 0 &&
                Panel(second) == otherPanel && otherCore.Source == origin + "/panel-second",
                "Retiring a window releases even a held panel and leaves the other window intact.");

            // Windows retains its last controller when the close button hides the window.
            prefs.CloseButton = WindowAction.MinimizeToTray;
            second.Close();
            Check(!second.IsVisible && !second.IsClosed, "Tray close retains the last window.");
            second.Show();
            await Idle(second, token);
            Check(Panel(second) == otherPanel && otherPanel.CoreWebView2 == otherCore &&
                otherCore.Source == origin + "/panel-second", "Restoring from the tray preserves the panel page.");
        }
        finally
        {
            if (!first.IsClosed) first.CloseRequested();
            if (!second.IsClosed) second.CloseRequested();
            (prefs.CloseButton, prefs.PrivateTabsInSeparateWindow, prefs.ProfilesInOneWindow,
                prefs.SaveHistory, prefs.RestoreSession, prefs.UsesSpaces) = saved;
        }

        static WebView2CompositionControl? Panel(BrowserWindow window) =>
            VisualChildren(window).OfType<DockPanel>().FirstOrDefault(view => view.IsVisible &&
                AutomationProperties.GetAutomationId(view) == "WebsiteSidePanel") is { } view
                ? VisualChildren(view).OfType<WebView2CompositionControl>().Single() : null;

        async Task<(TabPage, WebView2CompositionControl)> Open(BrowserWindow window, string path)
        {
            var tab = window.OpenTab(origin + path);
            var page = window.GetPage(tab);
            await WaitFor(page, path, token);
            window.ShowWebPanel(tab);
            for (var n = 0; n < 300; n++)
            {
                if (Panel(window) is { CoreWebView2: { } web } panel && web.Source == origin + path &&
                    await web.ExecuteScriptAsync("document.readyState").WaitAsync(token) == "\"complete\"") return (page, panel);
                await Task.Delay(35, token);
            }
            throw new InvalidOperationException("The disposable website panel did not finish loading.");
        }
    }
}
