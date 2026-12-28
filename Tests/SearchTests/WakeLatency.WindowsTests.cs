using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Search.Windows;

internal sealed partial class TabPage
{
    internal Image? WakeCoverForTest => wakeCover;
    internal bool StartingForTest => initialization != null;
}

internal static partial class SmokeTest
{
    private static async Task ExerciseWakeLatency(App app, CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var origin = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        var loading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = new Dictionary<string, int>();
        var serve = ServePages(lifetime.Token);
        var window = app.OpenWindow(show: false);
        var previous = (app.Prefs.SleepTabs, app.Prefs.CloseAfterHours);
        app.Prefs.CloseAfterHours = 0;
        app.Prefs.SleepTabs = false;
        try
        {
            ShowCloakedFixture(window);
            await Idle(window, token);
            var home = window.Active!;
            var article = window.OpenTab(origin + "/article");
            var old = window.GetPage(article);
            await WaitFor(old, "/article", token);
            await old.Execute("window.scrollTo(0,320)");
            await old.CaptureBrowserPreview().WaitAsync(token);
            Check(old.PreviewImage != null && await old.CanReleaseDocument(), "A static article can be released.");
            window.SleepByHand(article);
            await Poll(() => old.IsDisposed ? old : null, token, "Manual sleep should release a static article's controller.");
            Check(!window.HasLivePage(article) && article.Suspended && article.Waiting &&
                article.ScrollY == 320 && requests["/article"] == 1, "Sleep keeps only the tab and restoration state.");
            window.Select(article);
            var restored = window.GetPage(article);
            Check(restored != old && restored.WakeCoverForTest is { IsHitTestVisible: false, Source: not null },
                "The waking page has its own non-interactive picture.");
            await Idle(window, token);
            Check(restored.StartingForTest, "Mounting the visible pane starts the controller on the dispatcher.");
            await loading.Task.WaitAsync(token);
            await Poll(() => restored.WakeCoverForTest == null ? restored : null, token, "A painted page stayed covered.");
            Check(restored.Loading && await restored.Execute(
                "performance.getEntriesByName('first-contentful-paint','paint').length > 0") == "true",
                "The picture comes off after paint while the body is still arriving.");
            finish.TrySetResult();
            await WaitFor(restored, "/article", token);
            for (var n = 0; n < 60 && await restored.Execute("scrollY") != "320"; n++) await Task.Delay(20, token);
            Check(await restored.Execute("scrollY") == "320" && requests["/article"] == 2,
                "A single request brings back the article at its previous position.");

            await restored.CaptureBrowserPreview().WaitAsync(token);
            Check(await window.PutToSleep(article, manual: true, leaveFront: true, releaseReadOnly: true) == null &&
                restored.IsDisposed, "The restored read-only article can sleep again.");
            window.Select(article);
            var waking = window.GetPage(article);
            var cover = waking.WakeCoverForTest;
            Check(cover?.Parent == waking.View, "The outgoing picture belongs to this tab's view.");
            window.Select(home);
            Check(waking.WakeCoverForTest == null && cover!.Parent == null && window.Active == home,
                "Changing tabs immediately detaches the old picture without fading over Home.");

            var parked = window.OpenTab(origin + "/parked");
            await WaitFor(window.GetPage(parked), "/parked", token);
            Check(await window.PutToSleep(parked, manual: true, leaveFront: true, releaseReadOnly: true) == null &&
                !window.HasLivePage(parked), "An unattached wake begins with a discarded controller.");
            var offstage = window.GetPage(parked);
            offstage.SetVisible(false);
            Check(!offstage.StartingForTest && requests["/parked"] == 1, "An offstage page first waits for a pane.");
            await Poll(() => requests["/parked"] == 2 ? offstage : null, token,
                "The fallback must issue its own request without mounting a pane or calling StartAsync.");
            await WaitFor(offstage, "/parked", token);
            Check(requests["/parked"] == 2, "The bounded fallback starts a requested page without a pane.");
            window.Select(parked);
            await offstage.Execute("sessionStorage.setItem('test','synthetic')");
            Check(!await offstage.CanReleaseDocument() &&
                await window.PutToSleep(parked, manual: true, leaveFront: true, releaseReadOnly: true) == null &&
                offstage.Core!.IsSuspended, "A page with session state only suspends.");
            window.Select(parked);
            Check(!offstage.Core!.IsSuspended && await offstage.Execute("sessionStorage.getItem('test')") == "\"synthetic\"",
                "Native wake resumes immediately and preserves the document.");
            await offstage.Execute("sessionStorage.clear(); document.body.append(document.createElement('textarea'))");
            Check(!await offstage.CanReleaseDocument(), "A form is protected even before its first edit.");
            await offstage.Execute("document.querySelector('textarea').remove();history.pushState({},'',location.href)");
            Check(!await offstage.CanReleaseDocument(), "A back stack cannot be discarded.");

            var inactive = window.OpenTab(origin + "/inactive");
            var stale = window.GetPage(inactive);
            await WaitFor(stale, "/inactive", token);
            window.Select(parked);
            await Idle(window, token);
            inactive.LastUsed = DateTimeOffset.UtcNow.AddDays(-2);
            inactive.LeftScreen = null;
            app.Prefs.SleepTabs = true;
            await window.CheckInactive(DateTimeOffset.UtcNow, false, MemoryPressure.Critical);
            Check(stale.Core?.IsSuspended == true, "Automatic pressure handling always uses native suspension.");
            app.Prefs.CloseAfterHours = 12;
            await window.CloseLeftAlone(DateTimeOffset.UtcNow);
            Check(stale.IsDisposed && window.Library.ArchivedTabs.Any(item => item.Url == origin + "/inactive") &&
                requests["/inactive"] == 1, "Retiring a suspended page archives it without waking or reloading it.");
        }
        finally
        {
            (app.Prefs.SleepTabs, app.Prefs.CloseAfterHours) = previous;
            lifetime.Cancel();
            window.CloseRequested();
            try { await serve; } catch (OperationCanceledException) { }
        }

        async Task ServePages(CancellationToken stopping)
        {
            while (!stopping.IsCancellationRequested)
            {
                using var client = await listener.AcceptTcpClientAsync(stopping);
                try
                {
                    await using var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                    var path = (await reader.ReadLineAsync(stopping))?.Split(' ').ElementAtOrDefault(1);
                    if (path == null) continue;
                    while (await reader.ReadLineAsync(stopping) is { Length: > 0 }) { }
                    if (path is not ("/article" or "/parked" or "/inactive"))
                    {
                        await stream.WriteAsync("HTTP/1.1 404 Not Found\r\nConnection: close\r\nContent-Length: 0\r\n\r\n"u8.ToArray(), stopping);
                        continue;
                    }
                    var count = requests[path] = requests.GetValueOrDefault(path) + 1;
                    var content = "<!doctype html><title>Article</title><body style='background:#eda;height:4000px'>" +
                        string.Concat(Enumerable.Repeat("<p>Static test article for waking up.</p>", 250));
                    var headers = "HTTP/1.1 200 OK\r\nContent-Type: text/html\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.UTF8.GetBytes(headers + content), stopping);
                    if (path == "/article" && count == 2)
                    {
                        loading.TrySetResult();
                        await finish.Task.WaitAsync(stopping);
                    }
                }
                catch (IOException) { }
            }
        }
    }
}
