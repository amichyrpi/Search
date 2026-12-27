namespace Search.Windows;

internal static partial class SmokeTest
{
    // Inject the process-loss notification into one isolated window. Never
    // terminate WebView2, which also hosts the rest of the desktop suite.
    private static async Task ExerciseBrowserProcess(App app, string origin, CancellationToken token)
    {
        Check(app.IsTest && new Uri(origin).IsLoopback, "Use only a disposable process recovery window.");
        var first = new Tab { Url = origin + "/restore-background" };
        var space = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N"), Tabs = [first], ActiveId = first.Id };
        var window = app.OpenWindow(new WindowSession { SpaceId = space.Id, Spaces = [space] });
        try
        {
            var background = window.GetPage(first);
            await WaitFor(background, "/restore-background", token);
            var active = window.OpenTab(origin + "/restore-active");
            var current = window.GetPage(active);
            await WaitFor(current, "/restore-active", token);
            var store = current.RuntimeProfile;
            var pid = current.BrowserProcess;
            Check(pid != 0 && pid == background.BrowserProcess, "Both pages share the browser process.");
            window.BrowserProcessLost(0);
            Check(current.Core != null && !current.ProcessLost, "Ignore invalid process notifications.");
            for (int attempt = 1; attempt <= 3; attempt++)
            {
                var old = current;
                window.BrowserProcessLost(old.BrowserProcess);
                window.BrowserProcessLost(old.BrowserProcess);
                Check(old.Core == null && !old.IsDisposed, "Invalidate once and defer teardown until the callback returns.");
                while (!old.IsDisposed) await Task.Delay(20, token);
                Check(background.IsDisposed && !window.HasLivePage(first) && window.Active == active &&
                    window.HasLivePage(active), "Only visible pages return automatically.");
                current = window.GetPage(active);
                Check(current != old && current.RuntimeProfile == store && current.AwaitingReload == (attempt == 3),
                    "The replacement keeps its sign-in store and counts one failure per process.");
                if (attempt == 3)
                {
                    Check(current.Core == null, "A crash loop waits for explicit reload.");
                    await current.ReloadForNavigation(false).WaitAsync(token);
                }
                await WaitFor(current, "/restore-active", token);
            }
            window.Select(first, focus: false);
            var restored = window.GetPage(first);
            await WaitFor(restored, "/restore-background", token);
            Check(restored.RuntimeProfile == store && !restored.AwaitingReload, "Background tab wakes in its original store.");
        }
        finally
        {
            if (!window.IsClosed) window.CloseRequested();
        }
    }
}
