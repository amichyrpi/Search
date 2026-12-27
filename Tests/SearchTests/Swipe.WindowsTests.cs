using System.Text.Json;
using System.Windows.Automation;
using Microsoft.Web.WebView2.Wpf;

namespace Search.Windows;

internal static partial class SmokeTest
{
    internal static async Task ExerciseSwipe(App app, string origin, CancellationToken token)
    {
        Check(app.IsTest && new Uri(origin).IsLoopback, "Swipe smoke uses a test profile and a loopback fixture.");
        var prefs = app.Prefs;
        var before = (prefs.SwipeBackCloses, prefs.SwipeTaps, prefs.HoldsSwipeHistory, prefs.CloseToPreviousTab,
            prefs.NewTabPosition, prefs.WheelGlides, prefs.AutoScroll);
        prefs.SwipeBackCloses = true;
        prefs.SwipeTaps = prefs.HoldsSwipeHistory = prefs.WheelGlides = true;
        prefs.CloseToPreviousTab = false;
        prefs.NewTabPosition = NewTabPlacement.End;
        var space = new Workspace { Profile = "Swipe-" + Guid.NewGuid().ToString("N") };
        var window = app.OpenWindow(new WindowSession { SpaceId = space.Id, Spaces = [space] }, show: false);
        window.ShowActivated = window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -30000;
        window.Show();
        try
        {
            var a = window.Active!;
            window.Navigate(origin + "/swipe-a");
            var b = window.OpenTab(origin + "/swipe-b");
            var link = window.OpenPageLink(b, new Uri(origin + "/swipe-link"), foreground: true, controlClick: false);
            var page = window.GetPage(link);
            await WaitFor(page, "/swipe-link", token);
            Check(page.SwipeDestination(back: true) == SwipeAction.CloseTab,
                "A link-opened tab with no previous page can close on a Back swipe.");
            page.Back();
            Check(space.Tabs.Contains(link) && window.Active == link,
                "The explicit Back command on the first page leaves a link-opened tab open.");

            prefs.SwipeBackCloses = false;
            Check(page.SwipeDestination(back: true) == SwipeAction.None, "Turning off swipe close reaches an open tab.");
            prefs.SwipeBackCloses = true;
            link.SetPin(true);
            Check(page.SwipeDestination(back: true) == SwipeAction.None, "A pin cannot close from a swipe.");
            link.SetPin(false);

            page.Navigate(new Uri(origin + "/swipe-second"));
            await WaitFor(page, "/swipe-second", token);
            Check(page.SwipeDestination(back: true) == SwipeAction.Back, "History takes precedence over closing the tab.");
            page.Navigate(new Uri(origin + "/swipe-third"));
            await WaitFor(page, "/swipe-third", token);
            var history = await page.ReadSwipeHistory(back: true);
            Check(history.Select(entry => new Uri(entry.Url).AbsolutePath).SequenceEqual(new[] { "/swipe-link", "/swipe-second" }),
                "Held Back offers the current WebView2 history in order.");
            var control = VisualChildren(page.View).OfType<WebView2CompositionControl>().Single();
            var point = control.PointToScreen(new Point(40, 40));
            var taps = new List<bool>();
            Border? Overlay() => VisualChildren(page.View).OfType<Border>().SingleOrDefault(item =>
                AutomationProperties.GetAutomationId(item) == "SwipeHistoryOverlay" && item.IsVisible);

            await ExerciseSwipeVerticalScroll(page, point, Overlay, token);
            page.StartSwipe(point, taps.Add);
            page.MoveSwipe(96, 0, 1);
            while (Overlay() == null) await Task.Delay(20, token);
            page.MoveSwipe(60, 0, 1);
            page.MoveSwipe(96, 0, 1);
            while (Overlay()?.Child is not StackPanel) await Task.Delay(20, token);
            Check(taps.SequenceEqual([true, false, true, true]),
                "Arming, stepping back, rearming, and opening history request the matching touchpad feedback.");
            var choices = (StackPanel)Overlay()!.Child;
            Check(choices.Children.OfType<Border>().Select(row => ((TextBlock)row.Child).ToolTip as string)
                .SequenceEqual(history.Select(entry => entry.Url)), "The held gesture shows the actual WebView2 history.");
            var wheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, 120)
                { RoutedEvent = Mouse.PreviewMouseWheelEvent };
            PlainInput(() => control.RaiseEvent(wheel));
            Check(wheel.Handled, "The history chooser takes a wheel notch before page scrolling can start.");
            page.MoveSwipe(96, 25, 1);
            Check(taps.SequenceEqual([true, false, true, true, false]),
                "Moving the selection to an older entry requests a light tap.");
            page.FinishSwipe();
            await WaitFor(page, "/swipe-link", token);
            Check(page.SwipeDestination(back: false) == SwipeAction.Forward,
                "Selecting a history entry retains the WebView2 forward list.");

            taps.Clear();
            prefs.SwipeTaps = false;
            page.StartSwipe(point, taps.Add);
            page.MoveSwipe(-96, 0, 1);
            while (Overlay()?.Child is not StackPanel) await Task.Delay(20, token);
            page.MoveSwipe(-96, -25, 1);
            page.FinishSwipe();
            await WaitFor(page, "/swipe-third", token);
            Check(taps.Count == 0, "Turning off touchpad taps leaves held forward selection working silently.");

            prefs.HoldsSwipeHistory = false;
            page.StartSwipe(point, taps.Add);
            page.MoveSwipe(96, 0, 1);
            while (Overlay() == null) await Task.Delay(20, token);
            await Task.Delay(Swipe.HoldMilliseconds + 100, token);
            Check(Overlay()?.Child is TextBlock && taps.Count == 0,
                "With the earlier history choice off, holding keeps just the back arrow.");
            page.FinishSwipe();
            await WaitFor(page, "/swipe-second", token);
            page.Back();
            await WaitFor(page, "/swipe-link", token);

            async Task Middle(string type)
            {
                var args = JsonSerializer.Serialize(new { type, x = 40, y = 40, button = "middle", clickCount = 1 });
                await page.Core!.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", args).WaitAsync(token);
            }
            prefs.AutoScroll = true;
            window.RefreshPreferences();
            await Middle("mousePressed");
            await Middle("mouseReleased");
            Check(await page.Execute("document.documentElement.style.cursor") == "\"all-scroll\"",
                "A trusted middle click in the fixture WebView starts autoscroll.");
            prefs.AutoScroll = false;
            window.RefreshPreferences();
            while (await page.Execute("document.documentElement.style.cursor") != "\"\"") await Task.Delay(20, token);
            await Middle("mousePressed");
            await Middle("mouseReleased");
            Check(await page.Execute("document.documentElement.style.cursor") == "\"\"",
                "Changing the mouse habit stops active autoscroll and disables the next middle click on that document.");

            await page.Execute("""
                const box = document.createElement('div');
                box.style = 'position:fixed;left:8px;top:8px;width:180px;height:80px;overflow-x:auto;z-index:10000';
                const wide = document.createElement('div');
                wide.style = 'width:1400px;height:30px';
                box.append(wide);
                document.body.append(box);
                true;
                """);
            Check(await page.SwipePageClaimed(new Point(25, 30), back: false), "A horizontal scroll box keeps its scroll direction.");
            Check(!await page.SwipePageClaimed(new Point(25, 30), back: true), "A resting left edge allows a Back swipe.");
            await page.Execute("document.elementFromPoint(25, 30).closest('div[style*=overflow]').scrollLeft = 100;");
            Check(await page.SwipePageClaimed(new Point(25, 30), back: true), "A scrolled box keeps the Back direction to return to its start.");
            Check(page.Core?.Settings.IsPinchZoomEnabled == true, "WebView2 can still pinch to zoom.");

            window.Select(a);
            window.Select(link);
            a.LastUsed = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(1);
            b.LastUsed = a.LastUsed - TimeSpan.FromMinutes(1);
            page.CommitSwipe(back: true);
            Check(!space.Tabs.Contains(link) && window.Active == a, "Swipe close returns to the last viewed tab.");
        }
        finally
        {
            window.CloseRequested();
            (prefs.SwipeBackCloses, prefs.SwipeTaps, prefs.HoldsSwipeHistory, prefs.CloseToPreviousTab,
                prefs.NewTabPosition, prefs.WheelGlides, prefs.AutoScroll) = before;
        }
    }
}
