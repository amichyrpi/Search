using System.Text.Json;
using System.Windows.Automation;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseWebPanel(App app, string origin, CancellationToken token)
    {
        if (!app.IsTest || !new Uri(origin).IsLoopback)
            throw new InvalidOperationException("Side panel tests require local pages.");

        var prefs = app.Prefs;
        var defaults = new Preferences();
        Check(!defaults.PanelBeside && !defaults.PanelToolbar,
            "Both Side Panel toolbar choices default to off.");
        foreach (var id in new[] { "address.panelBeside", "address.panelToolbar" })
            Check(WpfSettings.SearchEntries.Single(entry => entry.Id == id).Page == "Appearance",
                $"{id} is present in the Appearance settings index.");
        Check(WebPanelSites.Target("example.com") is { Scheme: "https", Host: "example.com" } &&
            WebPanelSites.Target("http://example.com/a")?.AbsoluteUri == "http://example.com/a" &&
            WebPanelSites.Editable(null) == "", "The panel toolbar accepts web addresses and handles a missing address.");
        foreach (var rejected in new[] { "javascript:alert(1)", "javascript://%0aalert(1)", "file:///etc/passwd",
            "data:text/html,<b>hi</b>", "search://settings", "about:blank", "webkit-extension://abc/page.html",
            "ftp://example.com", "hello world", "" })
            Check(WebPanelSites.Target(rejected) == null, $"The panel toolbar rejects {rejected}.");
        var saved = (prefs.Layout, prefs.Sidebar, prefs.SidebarOnRight, prefs.Narrowed, prefs.HideSidebarUntilHover,
            prefs.AlwaysShowAddress, prefs.AddressAbovePage, prefs.PaneToolbars, prefs.PanelBeside,
            prefs.PanelToolbar, prefs.PrivateTabsInSeparateWindow, prefs.GlobalPrivacyControl, prefs.KeepClosedWebPanel,
            prefs.SleepTabs);
        prefs.KeepClosedWebPanel = false;
        prefs.Layout = TabLayout.Sidebar;
        prefs.Sidebar = SidebarState.Full;
        prefs.SidebarOnRight = prefs.Narrowed = prefs.HideSidebarUntilHover = prefs.PaneToolbars = false;
        prefs.PanelBeside = prefs.PanelToolbar = prefs.PrivateTabsInSeparateWindow = false;
        prefs.AlwaysShowAddress = prefs.AddressAbovePage = prefs.GlobalPrivacyControl = true;

        var profile = "Profile-" + Guid.NewGuid().ToString("N");
        var firstSpace = new Workspace { Profile = profile };
        var sameProfile = new Workspace { Profile = profile };
        var otherProfile = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N") };
        var window = app.OpenWindow(new WindowSession
        {
            Width = 1080, Height = 720, SpaceId = firstSpace.Id, Spaces = [firstSpace, sameProfile, otherProfile]
        });
        var library = window.Library;
        var start = origin + "/side-panel-start";
        var next = origin + "/side-panel-next";
        var popup = origin + "/side-panel-click";

        T? Element<T>(string id) where T : FrameworkElement => VisualChildren(window).OfType<T>()
            .FirstOrDefault(element => element.IsVisible && AutomationProperties.GetAutomationId(element) == id);
        WebView2CompositionControl? Panel() => Element<DockPanel>("WebsiteSidePanel") is { } view
            ? VisualChildren(view).OfType<WebView2CompositionControl>().Single() : null;
        Button Tool(string name) => VisualChildren(window).OfType<Button>().Single(button =>
            button.IsVisible && AutomationProperties.GetName(button) == name);
        async Task Refresh()
        {
            window.RefreshPreferences();
            await Idle(window, token);
        }
        async Task<string> Evaluate(CoreWebView2 core, string expression)
        {
            // ExecuteScriptAsync provides user activation, including when a test runs it.
            var value = await core.CallDevToolsProtocolMethodAsync("Runtime.evaluate",
                JsonSerializer.Serialize(new { expression, returnByValue = true, userGesture = false })).WaitAsync(token);
            using var result = JsonDocument.Parse(value);
            return result.RootElement.GetProperty("result").TryGetProperty("value", out var raw) ? raw.GetRawText() : "";
        }
        async Task WaitPanel(string expected)
        {
            for (var n = 0; n < 120; n++)
            {
                if (Panel()?.CoreWebView2 is { } core && core.Source == expected &&
                    await Evaluate(core, "Boolean(document.body)") == "true") return;
                await Task.Delay(35, token);
            }
            throw new InvalidOperationException("The Side Panel did not load " + expected);
        }

        try
        {
            var tab = window.OpenTab(start);
            var normal = window.GetPage(tab);
            await WaitFor(normal, "/side-panel-start", token);
            await normal.Execute("document.cookie='sidePanelProfile=1; Path=/'");
            var count = window.CurrentTabs.Count();

            window.WebPanelCommands().Single(item => item.Item1 == "Keep This Page in Side Panel").Item2!();
            Check(library.OwnPanelSites.Single().Url == start, "Keep This Page saves the website in the current profile.");
            Check(!window.WebPanelCommands().Any(item => item.Item1 == "Keep This Page in Side Panel"),
                "A saved website can only appear once in the Side Panel menu.");

            window.ShowWebPanel(tab);
            await WaitPanel(start);
            var panel = Panel()!;
            var web = panel.CoreWebView2!;
            Check(web.Profile.ProfileName == profile && !web.Profile.IsInPrivateModeEnabled &&
                (await Evaluate(web, "document.cookie")).Contains("sidePanelProfile=1"),
                "The panel signs in using the current regular profile.");
            Check(await Evaluate(web, "navigator.globalPrivacyControl === true") == "true" &&
                !web.Settings.AreHostObjectsAllowed && !web.Settings.IsWebMessageEnabled,
                "The panel sends the privacy signal and has no access to the browser host.");
            Check(window.Active == tab && window.CurrentTabs.Count() == count &&
                window.Capture().Spaces.SelectMany(space => space.Tabs).Count(item => item.Url == start) == 1,
                "Opening the panel keeps the foreground tab and session tab list.");

            var originalTop = Element<DockPanel>("WebsiteSidePanel")!.TranslatePoint(new Point(), window).Y;
            prefs.PanelBeside = true;
            await Refresh();
            Check(Element<DockPanel>("WebsiteSidePanel")!.TranslatePoint(new Point(), window).Y < originalTop &&
                Element<DockPanel>("WebsiteSidePanelHeading") != null && Element<TextBox>("WebsiteSidePanelAddress") == null,
                "The panel reaches the top of the page's toolbar and initially uses its heading.");
            prefs.PanelToolbar = true;
            await Refresh();
            var toolbar = Element<DockPanel>("WebsiteSidePanelToolbar")!;
            var main = Element<Border>("PageToolbar")!;
            Check(Math.Abs(main.TranslatePoint(new Point(), window).Y - toolbar.TranslatePoint(new Point(), window).Y) <= 1,
                "The panel navigation toolbar aligns with the page toolbar.");

            var field = Element<TextBox>("WebsiteSidePanelAddress")!;
            void Type(string text)
            {
                field.Text = text;
                field.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window)!,
                    Environment.TickCount, Key.Enter) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            }
            Type("file:///W:/example.html");
            Check(web.Source == start && tab.Url == start, "The panel address field refuses local files.");
            Type(next);
            await WaitPanel(next);
            Check(tab.Url == start && Tool("Side panel back").IsEnabled, "The panel address has its own navigation history.");
            Tool("Side panel back").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitPanel(start);
            Tool("Side panel forward").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitPanel(next);

            var longOrigin = $"https://{new string('a', 60)}.{new string('b', 60)}.toolbar.test";
            var longUrl = longOrigin + "/arrived?keep=1";
            var filter = longOrigin + "/*";
            web.AddWebResourceRequestedFilter(filter, CoreWebView2WebResourceContext.All);
            web.WebResourceRequested += RespondToLongSite;
            try
            {
                Type(longUrl);
                await WaitPanel(longUrl);
                await Idle(window, token);
                Check(!field.IsKeyboardFocusWithin && field.Text.EndsWith(".toolbar.test", StringComparison.Ordinal) &&
                    field.HorizontalOffset > 0 &&
                    field.HorizontalOffset >= field.ExtentWidth - field.ViewportWidth - 1,
                    "The resting address scrolls to the end of a long site.");
                field.Focus();
                await Idle(window, token);
                Check(field.IsKeyboardFocusWithin && field.Text == longUrl && field.SelectedText == longUrl,
                    "Focusing the panel address selects the full URL that arrived.");
                Type(next);
                await WaitPanel(next);
            }
            finally
            {
                web.WebResourceRequested -= RespondToLongSite;
                web.RemoveWebResourceRequestedFilter(filter, CoreWebView2WebResourceContext.All);
            }

            void RespondToLongSite(object? sender, CoreWebView2WebResourceRequestedEventArgs args)
            {
                if (!args.Request.Uri.StartsWith(longOrigin + "/", StringComparison.Ordinal)) return;
                args.Response = web.Environment.CreateWebResourceResponse(
                    new MemoryStream("<!doctype html><title>Panel toolbar fixture</title>"u8.ToArray()),
                    200, "OK", "Content-Type: text/html; charset=utf-8");
            }

            Check(await Evaluate(web, "navigator.userActivation.isActive") == "false",
                "Applying browser styles to the panel must not grant a script user activation.");
            await Evaluate(web, "window.open('/side-panel-unprompted', '_blank') === null");
            await Idle(window, token);
            Check(window.CurrentTabs.Count() == count, "A script cannot open an unsolicited tab from the panel.");
            var filterState = (prefs.Shield, prefs.UsesCustomFilters, prefs.CustomFilters);
            try
            {
                prefs.Shield = prefs.UsesCustomFilters = true;
                prefs.CustomFilters = "/side-panel-blocked$popup\n/typed-final";
                await app.Filters.Update(prefs, cacheOnly: true).WaitAsync(token);
                var attempted = false;
                void ObservePopup(object? sender, CoreWebView2NewWindowRequestedEventArgs args) =>
                    attempted = args.IsUserInitiated && args.Uri == origin + "/side-panel-blocked";
                web.NewWindowRequested += ObservePopup;
                try
                {
                    await web.CallDevToolsProtocolMethodAsync("Runtime.evaluate",
                        """{"expression":"void window.open('/side-panel-blocked', '_blank')","userGesture":true}""").WaitAsync(token);
                    await Idle(window, token);
                    Check(attempted && window.CurrentTabs.Count() == count,
                        "A user-activated panel popup still respects the same block rules as a regular tab.");
                }
                finally { web.NewWindowRequested -= ObservePopup; }
                var redirect = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                void ObserveRedirect(object? sender, CoreWebView2NavigationStartingEventArgs args)
                {
                    if (args.IsRedirected) redirect.TrySetResult(args.Cancel);
                }
                web.NavigationStarting += ObserveRedirect;
                try
                {
                    web.Navigate(origin + "/side-panel-redirect");
                    Check(await redirect.Task.WaitAsync(TimeSpan.FromSeconds(10), token),
                        "A cross-site panel redirect is checked before the destination is loaded.");
                    await Idle(window, token);
                    Check(web.Source == next, "A blocked redirect keeps the current panel document.");
                }
                finally { web.NavigationStarting -= ObserveRedirect; }
            }
            finally
            {
                (prefs.Shield, prefs.UsesCustomFilters, prefs.CustomFilters) = filterState;
                await app.Filters.Update(prefs, cacheOnly: true).WaitAsync(token);
            }
            await Evaluate(web, """
                const link = document.createElement('a');
                link.href = '/side-panel-click';
                link.target = '_blank';
                link.textContent = 'Open a tab';
                link.style.cssText = 'position:fixed;inset:0;z-index:9999;background:white';
                document.body.replaceChildren(link);
                """);
            foreach (var action in new[] { "mousePressed", "mouseReleased" })
                await web.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent",
                    $$"""{"type":"{{action}}","x":22,"y":22,"button":"left","clickCount":1}""").WaitAsync(token);
            for (var n = 0; n < 100 && window.Active?.Url != popup; n++) await Task.Delay(25, token);
            Check(window.Active?.Url == popup && Panel() == panel && web.Source == next,
                "A new-window link clicked in the panel opens a regular tab and preserves the panel.");

            var shy = window.OpenTab(origin + "/side-panel-private", isPrivate: true);
            await Idle(window, token);
            Check(Panel() == null && !window.CanShowWebPanel(shy), "The website panel is unavailable from a private tab.");
            window.ShowWebPanel(shy);
            window.Select(tab);
            await Idle(window, token);
            Check(Panel() == panel && web.Source == next && library.LastPanelSite == start,
                "The panel returns with its existing address and no private URL was saved.");

            window.ChangeSpace(sameProfile);
            await Idle(window, token);
            Check(Panel() == panel && web.Source == next, "The panel stays in the same profile when switching spaces.");
            window.ChangeSpace(otherProfile);
            await Idle(window, token);
            Check(Panel() == null && window.Library.OwnPanelSites.Count == 0 && window.Library.LastPanelSite == null,
                "Switching profiles closes the panel and keeps its websites in the original profile.");

            window.ChangeSpace(firstSpace);
            window.Select(tab);
            window.ShowWebPanel(tab);
            await WaitPanel(start);
            window.WebPanelCommands().Single(item => item.Item1 == "Remove This Site from Side Panel").Item2!();
            Check(library.OwnPanelSites.Count == 0, "Remove This Site takes the saved website out of the menu.");
            Check(window.CloseWebPanel() && !window.CloseWebPanel() && Panel() == null,
                "Closing the panel removes its WebView and is safe to repeat.");

            prefs.KeepClosedWebPanel = true;
            window.ShowWebPanel(tab);
            await WaitPanel(start);
            var retained = Panel()!;
            var retainedCore = retained.CoreWebView2!;
            await Evaluate(retainedCore, "window.panelSessionMarker = 'retained'");
            Check(window.CloseWebPanel() && Panel() == null && retainedCore.IsMuted,
                "Keeping a closed Side Panel detaches it and mutes its page.");
            window.ShowWebPanel(tab);
            await WaitPanel(start);
            Check(Panel() == retained && await Evaluate(retainedCore, "window.panelSessionMarker") == "\"retained\"",
                "Reopening a retained Side Panel restores its live document.");
            window.CloseWebPanel();
            prefs.KeepClosedWebPanel = false;
            await Refresh();
            window.ShowWebPanel(tab);
            await WaitPanel(start);
            Check(Panel() != retained, "Turning retention off releases the closed page.");

            prefs.KeepClosedWebPanel = true;
            prefs.SleepTabs = true;
            await Refresh();
            window.CloseWebPanel();
            window.ShowWebPanel(tab);
            await WaitPanel(start);
            var pressureRetained = Panel()!;
            var pressureCore = pressureRetained.CoreWebView2!;
            await Evaluate(pressureCore, "window.panelSessionMarker = 'before-pressure'");
            window.CloseWebPanel();
            app.ReleaseKeptPanelsForMemoryPressure(MemoryPressure.Warning);
            Check(pressureCore.IsMuted && Panel() == null,
                "Warning memory pressure leaves the closed Side Panel available for reuse.");
            app.ReleaseKeptPanelsForMemoryPressure(MemoryPressure.Critical);
            Check(Panel() == null && library.LastPanelSite == start,
                "Critical memory pressure releases the retained page but keeps its reopen address.");
            window.ShowWebPanel(tab);
            await WaitPanel(start);
            Check(Panel() != pressureRetained && await Evaluate(Panel()!.CoreWebView2!, "Boolean(window.panelSessionMarker)") == "false",
                "Reopening after critical pressure creates a fresh Side Panel document.");
        }
        finally
        {
            if (!window.IsClosed) window.CloseRequested();
            (prefs.Layout, prefs.Sidebar, prefs.SidebarOnRight, prefs.Narrowed, prefs.HideSidebarUntilHover,
                prefs.AlwaysShowAddress, prefs.AddressAbovePage, prefs.PaneToolbars, prefs.PanelBeside,
                prefs.PanelToolbar, prefs.PrivateTabsInSeparateWindow, prefs.GlobalPrivacyControl, prefs.KeepClosedWebPanel,
                prefs.SleepTabs) = saved;
        }
    }
}
