using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Windows.Automation;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseAppSites(App app, CancellationToken token)
    {
        Check(app.IsTest, "App links require the isolated smoke profile.");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(35));
        token = limit.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var serving = Serve(listener, token);
        var origin = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        var space = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N") };
        var window = app.OpenWindow(new WindowSession { Spaces = [space], SpaceId = space.Id }, show: false);
        var prefs = app.Prefs;
        var saved = (prefs.AppSites, prefs.PrivateTabsInSeparateWindow, prefs.SettingsPage,
            prefs.CloseTabAfterApp, app.DefaultAssociationForTest, app.OpenAppForTest);
        // WebView2 raises LaunchingExternalUriScheme only for a registered
        // protocol. Intercept the Calculator protocol before Windows sees it.
        const string link = "calculator://join/session";
        var deliveries = new List<Uri>();
        var executable = @"W:\Fixture\Meeting.exe";
        try
        {
            prefs.AppSites = [];
            prefs.PrivateTabsInSeparateWindow = false;
            app.OpenAppForTest = deliveries.Add;
            app.DefaultAssociationForTest = (scheme, field) => scheme != "calculator" ? null : field switch
            {
                DefaultBrowser.AssociationString.ProgId => "Fixture.Meeting",
                DefaultBrowser.AssociationString.FriendlyAppName => "Meeting",
                DefaultBrowser.AssociationString.Executable => executable,
                _ => null
            };
            window.ShowActivated = window.ShowInTaskbar = false;
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = window.Top = -30000;
            window.Show();
            var regular = window.GetPage(window.OpenTab(origin + "/regular"));
            await Click(regular, prompt: true);
            await Answer(regular, open: false);
            Check(deliveries.Count == 0 && prefs.AppSites.Count == 0, "Cancel cannot save a ticked allowance.");
            await Click(regular, prompt: true);
            executable = @"W:\Fixture\Different.exe";
            await Answer(regular, open: true);
            Check(deliveries.Count == 0 && prefs.AppSites.Count == 0,
                "Changing the association while consent is pending invalidates the question.");
            executable = "";
            await Click(regular, prompt: true);
            await Answer(regular, open: true, offer: false);
            Check(deliveries.Single().AbsoluteUri == link && prefs.AppSites.Count == 0,
                "An app without a stable identity can be opened once but cannot be remembered.");
            deliveries.Clear();
            executable = @"W:\Fixture\Meeting.exe";
            await Click(regular, prompt: true);
            await Answer(regular, open: true, remember: false);
            Check(deliveries.Single().AbsoluteUri == link && prefs.AppSites.Count == 0,
                "Approving the link alone leaves the next question in place.");
            deliveries.Clear();
            await Click(regular, prompt: true);
            await Answer(regular, open: true);
            Check(deliveries.Single().AbsoluteUri == link && prefs.AppSites.Single().Site == "127.0.0.1",
                "Only the approved Windows app receives the link.");
            await Click(regular, prompt: false);
            executable = @"W:\Fixture\Replacement.exe";
            await Click(regular, prompt: true);
            await Answer(regular, open: false);
            Check(deliveries.Count == 2, "Replacing the handler under the same name and ProgID requires new consent.");
            window.ShowSettingsCategory("Privacy");
            await Idle(window, token);
            var remove = VisualChildren(window).OfType<Button>().Single(button =>
                AutomationProperties.GetName(button) == "Remove 127.0.0.1 permission to open Meeting");
            remove.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, remove));
            await Idle(window, token);
            Check(prefs.AppSites.Count == 0, "Privacy Settings revokes the exact app grant.");
            window.CloseSettings();
            var own = window.GetPage(window.OpenTab(origin + "/regular", isPrivate: true));
            await Click(own, prompt: true);
            await Answer(own, open: true);
            await Click(own, prompt: false);
            var another = window.GetPage(window.OpenTab(origin + "/regular", isPrivate: true));
            await Click(another, prompt: true);
            await Answer(another, open: false);
            Check(deliveries.Count == 4 && prefs.AppSites.Count == 0, "A private allowance stays in the initiating tab.");

            prefs.CloseTabAfterApp = true;
            var linked = window.OpenPageLink(regular.Tab, new Uri(origin + "/regular"), foreground: true, controlClick: false);
            var linkedPage = window.GetPage(linked);
            await Click(linkedPage, prompt: true);
            await Answer(linkedPage, open: true, remember: false);
            for (var n = 0; n < 100 && window.CurrentTabs.Contains(linked); n++) await Task.Delay(20, token);
            Check(!window.CurrentTabs.Contains(linked), "A successful app handoff closes its link-opened leftover tab when enabled.");

            prefs.CloseTabAfterApp = false;
            var kept = window.OpenPageLink(regular.Tab, new Uri(origin + "/regular"), foreground: true, controlClick: false);
            var keptPage = window.GetPage(kept);
            await Click(keptPage, prompt: true);
            await Answer(keptPage, open: true, remember: false);
            Check(window.CurrentTabs.Contains(kept), "Turning off close-after-app leaves the link-opened tab in place.");
        }
        finally
        {
            limit.Cancel();
            (prefs.AppSites, prefs.PrivateTabsInSeparateWindow, prefs.SettingsPage, prefs.CloseTabAfterApp,
                app.DefaultAssociationForTest, app.OpenAppForTest) = saved;
            window.CloseRequested();
            try { await serving; }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }

        async Task Click(TabPage page, bool prompt)
        {
            await WaitFor(page, "/regular", token);
            var intercepted = false;
            void External(object? sender, CoreWebView2LaunchingExternalUriSchemeEventArgs args)
            {
                intercepted = args.Cancel && args.Uri == link;
                args.Cancel = true;
            }
            page.Core!.LaunchingExternalUriScheme += External;
            await page.Execute($"document.body.innerHTML = '<a href=\"{link}\" style=\"position:fixed;inset:0;display:block\">Join</a>'");
            var count = deliveries.Count;
            foreach (var type in new[] { "mousePressed", "mouseReleased" })
                await page.Core!.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent",
                    JsonSerializer.Serialize(new { type, x = 25, y = 25, button = "left", clickCount = 1 })).WaitAsync(token);
            for (var attempt = 0; !page.PermissionPending && deliveries.Count == count && attempt < 120; attempt++)
                await Task.Delay(25, token);
            await Idle(window, token);
            page.Core.LaunchingExternalUriScheme -= External;
            Check(intercepted, "Search intercepts WebView2's external protocol event before Windows can open an app.");
            Check(page.PermissionPending == prompt && deliveries.Count == count + (prompt ? 0 : 1),
                $"Unexpected app routing after {count} deliveries. Expected prompt={prompt}, saw {page.PermissionPending}.");
        }

        async Task Answer(TabPage page, bool open, bool offer = true, bool remember = true)
        {
            var box = VisualChildren(page.View).OfType<CheckBox>().SingleOrDefault();
            Check((box != null) == offer, "Only a known site and identifiable app offer an allowance.");
            if (box != null)
            {
                Check(box.IsChecked == false && AutomationProperties.GetName(box) ==
                    AppSites.Offer("127.0.0.1", "Meeting", page.Tab.Private), "The grant starts clear and describes its lifetime.");
                box.IsChecked = remember;
            }
            var button = VisualChildren(page.View).OfType<Button>().Single(button =>
                AutomationProperties.GetName(button) == (open ? "Open app" : "Cancel opening app"));
            while (!button.IsEnabled) await Task.Delay(30, token);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
            await Idle(window, token);
        }
    }
}
