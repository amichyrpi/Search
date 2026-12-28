using System.Windows.Automation;
using Kind = Microsoft.Web.WebView2.Core.CoreWebView2PermissionKind;
using State = Microsoft.Web.WebView2.Core.CoreWebView2PermissionState;

namespace Search.Windows;

internal static partial class SmokeTest
{
    // Test the font enumeration boundary available to WebView2. No installed
    // font names are read. CSS font-family resolution is a separate capability.
    private static async Task CheckLocalFontAccess(App app, BrowserWindow window, TabPage regular,
        string origin, CancellationToken token)
    {
        var previous = app.Prefs.PrivateTabsInSeparateWindow;
        app.Prefs.PrivateTabsInSeparateWindow = false;
        try
        {
            await CheckPage(regular);
            // Opt in separately to diagnose the runtime's CSS local() emulation.
            if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_LOCAL_FONT_PREVIEW") is "1" or "fresh")
                await CheckLocalFontPreview(regular, token,
                    Environment.GetEnvironmentVariable("SEARCH_SMOKE_LOCAL_FONT_PREVIEW") == "fresh");
            var tab = window.OpenTab(origin + "/private-fonts", isPrivate: true);
            var page = window.GetPage(tab);
            await WaitFor(page, "/private-fonts", token);
            Check(tab.Private && page.RuntimeProfile != regular.RuntimeProfile, "Font permission probes need distinct stores.");
            await CheckPage(page);
        }
        finally { app.Prefs.PrivateTabsInSeparateWindow = previous; }

        async Task CheckPage(TabPage page)
        {
            var profile = page.Core!.Profile;
            var decisions = await profile.GetNonDefaultPermissionSettingsAsync().WaitAsync(token);
            Check(!decisions.Any(item => item.PermissionKind == Kind.LocalFonts && item.PermissionState == State.Allow),
                "A new page must not start with a saved font-enumeration grant.");
            (bool Allow, bool Keep)? reply = null;
            page.AskPermission(new Uri(origin), Kind.LocalFonts, (allow, keep) => reply = (allow, keep));
            Check(page.PermissionPending && reply == null && VisualChildren(window).OfType<Border>().Any(view =>
                AutomationProperties.GetName(view) == origin + " wants to list the fonts installed on your device"),
                "A page must explain local font enumeration and identify its origin.");
            Check(page.CancelPermission() && reply is (false, false),
                "Dismissal declines local font enumeration without creating a persistent rule.");
        }
    }

    // Exercise the WebView2 command used by Developer Lite without enumerating
    // fonts, requesting font access, or changing the user's system settings.
    private static async Task CheckLocalFontPreview(TabPage page, CancellationToken token, bool fresh)
    {
        var core = page.Core!;
        await core.CallDevToolsProtocolMethodAsync("DOM.enable", "{}").WaitAsync(token);
        await core.CallDevToolsProtocolMethodAsync("CSS.enable", "{}").WaitAsync(token);
        try
        {
            await CheckLocal(true);
            await CheckLocal(false);
            await CheckLocal(true);
        }
        finally
        {
            await core.CallDevToolsProtocolMethodAsync("CSS.setLocalFontsEnabled", """{"enabled":true}""");
        }

        async Task CheckLocal(bool enabled)
        {
            await core.CallDevToolsProtocolMethodAsync("CSS.setLocalFontsEnabled",
                enabled ? """{"enabled":true}""" : """{"enabled":false}""").WaitAsync(token);
            if (fresh)
            {
                var path = "/css-font-" + Guid.NewGuid().ToString("N");
                page.Navigate(new Uri(page.Source!, path));
                await WaitFor(page, path, token);
            }
            await page.Execute("""
                window.fontProbeResult = null;
                (() => {
                    const family = "Fixture" + document.styleSheets.length;
                    const style = document.createElement('style');
                    style.textContent = '@font-face{font-family:' + family + ';src:local("Arial")}';
                    document.head.append(style);
                    document.fonts.load('36px ' + family).then(
                        fonts => window.fontProbeResult = fonts.length === 1 && fonts[0].status === "loaded",
                        () => window.fontProbeResult = false);
                })();
                """);
            await WaitForDocumentCheck(page, "window.fontProbeResult !== null", "The local-font test must finish.", token);
            Check(await page.Execute("window.fontProbeResult") == (enabled ? "true" : "false"),
                $"The isolated developer preview must honor local() source availability, enabled={enabled}.");
        }
    }
}
