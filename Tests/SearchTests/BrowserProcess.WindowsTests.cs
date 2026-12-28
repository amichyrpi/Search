namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseHungPageReload(App app, string origin, CancellationToken token)
    {
        Check(app.IsTest && new Uri(origin).IsLoopback, "Use only the disposable loopback page.");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(35));
        token = limit.Token;
        var neighbor = new Tab { Url = origin + "/renderer-neighbor" };
        var space = new Workspace { Tabs = [neighbor], ActiveId = neighbor.Id };
        var window = app.OpenWindow(new WindowSession { SpaceId = space.Id, Spaces = [space] });
        try
        {
            var other = window.GetPage(neighbor);
            await WaitFor(other, "/renderer-neighbor", token);
            await MarkReloadProbe(other);
            var active = window.OpenTab(origin + "/renderer-stuck");
            var page = window.GetPage(active);
            await WaitFor(page, "/renderer-stuck", token);
            var profile = page.RuntimeProfile;
            var browser = page.BrowserProcess;
            var controller = page.Core;
            await MarkReloadProbe(page);
            await page.ReloadForNavigation(false).WaitAsync(token);
            await WaitForReloadProbe(page, "/renderer-stuck", token);
            Check(window.GetPage(active) == page && page.Core == controller, "Responsive page reloads in place.");

            // Finite so even a failed test cannot leave an infinite loop behind.
            await page.Execute("setTimeout(() => { const end = performance.now() + 12000; while (performance.now() < end) {} }, 50)");
            await Task.Delay(250, token);
            await page.ReloadForNavigation(false).WaitAsync(TimeSpan.FromSeconds(7), token);
            var fresh = window.GetPage(active);
            Check(page.IsDisposed && fresh != page && window.Active == active, "A hung tab gets a new controller.");
            await WaitFor(fresh, "/renderer-stuck", token);
            Check(fresh.RuntimeProfile == profile && fresh.BrowserProcess == browser &&
                await fresh.Execute("document.readyState === 'complete'") == "true", "The tab comes back in the same profile.");
            Check(other == window.GetPage(neighbor) && await other.Execute("window.navigationReloadProbe === 729") == "true",
                "Reload leaves another tab and its document intact.");
        }
        finally { if (!window.IsClosed) window.CloseRequested(); }
    }

    // Tests/test-webview-recovery.ps1 drives a separate app instance with its
    // own WebView2 data folder. The normal smoke run never exits a process.
    private static async Task ExerciseAbruptBrowserExit(App app, string origin, TaskCompletionSource<bool> request,
        CancellationToken token)
    {
        Check(app.IsTest && new Uri(origin).IsLoopback, "Use a disposable session and a local server.");
        app.TestSessionSignIns = true;
        app.Prefs.RestoreSession = true;
        app.Prefs.StartupMode = StartupMode.ContinueLast;
        app.StartSessionSignIns(restoringWindows: false);
        var first = new Tab { Url = origin + "/restore-background" };
        var space = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N"), Tabs = [first], ActiveId = first.Id };
        var window = app.OpenWindow(new WindowSession { SpaceId = space.Id, Spaces = [space] });
        try
        {
            var background = window.GetPage(first);
            await WaitFor(background, "/restore-background", token);
            var active = window.OpenTab(origin + "/before-process-loss");
            var old = window.GetPage(active);
            await WaitFor(old, "/before-process-loss", token);
            var pid = old.BrowserProcess;
            var profile = old.RuntimeProfile;
            Check(pid != 0 && pid == background.BrowserProcess && profile == space.Profile, "Unexpected test profile.");
            await old.Execute("document.cookie='processFixture=ready; Path=/'; history.replaceState(null,'','/after-process-loss')");
            while (active.Url != origin + "/after-process-loss") await Task.Delay(20, token);
            await app.SaveSessionSignIns(all: true, only: window);
            Check(File.Exists(Path.Combine(app.DataPath, "SessionCookies", profile + ".cookies")) && !request.Task.IsCompleted,
                "Archive the session before issuing the first request for the replacement URL.");
            var ready = Path.Combine(app.DataPath, "recovery.pid");
            File.WriteAllText(ready + ".tmp", pid.ToString());
            File.Move(ready + ".tmp", ready);
            while (!old.IsDisposed || !window.HasLivePage(active)) await Task.Delay(20, token);
            var replacement = window.GetPage(active);
            await WaitFor(replacement, "/after-process-loss", token);
            Check(replacement.BrowserProcess != 0 && replacement.BrowserProcess != pid && replacement.RuntimeProfile == profile &&
                window.Active == active && background.IsDisposed && !window.HasLivePage(first),
                "Only the active tab reopens in a new browser process.");
            Check(await request.Task.WaitAsync(token), "The very first recovery request must carry the session cookie.");
            window.Select(first, focus: false);
            var restored = window.GetPage(first);
            await WaitFor(restored, "/restore-background", token);
            Check(restored.BrowserProcess == replacement.BrowserProcess && restored.RuntimeProfile == profile &&
                await restored.Execute("document.cookie.includes('processFixture=ready')") == "true",
                "The background tab wakes in the restored session.");
        }
        finally
        {
            app.TestSessionSignIns = false;
            if (!window.IsClosed) window.CloseRequested();
        }
    }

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
