using System.Windows.Interop;
using Forms = System.Windows.Forms;
using Pixels = System.Drawing.Rectangle;
using ScreenPoint = System.Drawing.Point;

namespace Search.Windows;

internal static partial class SmokeTest
{
    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SetWindowPos")]
    private static extern bool PlaceDragWindow(nint hwnd, nint after, int x, int y, int width, int height, uint flags);

    // Keep the user's cursor untouched. Route OLE events to the real destination
    // HWND using the same physical screen coordinates reported by Windows.
    private static async Task MoveDragTarget(BrowserWindow window, Forms.Screen screen, CancellationToken token)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        var area = screen.WorkingArea;
        const uint noSizeZOrderOrActivation = 0x0001 | 0x0004 | 0x0010;
        Check(PlaceDragWindow(hwnd, 0, area.Left + 12, area.Top + 12, 0, 0, noSizeZOrderOrActivation),
            "The drag target can be placed on the chosen monitor.");
        await Idle(window, token);
        Check(Forms.Screen.FromHandle(hwnd).DeviceName == screen.DeviceName, "The target is on the chosen monitor.");
    }

    private static IEnumerable<Forms.Screen> OtherDisplays(BrowserWindow window)
    {
        var home = Forms.Screen.FromHandle(new WindowInteropHelper(window).Handle);
        return Forms.Screen.AllScreens.Where(screen => screen.DeviceName != home.DeviceName);
    }

    // The dedicated drag desktop retains the attached displays. WPF receives
    // screen coordinates from this OLE route without moving the system cursor.
    private static async Task ExerciseTabMonitor(App app, string origin, Func<Workspace, BrowserWindow> present,
        CancellationToken token)
    {
        ExerciseScaledTabDrop();
        var screens = Forms.Screen.AllScreens;
        var trace = Path.Combine(app.DataPath, "tab-monitors.txt");
        void Record(string line) => File.AppendAllText(trace, line + Environment.NewLine);
        Record($"{app.Prefs.Layout} displays={screens.Length}");
        Record("Synthetic drop bounds passed at 125%, 150% and 200%.");
        if (screens.Length < 2) return;
        var saved = (app.Prefs.ShowsTabShortcuts, app.Prefs.SwitcherKeys, app.Prefs.SplitsOnDrop);
        app.Prefs.ShowsTabShortcuts = app.Prefs.SwitcherKeys = true;
        app.Prefs.SplitsOnDrop = false;
        var anchor = new Tab { Name = "Return here" };
        var moving = new Tab { Name = "Across displays", Url = origin + "/monitor-drag" };
        var space = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N"),
            Tabs = [anchor, moving], ActiveId = moving.Id };
        var source = present(space);
        BrowserWindow? torn = null;
        try
        {
            var home = Forms.Screen.FromHandle(new WindowInteropHelper(source).Handle);
            var page = source.GetPage(moving);
            await WaitFor(page, "/monitor-drag", token);
            var controller = page.Core!;
            await page.Execute("""
                document.body.innerHTML = '<input id="draft">';
                document.querySelector('#draft').value = 'still here';
                history.pushState({}, '', '#monitor-history');
                """);
            Record($"source={home.DeviceName} work={home.WorkingArea} dpi={VisualTreeHelper.GetDpi(source).PixelsPerInchX}");
            foreach (var target in screens.Where(screen => screen.DeviceName != home.DeviceName))
            {
                await Idle(source, token);
                var area = target.WorkingArea;
                var drop = new ScreenPoint(area.Left + area.Width / 3, area.Top + area.Height / 3);
                var previous = app.TwinWindows.ToArray();
                Drag(source, moving, route =>
                {
                    route.Over(null, drop);
                    var chip = DragChip(moving) ?? throw new InvalidOperationException("The tab drag chip disappeared.");
                    var hold = chip.PointFromScreen(new Point(drop.X, drop.Y));
                    Record($"target={target.DeviceName} work={area} release={drop} chip={hold} dpi={VisualTreeHelper.GetDpi(chip).PixelsPerInchX}");
                    Check(Math.Abs(hold.X - 30) <= 1 && Math.Abs(hold.Y - 15) <= 1,
                        $"The drag chip holds the title under the pointer after crossing to {target.DeviceName}. Found {hold}.");
                    route.Release();
                });
                torn = app.TwinWindows.Except(previous).Single();
                await Idle(torn, token);
                var monitor = Forms.Screen.FromHandle(new WindowInteropHelper(torn).Handle);
                var start = torn.PointToScreen(new Point());
                var end = torn.PointToScreen(new Point(torn.ActualWidth, torn.ActualHeight));
                var bounds = new Rect(start, end);
                var scale = VisualTreeHelper.GetDpi(torn);
                Record($"opened={monitor.DeviceName} bounds={bounds} dpi={scale.PixelsPerInchX} web={VisualTreeHelper.GetDpi(page.View).PixelsPerInchX}");
                Check(monitor.DeviceName == target.DeviceName && bounds.Contains(drop.X, drop.Y) &&
                    bounds.Left >= area.Left - 1 && bounds.Top >= area.Top - 1 &&
                    bounds.Right <= area.Right + 1 && bounds.Bottom <= area.Bottom + 1,
                    $"A torn window should fit the release monitor. Found {bounds} on {monitor.DeviceName}, expected {area}.");
                Check(torn.Active == moving && !source.HasLivePage(moving) && torn.GetPage(moving) == page &&
                    page.Core == controller && VisualTreeHelper.GetDpi(page.View).DpiScaleX == scale.DpiScaleX,
                    "WebView2 follows the window onto the destination display at its current scale.");
                var companion = torn.OpenTab(origin + "/monitor-other");
                await WaitFor(torn.GetPage(companion), "/monitor-other", token);
                var number = torn.ShortcutNumbers(ModifierKeys.Control)[moving.Id];
                Check(torn.RunShortcut(Key.D0 + number, ModifierKeys.Control) && torn.Active == moving,
                    "The numbered shortcut selects the transferred page on its destination display.");
                Check(torn.RunShortcut(Key.Tab, ModifierKeys.Control) && torn.PickedCard == companion,
                    "Ctrl+Tab highlights the other page after the transfer.");
                torn.AcceptSwitcher();
                Check(torn.Active == companion, "The switcher commits the intended page on the destination display.");
                torn.Select(moving);
                await Idle(torn, token);
                var row = TabRow(source, anchor);
                var before = DragPoint(row, .25, .25);
                Drag(torn, moving, route =>
                {
                    route.Over(source, before);
                    var insertion = BrowserWindow.DragInsertionOn(row);
                    Check(insertion == false,
                        $"A returning drag maps to the first half of the source row in physical coordinates (marker={insertion}, point={before}, row={row.PointToScreen(new Point())} {row.ActualWidth}x{row.ActualHeight}).");
                    route.Release();
                });
                await Idle(source, token);
                Check(space.Tabs.SequenceEqual([moving, anchor]) && source.Active == moving &&
                    !torn.HasLivePage(moving) && source.GetPage(moving) == page && page.Core == controller &&
                    VisualTreeHelper.GetDpi(page.View).DpiScaleX == VisualTreeHelper.GetDpi(source).DpiScaleX &&
                    controller.CanGoBack && await page.Execute("document.querySelector('#draft').value") == "\"still here\"",
                    "Reattachment restores the source scale, row order, controller, history and unsaved form input.");
                Record($"returned={home.DeviceName} row={before} history=true draft=true");
                torn.CloseRequested();
                torn = null;
            }
        }
        finally
        {
            torn?.CloseRequested();
            source.CloseRequested();
            (app.Prefs.ShowsTabShortcuts, app.Prefs.SwitcherKeys, app.Prefs.SplitsOnDrop) = saved;
        }
    }

    private static void ExerciseScaledTabDrop()
    {
        var above = new Pixels(1920, -1080, 2560, 1440);
        var portrait = new Pixels(-1084, 125, 1080, 1920);
        var below = new Pixels(0, 1080, 1920, 1080);
        var window = new Size(1180, 790);
        var grip = new Point(95, 48);
        var medium = new DpiScale(1.25, 1.25);
        Check(BrowserWindow.TabDropBounds(above, new(2500, -620), window, medium, grip) ==
            new Pixels(2381, -680, 1475, 988), "125% scales the window and grip without scaling a negative desktop origin.");
        Check(BrowserWindow.TabDropBounds(above, new(3650, -620), window, medium, grip, right: true) ==
            new Pixels(2294, -680, 1475, 988), "A right sidebar holds the same inset from the opposite edge.");
        Check(BrowserWindow.TabDropBounds(portrait, new(-724, 765), window, new DpiScale(1.5, 1.5), grip) ==
            new Pixels(-1084, 693, 1080, 1185), "A portrait display at 150% constrains only the window width.");
        Check(BrowserWindow.TabDropBounds(below, new(1919, 2159), window, new DpiScale(2, 2), grip) == below,
            "A release in the bottom corner of a small 200% display fits the working area.");
        var chip = new Size(180, 30);
        var hold = new Point(30, 15);
        Check(BrowserWindow.TabDropBounds(portrait, new(-700, 450), chip, medium, hold) ==
            new Pixels(-738, 431, 225, 38), "The scaled drag chip keeps its title under the pointer.");
        Check(BrowserWindow.TabDropBounds(below, new(1919, 2159), chip, new DpiScale(2, 2), hold) ==
            new Pixels(1560, 2100, 360, 60), "The chip stays wholly on the destination display at its outer corner.");

        // A routed drag reports physical desktop coordinates throughout the
        // crossing. Recompute the frame at the destination DPI without scaling
        // the cursor or the display's (possibly negative) desktop origin.
        var left = new Pixels(-2560, -180, 2560, 1440);
        var cursor = new ScreenPoint(-1, 1250);
        var lowDpi = BrowserWindow.TabDropBounds(left, cursor, window, new DpiScale(1, 1), grip, right: true);
        var highDpi = BrowserWindow.TabDropBounds(left, cursor, window, new DpiScale(1.75, 1.75), grip, right: true);
        Check(lowDpi.Bottom == left.Bottom && highDpi.Bottom == left.Bottom,
            $"A pointer held at the lower edge stays there as the destination scale changes ({lowDpi} to {highDpi}).");
        Check(lowDpi.Contains(cursor) && highDpi.Contains(cursor),
            "Both monitor-scale frames keep the unscaled physical pointer inside the window.");

        var tall = new Pixels(-1080, -1920, 1080, 1920);
        var tallDrop = new ScreenPoint(-1079, -1);
        var tallFrame = BrowserWindow.TabDropBounds(tall, tallDrop, window, new DpiScale(1.5, 1.5), grip);
        Check(tallFrame.Left == tall.Left && tallFrame.Bottom == tall.Bottom && tallFrame.Contains(tallDrop),
            $"A portrait monitor with negative origin clamps the scaled window while retaining the drop point ({tallFrame}).");
    }
}
