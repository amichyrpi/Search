using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal static partial class SmokeTest
{
    // The test runtime maps this single .test hostname to ~NOTFOUND inside Chromium.
    private static async Task ExerciseDNSRetry(App app, CancellationToken token)
    {
        Check(app.IsTest, "DNS retries require the isolated WebView2 test profile.");
        Check(Enum.GetValues<CoreWebView2WebErrorStatus>().Where(TabPage.IsLookupFailure)
            .SequenceEqual([CoreWebView2WebErrorStatus.HostNameNotResolved]),
            "Only a DNS lookup failure qualifies. Timeouts, refused connections and cancellations never do.");
        const string origin = "https://retry.parity.test";
        const string cancelled = origin + "/cancel";
        const string guess = origin + "/unknown";
        const string retry = origin + "/retry";
        var tab = new Tab { Url = cancelled };
        var space = new Workspace { Tabs = [tab], ActiveId = tab.Id, Profile = "Profile-" + Guid.NewGuid().ToString("N") };
        var window = app.OpenWindow(new WindowSession { SpaceId = space.Id, Spaces = [space] }, show: false);
        window.ShowActivated = window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -30000;
        window.Show();
        try
        {
            var page = window.GetPage(tab);
            await page.StartAsync().WaitAsync(token);
            var core = page.Core ?? throw new InvalidOperationException("The DNS test could not initialize WebView2.");
            var requests = new Dictionary<ulong, string>();
            var failures = new List<string>();
            var trace = new List<string>();
            var accepted = new List<string>();
            bool Says(string message) => VisualChildren(page.View).OfType<TextBlock>()
                .Any(label => label.IsVisible && label.Text == message);
            async Task Until(Func<bool> ready, string assertion)
            {
                for (var n = 0; n < 800 && !ready(); n++) await Task.Delay(25, token);
                Check(ready(), $"{assertion} Source {core.Source}. Events {string.Join(", ", trace)}");
            }
            void Starting(object? sender, CoreWebView2NavigationStartingEventArgs args)
            {
                // WebView2 can emit WebResourceRequested even for its own cancelled
                // error-page reload. Count navigations the browser actually lets through.
                if (!args.Cancel) accepted.Add(args.Uri);
                requests[args.NavigationId] = args.Uri;
                trace.Add($"start {args.NavigationId} {args.Uri} {args.NavigationKind} {args.IsRedirected} user {args.IsUserInitiated} cancelled {args.Cancel}");
            }
            void Completed(object? sender, CoreWebView2NavigationCompletedEventArgs args)
            {
                trace.Add($"finish {args.NavigationId} {args.WebErrorStatus}");
                if (!args.IsSuccess && args.WebErrorStatus == CoreWebView2WebErrorStatus.HostNameNotResolved &&
                    requests.TryGetValue(args.NavigationId, out var url)) failures.Add(url);
            }
            core.NavigationStarting += Starting;
            core.NavigationCompleted += Completed;
            try
            {
                await Until(() => Says(DNSRetry.Trying), "The initial lookup failure must start the retry timer.");
                var previous = accepted.Count;
                var previousFailures = failures.Count;
                window.Navigate(guess, guess: new Uri(guess), typed: true);
                await Until(() => Says(DNSRetry.GaveUp) && failures.Contains(guess),
                    "A guessed host with no visits should fail without a retry.");
                await Task.Delay(1350, token);
                Check(accepted.Count == previous + 1 && accepted.Last() == guess &&
                    failures.Count == previousFailures + 1 && Says(DNSRetry.GaveUp),
                    "Leaving the failed page cancels its pending navigation, and the unknown guess is not retried. " + string.Join(", ", trace) + $" notice {Says(DNSRetry.GaveUp)}");

                window.Navigate(retry);
                int Attempts() => accepted.Count(url => url == retry);
                int Failed() => failures.Count(url => url == retry);
                await Until(() => Failed() == 1 && Says(DNSRetry.Trying), "The explicit URL should be retried.");
                var other = window.OpenTab();
                await Task.Delay(1350, token);
                Check(window.Active == other && Attempts() == 1, "The timer cannot reload an out-of-sight page.");
                window.Select(tab);
                await Until(() => Failed() == 2 && Says(DNSRetry.Trying), "Showing the page should resume its waiting retry.");
                // Let the three-second timer run, then signal restored connectivity
                // during the eight-second wait without changing the machine's network.
                await Until(() => Failed() == 3 && Says(DNSRetry.Trying), "The timer fires without a network event.");
                var started = System.Diagnostics.Stopwatch.StartNew();
                page.NetworkRestored();
                page.NetworkRestored();
                await Until(() => Failed() == 4 && Says(DNSRetry.GaveUp),
                    "Three automatic retries should finish on the terminal lookup error.");
                Check(started.Elapsed < TimeSpan.FromSeconds(6), "A restored connection bypasses the eight-second wait.");
                Check(Attempts() == 4 && window.Active == tab && space.Tabs.Count == 2,
                    "The initial request and three DNS retries use the same tab and destination.");
                await page.ReloadForNavigation(false);
                await Until(() => Attempts() == 5, "Manual reload still works after the retry limit.");
            }
            finally
            {
                core.NavigationStarting -= Starting;
                core.NavigationCompleted -= Completed;
            }
        }
        finally { window.CloseRequested(); }
    }
}
