using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal sealed partial class BrowserWindow
{
    internal bool CoalescesPageUpdatesForTest()
    {
        if (chromeRefreshPending || EditingChrome) return false;
        for (var n = 0; n < 128; n++) QueuePageChrome();
        return chromeRefreshPending;
    }

    internal bool PageUpdatePendingForTest => chromeRefreshPending;
}

internal static partial class SmokeTest
{
    private static async Task ExerciseNotificationTarget(App app, string origin, CancellationToken token)
    {
        Check(app.IsTest && new Uri(origin).IsLoopback, "A notification fixture needs a local isolated profile.");
        var space = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N") };
        var host = app.OpenWindow(new WindowSession { Spaces = [space], SpaceId = space.Id }, show: false);
        try
        {
            ShowCloakedFixture(host);
            var first = host.GetPage(host.OpenTab(origin + "/first-sender"));
            await WaitFor(first, "/first-sender", token);
            var second = host.GetPage(host.OpenTab(origin + "/second-sender"));
            await WaitFor(second, "/second-sender", token);
            await Idle(host, token);
            Check(host.CoalescesPageUpdatesForTest(), "A burst of page changes waits for one rendering pass.");
            await Idle(host, token);
            Check(!host.PageUpdatePendingForTest, "No extra page refresh remains pending after layout.");

            var arrivals = new List<(CoreWebView2? Sender, string Origin, CoreWebView2Notification Message)>();
            // Handle every event ourselves before authorizing the disposable
            // origin. Nothing is posted to Windows or the notification center.
            void Intercept(object? sender, CoreWebView2NotificationReceivedEventArgs args)
            {
                args.Handled = true;
                arrivals.Add((sender as CoreWebView2, args.SenderOrigin, args.Notification));
            }
            var one = first.Core!;
            var two = second.Core!;
            one.NotificationReceived += Intercept;
            two.NotificationReceived += Intercept;
            try
            {
                await two.Profile.SetPermissionStateAsync(CoreWebView2PermissionKind.Notifications, origin,
                    CoreWebView2PermissionState.Allow).WaitAsync(token);
                foreach (var page in new[] { first, second })
                {
                    arrivals.Clear();
                    await page.Execute("""
                        window.clickedSender = false;
                        window.senderProbe = new Notification('Local test');
                        senderProbe.onclick = event => {
                          event.preventDefault();
                          window.clickedSender = true;
                        };
                        """);
                    await Poll(() => arrivals.Count == 1 ? page : null, token, "A synthetic notification was not intercepted.");
                    var item = arrivals.Single();
                    Check(item.Sender == page.Core && item.Origin.TrimEnd('/') == origin,
                        "A notification retains its own tab's WebView2 and origin.");
                    item.Message.ReportShown();
                    item.Message.ReportClicked();
                    await WaitForDocumentCheck(page, "window.clickedSender === true", "The sender receives its own click.", token);
                    Check(await (page == first ? second : first).Execute("!!window.clickedSender") == "false",
                        "The other same-origin tab did not receive the click.");
                    await page.Execute("window.clickedSender = false");
                }
            }
            finally
            {
                await two.Profile.SetPermissionStateAsync(CoreWebView2PermissionKind.Notifications, origin,
                    CoreWebView2PermissionState.Default);
                one.NotificationReceived -= Intercept;
                two.NotificationReceived -= Intercept;
            }
            await CheckLocalFontAccess(app, host, second, origin, token);
        }
        finally { host.CloseRequested(); }
    }
}
