using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Text.Json;
using System.Windows.Interop;
using System.Text;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal static partial class SmokeTest
{
    [DllImport("user32.dll", EntryPoint = "SendMessageW", ExactSpelling = true)]
    private static extern nint SendFloatWheel(nint window, int message, nint delta, nint point);

    private static async Task ExerciseMeetMiniWindow(App app, string origin, CancellationToken token)
    {
        const string meeting = "https://meet.google.com";
        const string path = "/mini-window-fixture";
        Check(app.IsTest && new Uri(origin).IsLoopback, "Meeting tests require an isolated profile.");
        var prefs = app.Prefs;
        var saved = (prefs.FloatsOnLeave, prefs.FloatsAway, prefs.MeetPiP);
        var window = app.OpenWindow(new WindowSession(), show: false);
        window.ShowActivated = window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -30000;
        window.Show();
        try
        {
            prefs.FloatsOnLeave = prefs.FloatsAway = prefs.MeetPiP = false;
            var tab = window.OpenTab(origin + "/meet-start");
            var page = window.GetPage(tab);
            await WaitFor(page, "/meet-start", token);
            var core = page.Core!;
            ServeFloatingFixture(core, meeting, """
                <!doctype html>
                <div data-participant-id="fixture"></div>
                <button id="mute" style="position:fixed;top:8px;left:8px" onclick="this.textContent='Unmute'">Mute</button>
                <video id="call" autoplay muted></video>
                <script>
                  const canvas = document.createElement('canvas');
                  canvas.getContext('2d').fillRect(0, 0, 32, 32);
                  call.srcObject = canvas.captureStream(10);
                </script>
                """);
            page.Navigate(new Uri(meeting + path));
            await WaitFor(page, path, token);
            await WaitForDocumentCheck(page, "document.querySelector('#call')?.srcObject?.active === true",
                "The local meeting has an active synthetic stream.", token);

            var other = window.OpenTab(origin + "/meet-other");
            await Idle(window, token);
            Check(window.FloatingVideoWindow == null && !page.InPicture,
                "Leaving the meeting does not open a window while Meet mini-window behavior is disabled.");
            prefs.MeetPiP = true;
            window.Select(tab);
            await Idle(window, token);
            window.Select(other);
            var panel = await Poll(() => window.FloatingVideoWindow as FloatingVideo, token,
                "Leaving the supported meeting opens its mini window.");
            Check(panel.Title == "Search — Google Meet" && page.InPicture &&
                VisualChildren(panel).OfType<Microsoft.Web.WebView2.Wpf.WebView2CompositionControl>()
                    .SingleOrDefault() == page.FindView && page.FindView.IsHitTestVisible,
                "The top-level meeting keeps its original interactive WebView2 in the mini window.");
            foreach (var type in new[] { "mousePressed", "mouseReleased" })
                await core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent",
                    JsonSerializer.Serialize(new { type, x = 20, y = 16, button = "left", clickCount = 1 })).WaitAsync(token);
            await WaitForDocumentCheck(page, "document.querySelector('#mute').textContent === 'Unmute'",
                "The mini window keeps the meeting controls usable.", token);
            window.Select(tab);
            await Idle(window, token);
            Check(window.FloatingVideoWindow == null && !page.InPicture && page.Core == core,
                "Returning to the call closes the mini window and preserves the same page.");
            Check(await page.Execute("call.srcObject.active && document.querySelector('#mute').textContent === 'Unmute'") == "true",
                "Returning to the call keeps the existing stream and controls.");
        }
        finally
        {
            window.CloseRequested();
            (prefs.FloatsOnLeave, prefs.FloatsAway, prefs.MeetPiP) = saved;
        }
    }

    private static void ServeFloatingFixture(CoreWebView2 core, string origin, string html)
    {
        core.AddWebResourceRequestedFilter(origin + "/*", CoreWebView2WebResourceContext.All,
            CoreWebView2WebResourceRequestSourceKinds.All);
        var bytes = Encoding.UTF8.GetBytes(html);
        core.WebResourceRequested += (_, args) =>
        {
            if (!args.Request.Uri.StartsWith(origin + "/", StringComparison.Ordinal)) return;
            args.Response = core.Environment.CreateWebResourceResponse(new MemoryStream(bytes, writable: false),
                200, "OK", "Content-Type: text/html; charset=utf-8");
        };
    }

    private static async Task ExerciseYouTubeFloatingSetting(App app, string origin, CancellationToken token)
    {
        const string youtube = "https://www.youtube.com";
        const string setting = "Show YouTube\u2019s Skip Ad in floating video";
        Check(app.IsTest && new Uri(origin).IsLoopback, "Use only an isolated profile and the local skip-button fixture.");
        var prefs = app.Prefs;
        var saved = (prefs.Shield, prefs.FloatStyle, prefs.FloatYouTubeSkipAd);
        var window = app.OpenWindow(new WindowSession(), show: false);
        window.ShowActivated = window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -30000;
        window.Show();
        try
        {
            prefs.Shield = prefs.FloatYouTubeSkipAd = false;
            prefs.FloatStyle = FloatStyle.Search;
            var tab = window.OpenTab(origin + "/youtube-skip-start");
            var page = window.GetPage(tab);
            await WaitFor(page, "/youtube-skip-start", token);
            ServeFloatingFixture(page.Core!, youtube, "<!doctype html><body>");
            page.Navigate(new Uri(youtube + "/skip-button-fixture"));
            await WaitFor(page, "/skip-button-fixture", token);
            Check(await page.Execute(LocalMovie) == "true", "The local fixture creates a silent movie.");
            await page.Execute("""
                const player = document.createElement('div');
                player.className = 'html5-video-player ad-showing';
                document.body.prepend(player);
                player.append(testMovie);
                const button = document.createElement('button');
                button.textContent = 'Skip';
                button.className = 'ytp-skip-ad-button';
                button.accessKey = 'x';
                window.skipCount = 0;
                button.onclick = event => {
                  if (!event.isTrusted) return;
                  window.skipCount++;
                  player.classList.remove('ad-showing');
                };
                player.append(button);
                """);
            await WaitForDocumentCheck(page, "!testMovie.paused && testMovie.readyState >= 2",
                "The synthetic player started.", token);
            var about = app.OpenWindow(new WindowSession(), show: false);
            about.ShowActivated = about.ShowInTaskbar = false;
            about.WindowStartupLocation = WindowStartupLocation.Manual;
            about.Left = about.Top = -30000;
            about.Show();
            try
            {
                about.ShowSettingsCategory("Browsing");
                await Idle(about, token);
                Check(await page.PictureInPicture().WaitAsync(token), "The local player opens in the Search floating window.");
                var panel = (FloatingVideo)window.FloatingVideoWindow!;
                var skip = VisualChildren(panel).OfType<Button>().Single(button => AutomationProperties.GetName(button) == "Skip Ad");
                Check(skip.Visibility == Visibility.Collapsed, "The floating window omits Skip Ad while the setting is off.");
                var toggle = VisualChildren(about).OfType<CheckBox>().Single(box => AutomationProperties.GetName(box) == setting);
                toggle.IsChecked = true;
                toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(prefs.FloatYouTubeSkipAd, "The Browsing switch updates the Skip Ad preference.");
                await WaitForSkip(Visibility.Visible, "The switch shows Skip Ad in an already-open floating video.");
                skip.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitForDocumentCheck(page, "window.skipCount === 1 && document.querySelector('.ytp-skip-ad-button').accessKey === 'x'",
                    "Skip Ad activates the supported page control and restores its previous access key.", token);
                await WaitForSkip(Visibility.Collapsed, "The skip control disappears when the page no longer offers it.");

                async Task WaitForSkip(Visibility expected, string message)
                {
                    for (var attempt = 0; attempt < 120; attempt++)
                    {
                        if (skip.Visibility == expected) return;
                        await Task.Delay(25, token);
                    }
                    throw new InvalidOperationException(message);
                }
            }
            finally { about.CloseRequested(); }
        }
        finally
        {
            window.CloseRequested();
            (prefs.Shield, prefs.FloatStyle, prefs.FloatYouTubeSkipAd) = saved;
        }
    }

    private static async Task ExerciseFloatControls(App app, string origin, CancellationToken token)
    {
        Check(app.IsTest && new Uri(origin).IsLoopback, "Floating controls use a disposable profile and a synthetic local movie.");
        var area = new FloatFrame(0, 0, 1440, 900);
        var frame = new FloatFrame(1000, 600, 440, 247.5);
        Check(frame.Corner(area, -80, -70) == new FloatFrame(12, 12, 440, 247.5) &&
            frame.Corner(area, 10, -70) == new FloatFrame(988, 12, 440, 247.5),
            "Diagonal flicks use both axes and straight flicks keep the nearer edge on the other axis.");
        Check(frame.PointerHandle(20, 10) == FloatEdge.TopLeft && frame.PointerHandle(10, 20) == FloatEdge.TopLeft &&
            frame.PointerHandle(14, 14) == null && frame.PointerHandle(425, 14) == null &&
            frame.PointerHandle(421, 229) == FloatEdge.BottomRight && frame.PointerHandle(220, 241) == FloatEdge.Bottom &&
            frame.PointerHandle(5, 120) == FloatEdge.Left && frame.PointerHandle(220, 120) == null,
            "The resize cursor uses all eight edges and corners and leaves the top controls clear.");
        Check(frame.Docked(area, true).X == 1430 && frame.Docked(area, false).X == -430 &&
            frame.CanDock(area, true, [area, new FloatFrame(1440, 0, 1200, 500)]) &&
            !frame.CanDock(area, true, [area, new FloatFrame(1440, 0, 1200, 900)]),
            "Docking leaves ten DIPs on screen and stays out of an adjacent monitor.");
        var grown = frame.Magnify(1.25, 1110, 633, 1200);
        Check(grown == new FloatFrame(972.5, 591.75, 550, 309.375) &&
            frame.Magnify(12, 1110, 633, 800).Width == 800 &&
            frame.Magnify(.1, 1110, 633, 800).Width == 260,
            "Pinch keeps the picture under the pointer and respects the width limits.");
        var stretched = (frame with { X = 1100 }).Stretched(area);
        Check(stretched.X > 1000 && stretched.X < 1028 && stretched.Kept(area).X == 1000,
            "Dragging past the screen edge gives by less than 28 DIPs and settles inside the screen.");
        var moved = frame with { X = 1100 };
        Check(moved.Crosses(frame, area, [area, new FloatFrame(1440, 0, 1200, 900)]) &&
            !moved.Crosses(frame, area, [area, new FloatFrame(1500, 0, 1200, 900)]),
            "Dragging hands off across a connected screen edge.");

        var prefs = app.Prefs;
        var before = (prefs.Autoplay, prefs.FloatStyle, prefs.FloatMinimizes, prefs.FloatFrame, prefs.FloatFlicks);
        var video = new Tab { Url = origin + "/float-controls" };
        var other = new Tab { Url = origin + "/float-controls-return" };
        var space = new Workspace { Tabs = [video, other], ActiveId = video.Id };
        var window = app.OpenWindow(new WindowSession { SpaceId = space.Id, Spaces = [space] }, show: false);
        window.ShowActivated = window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -30000;
        try
        {
            prefs.Autoplay = AutoplayChoice.All;
            prefs.FloatStyle = FloatStyle.Search;
            prefs.FloatMinimizes = true;
            prefs.FloatFrame = null;
            window.Show();
            var page = window.GetPage(video);
            await WaitFor(page, "/float-controls", token);
            await ExerciseYouTubePiPSkip(page.Core!, token);
            Check(await page.Execute(LocalMovie) == "true", "The local canvas generated the video.");
            for (var attempt = 0; attempt < 120; attempt++)
            {
                if (await page.Execute("!testMovie.paused && testMovie.readyState>=2") == "true") break;
                await Task.Delay(25, token);
            }
            Check(await page.PictureInPicture().WaitAsync(token) && window.FloatingVideoWindow is FloatingVideo,
                "The explicit command opens the Search floating video window.");
            var panel = (FloatingVideo)window.FloatingVideoWindow!;
            var still = VisualChildren(panel).OfType<Image>().SingleOrDefault(item =>
                item.Source is System.Windows.Media.Imaging.BitmapSource { PixelWidth: 64, PixelHeight: 36 });
            Check(still is { Stretch: Stretch.Uniform } && still.Parent is Border { IsHitTestVisible: false },
                "The opening cover fits a still of just the silent movie, without a page screenshot.");
            var sample = new byte[4];
            var preview = new System.Windows.Media.Imaging.FormatConvertedBitmap(
                (System.Windows.Media.Imaging.BitmapSource)still!.Source, PixelFormats.Bgra32, null, 0);
            preview.CopyPixels(new Int32Rect(32, 18, 1, 1), sample, 4, 0);
            Check(sample[0] > 90 && sample[2] < 35 && sample[3] == 255,
                "The cover contains a teal or navy frame of the video, not a black placeholder.");
            await Idle(window, token);
            panel.UpdateLayout();
            var layer = (Grid)panel.Content;
            var elements = VisualChildren(panel).OfType<FrameworkElement>().ToArray();
            var chrome = elements.Single(element => element.Name == "FloatingVideoChrome");
            var scrim = (Border)elements.Single(element => element.Name == "FloatingVideoScrim");
            var progress = elements.Single(element => element.Name == "FloatingVideoProgress");
            Button ControlNamed(string name) => elements.OfType<Button>().Single(button => AutomationProperties.GetName(button) == name);
            bool Positioned(FrameworkElement element, double x, double y, double width, double height) =>
                element.TransformToAncestor(layer).Transform(new Point(0, 0)) == new Point(x, y) &&
                element.ActualWidth == width && element.ActualHeight == height;
            void Press(string title) => ControlNamed(title).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            var play = elements.OfType<Button>().Single(button => AutomationProperties.GetName(button) is "Play" or "Pause");
            Check(chrome.Opacity == 0 && !chrome.IsHitTestVisible && !scrim.IsHitTestVisible &&
                scrim.Background is LinearGradientBrush gradient && gradient.GradientStops.Select(stop => stop.Offset)
                    .SequenceEqual(new[] { 0, .28, .66, 1 }), "The idle player shows only the video, with a transparent centre in its hover scrim.");
            Check(Positioned(ControlNamed("Close floating video"), 14, 14, 30, 30) &&
                Positioned(ControlNamed("Minimize the floating video"), 52, 14, 30, 30) &&
                Positioned(ControlNamed("Back to tab"), layer.ActualWidth - 44, 14, 30, 30) &&
                Positioned(play, layer.ActualWidth / 2 - 25, layer.ActualHeight / 2 - 25, 50, 50) &&
                Positioned(ControlNamed("Back 15 seconds"), layer.ActualWidth / 2 - 79, layer.ActualHeight / 2 - 19, 38, 38) &&
                Positioned(ControlNamed("Forward 15 seconds"), layer.ActualWidth / 2 + 41, layer.ActualHeight / 2 - 19, 38, 38),
                "Controls match the release positions and sizes.");
            var skip = ControlNamed("Skip Ad");
            Check(play.Content is Image { Width: 17 } && ControlNamed("Back 15 seconds").Content is Image { Width: 15 } &&
                skip.Width == 78 && skip.Height == 28 && skip.Visibility == Visibility.Collapsed &&
                Positioned(progress, 0, layer.ActualHeight - 3, layer.ActualWidth, 3) && !progress.IsHitTestVisible,
                "Transport uses vector glyphs, a three-DIP progress line and keeps ad skipping hidden on the local site.");

            var heightBefore = panel.Height;
            var pixel = 1 / VisualTreeHelper.GetDpi(panel).DpiScaleY;
            Press("Minimize the floating video");
            Check(panel.Width == 220 && Math.Abs(panel.Height - heightBefore / 2) <= pixel && progress.Visibility == Visibility.Collapsed,
                "Tucking keeps the aspect ratio within a device pixel and hides the transport progress.");
            prefs.FloatMinimizes = false;
            for (var attempt = 0; attempt < 120 && panel.Width != 440; attempt++)
            {
                await window.RefreshMovie();
                if (panel.Width != 440) await Task.Delay(25, token);
            }
            Check(panel.Width == 440 && panel.Height == heightBefore && progress.Visibility == Visibility.Visible,
                "Turning off the preference restores a tucked window.");

            void Wheel(int delta)
            {
                // Send only to this fixture HWND, with a point inside the video.
                var at = layer.PointToScreen(new Point(100, 100));
                var packed = (ushort)(short)at.X | (int)(ushort)(short)at.Y << 16;
                SendFloatWheel(new WindowInteropHelper(panel).Handle, 0x020E, delta << 16, packed);
            }
            prefs.FloatFlicks = true;
            var startLeft = panel.Frame.X;
            Wheel(-84);
            Wheel(-84);
            Check(panel.Frame.X == startLeft, "A small wheel burst waits for its direction to settle.");
            for (var attempt = 0; attempt < 30 && panel.Frame.X == startLeft; attempt++) await Task.Delay(25, token);
            Check(panel.Frame.X < startLeft - 50, "A short leftward flick sends the floating video to the left corner.");
            for (var index = 0; index < 6; index++) Wheel(84);
            var right = panel.Frame.X;
            Check(right > startLeft - 20, "A long rightward flick goes to the right corner before the burst ends.");
            Wheel(-520);
            await Task.Delay(250, token);
            Check(panel.Frame.X == right, "Further packets in the burst leave the video at the same corner.");

            prefs.FloatFlicks = false;
            Wheel(-80);
            await Task.Delay(250, token);
            Check(Math.Abs(panel.Frame.X - (right - 20)) < .01 && panel.Left == -30000,
                "An earlier off choice moves the logical frame without snapping or moving the fixture onto the desktop.");
            Check(still.Parent == null, "The opening still is released once the live player is visible.");
            panel.Close();
            Check(window.FloatingVideoWindow == null && !page.InPicture && prefs.FloatFrame == null,
                "Closing the native window returns the original video and leaves the test frame out of preferences.");
        }
        finally
        {
            window.CloseRequested();
            (prefs.Autoplay, prefs.FloatStyle, prefs.FloatMinimizes, prefs.FloatFrame, prefs.FloatFlicks) = before;
        }
    }
}
