using System.Net;
using System.Net.Sockets;
using System.Windows.Automation;
using Microsoft.Web.WebView2.Wpf;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExercisePlainNavigation(TabPage page, string origin, CancellationToken token)
    {
        await page.Execute("document.body.innerHTML = \"<a id=next href='/nav-link?via=anchor'>next</a>\"");
        await page.Execute("document.getElementById('next').click()");
        await WaitFor(page, "/nav-link?via=anchor", token);
        Check(page.Core!.Source == origin + "/nav-link?via=anchor",
            "A real anchor click navigates to its complete path and query.");

        await page.Execute("document.body.innerHTML = `" +
            "<form action='/nav-form' method=get><input name=via value=form><button id=b>go</button></form>`");
        await page.Execute("document.getElementById('b').click()");
        await WaitFor(page, "/nav-form?via=form", token);
        Check(page.Core!.Source == origin + "/nav-form?via=form",
            "A real GET form submission navigates with its serialized query.");

        await page.Execute("history.pushState({}, '', '/nav-spa?step=1'); window.__spaClick = 0");
        await WaitFor(page, "/nav-spa?step=1", token);
        Check(page.Core.Source == origin + "/nav-spa?step=1" &&
            await page.Execute("window.__spaClick") == "0",
            "A pushState SPA transition changes the URL without replacing the document.");
        await page.Execute("history.pushState({}, '', '/nav-spa?step=2')");
        await WaitFor(page, "/nav-spa?step=2", token);
        Check(page.HasHistory(true), "A second SPA history entry remains traversable.");
    }

    private static async Task ExerciseTabNavigation(App app, string origin, Func<Workspace, BrowserWindow> present,
        CancellationToken token)
    {
        var prefs = app.Prefs;
        var before = (prefs.ShowBack, prefs.ShowForward, prefs.SwipeTaps, prefs.HoldsSwipeHistory);
        prefs.ShowBack = prefs.ShowForward = true;
        prefs.SwipeTaps = prefs.HoldsSwipeHistory = false;
        var tab = new Tab { Url = origin + "/nav-one" };
        var space = new Workspace { Tabs = [tab], ActiveId = tab.Id };
        var window = present(space);
        var page = window.GetPage(tab);
        try
        {
            await WaitFor(page, "/nav-one", token);
            await Idle(window, token);
            Check(!page.HasHistory(true) && !page.HasHistory(false) &&
                new[] { "Loading", "CanGoBack", "CanGoForward" }.All(name => typeof(Tab).GetProperty(name) == null),
                "Volatile WebView2 navigation state stays with the page.");
            await CancelPending("/nav-one", false);
            await page.Execute("history.pushState({}, '', '/nav-two'); history.pushState({}, '', '/nav-three')");
            await WaitFor(page, "/nav-three", token);
            await Idle(window, token);
            Check(page.HasHistory(true) && !page.HasHistory(false), "A pushState step enables Back.");
            PlainInput(() => Click(back: true));
            await WaitFor(page, "/nav-two", token);
            await Idle(window, token);
            Check(page.HasHistory(true) && page.HasHistory(false), "The intermediate page has both history directions.");
            foreach (var swipe in new[] { false, true })
            {
                await OpenStep(back: true, swipe);
                await OpenStep(back: false, swipe);
                window.Select(tab);
                await Idle(window, token);
            }
            await CancelPending("/nav-two", false);
            page.Navigate(new Uri(origin + "/nav-last"));
            await WaitFor(page, "/nav-last", token);
            await CancelPending("/nav-last", true);

            await ExercisePlainNavigation(page, origin, token);
        }
        finally
        {
            window.CloseRequested();
            (prefs.ShowBack, prefs.ShowForward, prefs.SwipeTaps, prefs.HoldsSwipeHistory) = before;
        }

        void Click(bool back)
        {
            var name = back ? "Back (Ctrl+[)" : "Forward (Ctrl+])";
            var button = VisualChildren(window).OfType<Button>().First(b => b.IsVisible && AutomationProperties.GetName(b) == name);
            Check(button.IsEnabled, name + " is available.");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
        }

        void SwipeStep(bool back)
        {
            var view = VisualChildren(page.View).OfType<WebView2CompositionControl>().Single();
            page.StartSwipe(view.PointToScreen(new Point(45, 50)), _ => { });
            page.MoveSwipe(back ? 100 : -100, 0, 1);
            page.FinishSwipe();
        }

        async Task OpenStep(bool back, bool swipe)
        {
            var original = space.Tabs.ToArray();
            var keys = new byte[256];
            if (!GetKeyboardState(keys)) throw new System.ComponentModel.Win32Exception();
            var modified = (byte[])keys.Clone();
            modified[0x11] = modified[KeyInterop.VirtualKeyFromKey(Key.LeftCtrl)] = 0x80;
            if (!back) modified[0x10] = modified[KeyInterop.VirtualKeyFromKey(Key.LeftShift)] = 0x80;
            if (!SetKeyboardState(modified)) throw new System.ComponentModel.Win32Exception();
            try
            {
                if (swipe) SwipeStep(back);
                else Click(back);
            }
            finally { if (!SetKeyboardState(keys)) throw new System.ComponentModel.Win32Exception(); }
            for (int i = 0; i < 160 && space.Tabs.Count == original.Length; i++) await Task.Delay(25, token);
            var added = space.Tabs.Except(original).SingleOrDefault();
            Check(added?.Url == origin + (back ? "/nav-one" : "/nav-three") && window.Active == (back ? tab : added) &&
                page.Core!.Source == origin + "/nav-two" && page.HasHistory(true) && page.HasHistory(false),
                $"Ctrl{(back ? "" : "+Shift")} {(swipe ? "swipe" : "click")} opens the adjacent history entry in a new " +
                $"{(back ? "background" : "foreground")} tab while preserving the original page and history.");
            await Idle(window, token);
        }

        async Task CancelPending(string path, bool respondAtLift)
        {
            var core = page.Core!;
            // Hold the HTTP response before its headers. A WebResourceRequested
            // deferral would also block WebView2's own navigation callbacks.
            using var server = new TcpListener(IPAddress.Loopback, 0);
            server.Start();
            page.Navigate(new Uri($"http://{server.LocalEndpoint}/nav-pending"));
            using var request = await PendingRequest(server);
            var stream = request.GetStream();
            using var reader = new StreamReader(stream);
            while (await reader.ReadLineAsync(token) is { Length: > 0 }) { }
            Check(page.Loading && page.SwipeDestination(true) == SwipeAction.Back, "Pending navigation offers a Back swipe.");
            PlainInput(() => SwipeStep(true));
            if (respondAtLift)
            {
                await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Type: text/html\r\nContent-Length: 7\r\nConnection: close\r\n\r\nPending"u8.ToArray(), token);
            }
            for (int i = 0; i < 160 && (page.Loading || core.Source != origin + path); i++) await Task.Delay(25, token);
            Check(!page.Loading && core.Source == origin + path,
                $"A pending Back swipe at {path} settles (loading={page.Loading}, source={core.Source}, tab={tab.Url}).");
            await Idle(window, token);
            Check(tab.Url == origin + path && core.Source == tab.Url && window.Active == tab,
                "Back from a pending load returns to the displayed page without skipping a history entry.");
        }

        async Task<TcpClient> PendingRequest(TcpListener server)
        {
            // Chromium may leave its first speculative connection idle.
            var clients = new List<TcpClient>();
            try
            {
                for (int i = 0; i < 320; i++)
                {
                    while (server.Pending()) clients.Add(await server.AcceptTcpClientAsync(token));
                    if (clients.FirstOrDefault(client => client.Available > 0) is { } request)
                    {
                        clients.Remove(request);
                        return request;
                    }
                    await Task.Delay(25, token);
                }
                throw new TimeoutException("The pending navigation did not request its page.");
            }
            finally { foreach (var client in clients) client.Dispose(); }
        }
    }
}
