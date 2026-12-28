using System.Reflection;
using System.Windows.Media.Animation;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseSmartZoom(App app, string origin, CancellationToken token)
    {
        Check(app.IsTest && new Uri(origin).IsLoopback, "Use a disposable local smart zoom fixture.");
        const ModifierKeys chord = ModifierKeys.Control | ModifierKeys.Alt;
        Check(TabPage.SmartClick(MouseButton.Left, 2, chord) &&
            !TabPage.SmartClick(MouseButton.Left, 1, chord) && !TabPage.SmartClick(MouseButton.Right, 2, chord) &&
            !TabPage.SmartClick(MouseButton.Left, 2, ModifierKeys.Control) &&
            !TabPage.SmartClick(MouseButton.Left, 2, ModifierKeys.Alt) &&
            !TabPage.SmartClick(MouseButton.Left, 2, chord | ModifierKeys.Shift) &&
            !TabPage.SmartClick(MouseButton.Left, 2, ModifierKeys.None), "Require the exact smart zoom gesture.");
        foreach (var light in new[] { false, true })
        {
            var motion = TabPage.SmartAnimation(1, 2, false, true, light)!;
            Check(motion.Duration.TimeSpan.TotalMilliseconds == (light ? 160 : 240) &&
                motion.KeyFrames[0].Value == 1 && motion.KeyFrames[1] is SplineDoubleKeyFrame { Value: 2 } end &&
                end.KeySpline.ControlPoint1 == new Point(.42, 0) && end.KeySpline.ControlPoint2 == new Point(.58, 1),
                "Smart zoom eases in and out, shortening the transition in Energy Saver.");
        }
        Check(TabPage.SmartAnimation(1, 2, true, true, false) == null &&
            TabPage.SmartAnimation(2, 1, false, false, false) == null,
            "Search and Windows can each suppress the transition.");
        var instant = app.Prefs.InstantMotion;
        var window = app.OpenWindow(new WindowSession { Width = 1100, Height = 760 }, show: false);
        window.ShowInTaskbar = window.ShowActivated = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -30000;
        window.Show();
        try
        {
            app.Prefs.InstantMotion = false;
            var page = window.GetPage(window.OpenTab(origin + "/smart-zoom"));
            await WaitFor(page, "/smart-zoom", token);
            await Idle(window, token);
            await page.Execute("""
                (() => {
                    document.documentElement.style.cssText = "scrollbar-width:none";
                    document.body.style.cssText = "margin:0";
                    document.body.innerHTML = '<main style="height:4000px;background:teal"></main>';
                    const column = document.querySelector("main");
                    column.style.width = (innerWidth * .50 - 24) + "px";
                    column.style.marginLeft = (innerWidth * .15 + 12) + "px";
                    scrollTo(0,1000);
                })()
                """);
            await Task.Delay(150, token);
            var surface = page.FindView;
            var point = new Point(surface.ActualWidth * .30, 160);
            async Task Until(Func<bool> ready, string message)
            {
                for (var n = 0; n < 180 && !ready(); n++) await Task.Delay(20, token);
                Check(ready(), message);
            }
            async Task Verify(double scale, double left, double top)
            {
                await Until(() => !surface.RenderTransform.HasAnimatedProperties &&
                    Math.Abs(surface.RenderTransform.Value.M11 - scale) < .05, $"Smart zoom settles at {scale}.");
                var matrix = surface.RenderTransform.Value;
                var state = await page.Execute("[visualViewport.scale,scrollY]");
                Check(Math.Abs(-matrix.OffsetX / scale - left * surface.ActualWidth) < 5 &&
                    Math.Abs(-matrix.OffsetY / scale + 1000 - top) < 5 && state == "[1,1000]",
                    $"Expected smart zoom to {scale} at {left}, {top}. Got {matrix} {state}");
            }

            var tap = surface.TranslatePoint(point, window);
            SmartZoomClick(window, surface, tap);
            await Verify(2, .15, 1080);
            SmartZoomClick(window, surface, tap);
            await Verify(1, 0, 1000);
            Check(page.PageScale == 1, "Smart zoom leaves site zoom unchanged.");

            Check(await page.SmartZoom(point) && surface.RenderTransform.HasAnimatedProperties == SystemParameters.ClientAreaAnimation,
                "The control follows Windows motion settings.");
            Check(await page.SmartZoom(point), "A second tap can reverse the transition immediately.");
            await Verify(1, 0, 1000);

            app.Prefs.InstantMotion = true;
            Check(await page.SmartZoom(point) && !surface.RenderTransform.HasAnimatedProperties,
                "Reduce animations applies the magnification immediately.");
            await Verify(2, .15, 1080);
            page.ResetZoom();
            await Verify(1, 0, 1000);
            page.SetZoom(1.25);
            await Task.Delay(200, token);
            await page.Execute("scrollTo(0,1000)");
            Check(await page.SmartZoom(point) && Math.Abs(page.PageScale - 1.25) < .001, "Respect existing site zoom.");
            await Verify(1.6, .1875, 1060);
            app.Prefs.InstantMotion = false;
            Check(await page.SmartZoom(point), "Reverse the magnified column on a zoomed site.");
            surface.Visibility = Visibility.Hidden;
            Check(surface.RenderTransform.Value.IsIdentity && !surface.RenderTransform.HasAnimatedProperties,
                "Taking the surface out of view stops smart zoom.");
        }
        finally
        {
            app.Prefs.InstantMotion = instant;
            window.CloseRequested();
        }
    }

    // WPF resolves coordinates and modifiers from dispatcher-local input state.
    // Route to the offscreen control directly, without moving the desktop pointer.
    private static void SmartZoomClick(Window window, FrameworkElement target, Point tap)
    {
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        var mouse = Mouse.PrimaryDevice;
        var source = typeof(MouseDevice).GetField("_inputSource", fields)!;
        var position = typeof(MouseDevice).GetField("_lastPosition", fields)!;
        var oldSource = source.GetValue(mouse);
        var oldPosition = position.GetValue(mouse);
        var presentation = PresentationSource.FromVisual(window)!;
        var keys = new byte[256];
        Check(GetKeyboardState(keys), "Read isolated dispatcher modifiers.");
        try
        {
            var chord = new byte[256];
            chord[0x11] = chord[KeyInterop.VirtualKeyFromKey(Key.LeftCtrl)] = 0x80;
            chord[0x12] = chord[KeyInterop.VirtualKeyFromKey(Key.LeftAlt)] = 0x80;
            Check(SetKeyboardState(chord), "Hold Ctrl+Alt on this dispatcher.");
            source.SetValue(mouse, Activator.CreateInstance(source.FieldType, fields | BindingFlags.Public, null, [presentation], null));
            position.SetValue(mouse, presentation.CompositionTarget!.TransformToDevice.Transform(tap));
            var args = new MouseButtonEventArgs(mouse, Environment.TickCount, MouseButton.Left)
                { RoutedEvent = Mouse.PreviewMouseDownEvent };
            typeof(MouseButtonEventArgs).GetProperty(nameof(MouseButtonEventArgs.ClickCount))!.SetValue(args, 2);
            target.RaiseEvent(args);
            Check(args.Handled, "The page handles the smart zoom shortcut.");
        }
        finally
        {
            position.SetValue(mouse, oldPosition);
            source.SetValue(mouse, oldSource);
            Check(SetKeyboardState(keys), "Restore dispatcher modifiers.");
        }
    }
}
