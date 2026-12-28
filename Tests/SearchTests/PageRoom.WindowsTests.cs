namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExercisePageRoom(App app, string origin, CancellationToken token)
    {
        var window = app.OpenWindow(new WindowSession { Width = 900, Height = 600 }, show: false);
        window.ShowActivated = window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -25000;
        window.Show();
        try
        {
            await Idle(window, token);
            var root = (FrameworkElement)window.Content;
            void SizeTo(int width, int height)
            {
                window.Width = width;
                window.Height = height;
                window.UpdateLayout();
                Check(Math.Abs(root.ActualWidth - Math.Max(width, window.MinWidth)) <= 1 &&
                      Math.Abs(root.ActualHeight - Math.Max(height, window.MinHeight)) <= 1,
                    $"The browser fills {width} x {height} within the work-area minimum. Actual {root.RenderSize}.");
            }

            Check(window.MinWidth == Math.Min(640, SystemParameters.WorkArea.Width) &&
                  window.MinHeight == Math.Min(420, SystemParameters.WorkArea.Height),
                "A regular browser reserves 640 by 420 unless the display is smaller.");
            for (int step = 1; step <= 10; step++)
                SizeTo(900 + step * 60, 600 + step * 34);
            SizeTo(300, 200);
            SizeTo(900, 600);

            var first = window.OpenTab(origin + "/page-room-first");
            var page = window.GetPage(first);
            await WaitFor(page, "/page-room-first", token);
            await ExpectVisibility("visible");
            var other = window.GetPage(window.OpenTab(origin + "/page-room-other"));
            await WaitFor(other, "/page-room-other", token);
            await ExpectVisibility("hidden");
            window.Select(first);
            await ExpectVisibility("visible");

            var lazy = app.Prefs.LazyTabs;
            var turns = app.BackgroundLoads;
            try
            {
                app.Prefs.LazyTabs = true;
                var deferred = window.OpenTab(origin + "/page-room-lazy", foreground: false);
                Check(!window.HasLivePage(deferred), "Lazy tabs do not consume a load slot.");
                app.Prefs.LazyTabs = false;
                var pages = new List<TabPage>();
                for (int i = 0; i < turns.Limit + 3; i++)
                {
                    var tab = window.OpenTab(origin + "/page-room-burst-" + i, foreground: false);
                    pages.Add(window.GetPage(tab));
                }
                Check(turns.LoadingCount == Math.Clamp(Environment.ProcessorCount / 2, 2, 8) &&
                    turns.WaitingCount == 3 && pages.TakeLast(3).All(item => item.Core == null),
                    "A burst of background pages queues excess controllers without starting them.");
                window.PageAskedToClose(pages[^2]);
                Check(turns.WaitingCount == 2 && pages[^2].IsDisposed,
                    "Closing a queued page removes it before creating a controller.");
                window.Select(pages[^1].Tab);
                Check(turns.WaitingCount == 1, "Selecting a waiting page bypasses the background limit.");
                window.Select(pages[0].Tab);
                Check(turns.WaitingCount == 0, "Showing a loading page releases its turn to the next page.");
                for (int retry = 0; retry < 300; retry++)
                {
                    if (pages.Select((item, index) => item.IsDisposed || !item.Loading &&
                        item.Source?.AbsolutePath == "/page-room-burst-" + index).All(ready => ready)) break;
                    await Task.Delay(50, token);
                }
                for (int i = 0; i < pages.Count; i++)
                {
                    var item = pages[i];
                    if (i == pages.Count - 2) continue;
                    Check(!item.IsDisposed && !item.Loading && item.Source?.AbsolutePath == "/page-room-burst-" + i,
                        $"Burst {i} must navigate once admitted. Source {item.Source}, loading {item.Loading}, disposed {item.IsDisposed}, " +
                        $"tab {item.Tab.Url}, core {item.Core?.Source}, suspended {item.Core?.IsSuspended}, " +
                        $"notice {string.Join(" ", VisualChildren(item.View).OfType<TextBlock>().Select(text => text.Text))}.");
                }
                Check(turns.WaitingCount == 0 && turns.LoadingCount == 0,
                    "The queue is empty after every navigation finishes.");
            }
            finally
            {
                app.Prefs.LazyTabs = lazy;
            }

            async Task ExpectVisibility(string expected)
            {
                for (int i = 0; i < 80; i++)
                {
                    if (await page.Execute("document.visibilityState") == $"\"{expected}\"") return;
                    await Task.Delay(25, token);
                }
                throw new InvalidOperationException($"A page switched into or out of the browser should become {expected}.");
            }
        }
        finally
        {
            window.Close();
        }
    }
}
