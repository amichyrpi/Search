namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseDuplicateTabHistory(App app, string origin, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(60));
        token = limit.Token;
        var separate = app.Prefs.PrivateTabsInSeparateWindow;
        app.Prefs.PrivateTabsInSeparateWindow = false;
        try
        {
            await Duplicate(false, false);
            await Duplicate(true, false);
            await Duplicate(false, true);
        }
        finally { app.Prefs.PrivateTabsInSeparateWindow = separate; }

        async Task Duplicate(bool isPrivate, bool sleep)
        {
            const string a = "/duplicate-first", b = "/duplicate-middle", c = "/duplicate-last";
            var source = new Tab { Url = origin + a, Private = isPrivate };
            var space = new Workspace { Tabs = [source], ActiveId = source.Id };
            var window = app.OpenWindow(new WindowSession { SpaceId = space.Id, Spaces = [space] }, show: false);
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.ShowActivated = window.ShowInTaskbar = false;
            window.Top = window.Left = -30000;
            window.Show();
            try
            {
                var page = window.GetPage(source);
                await WaitFor(page, a, token);
                page.Navigate(new Uri(origin + b));
                await WaitFor(page, b, token);
                page.Navigate(new Uri(origin + c));
                await WaitFor(page, c, token);
                page.Back();
                await WaitFor(page, b, token);
                if (isPrivate)
                    await page.Execute("localStorage.setItem('duplicate-test', 'private-store')");
                if (sleep)
                {
                    window.OpenTab();
                    await Idle(window, token);
                    Check(await window.PutToSleep(source, manual: true) == null && page.Core!.IsSuspended,
                        "The background tab sleeps before duplication.");
                    await window.DuplicateTab(source).WaitAsync(token);
                }
                else window.ExecuteCommand("duplicate");
                var copy = await Poll(() => window.Active is { } tab && tab != source && tab.Url == origin + b ? tab : null,
                    token, "Duplicate opens the middle page in its own tab.");
                async Task<TabPage> At(string path)
                {
                    Check(window.Active == copy, "History traversal stays in the duplicate.");
                    var web = window.GetPage(copy);
                    await WaitFor(web, path, token);
                    Check(web.Core!.Profile.IsInPrivateModeEnabled == isPrivate && copy.Private == isPrivate,
                        "The duplicate retains the original privacy scope.");
                    return web;
                }
                var middle = await At(b);
                Check(middle.HasHistory(true) && middle.HasHistory(false) && window.CanStep(true) && window.CanStep(false),
                    "The duplicate retains both directions.");
                if (isPrivate)
                    Check(await middle.Execute("localStorage.getItem('duplicate-test')") == "\"private-store\"",
                        "A private duplicate shares the source's in-memory profile.");
                Check((await middle.ReadSwipeHistory(true)).Single().Url == origin + a &&
                    (await middle.ReadSwipeHistory(false)).Single().Url == origin + c,
                    "The two histories start with the correct previous and next pages.");
                await window.StepPage(false, middle);
                await window.StepPage(true, await At(c));
                await window.StepPage(true, await At(b));
                var first = await At(a);
                Check(!first.HasHistory(true), "No synthetic start page precedes the first page.");
                var history = await first.ReadSwipeHistory(back: false);
                Check(history.Select(entry => entry.Url).SequenceEqual([origin + b, origin + c]),
                    "Swipe history includes the duplicate's unvisited forward entries.");
                await first.GoToSwipeHistory(history[1]);
                var last = await At(c);
                Check(!last.HasHistory(false) && source.Url == origin + b && page.Core!.IsSuspended == sleep,
                    "The source neither traverses nor wakes when its duplicate navigates.");
                await window.StepPage(true, last);
                middle = await At(b);
                middle.Navigate(new Uri(origin + "/duplicate-branch"));
                await WaitFor(middle, "/duplicate-branch", token);
                Check(!window.CanStep(false), "A new page discards the duplicate's old forward branch.");
                if (isPrivate)
                {
                    var separateTab = window.OpenTab(origin + "/duplicate-unrelated", isPrivate: true);
                    var isolated = window.GetPage(separateTab);
                    await WaitFor(isolated, "/duplicate-unrelated", token);
                    Check(await isolated.Execute("localStorage.getItem('duplicate-test')") == "null",
                        "An unrelated private tab never inherits the duplicate's store.");
                }
                window.Select(source);
                await WaitFor(page, b, token);
                Check(page.Core!.CanGoBack && page.Core.CanGoForward &&
                    (await page.ReadSwipeHistory(true)).Single().Url == origin + a &&
                    (await page.ReadSwipeHistory(false)).Single().Url == origin + c, "The original native history is intact.");
            }
            finally { window.CloseRequested(); }
        }
    }
}
