using System.Windows.Automation;
using Bones = System.Windows.Shapes.Path;

namespace Search.Windows;

internal static partial class SmokeTest
{
    // LayoutUpdated also fires for unrelated windows on this dispatcher.
    // Count only passes that actually arrange the loading view.
    private sealed class PeekLayoutHost : Decorator
    {
        internal int Layouts { get; private set; }

        protected override Size ArrangeOverride(Size size)
        {
            Layouts++;
            return base.ArrangeOverride(size);
        }
    }

    private static async Task ExercisePeekSkeleton(App app, string origin, Func<Workspace, BrowserWindow> present, CancellationToken token)
    {
        var opener = new Tab { Url = origin + "/peek-skeleton" };
        var window = present(new Workspace { Tabs = [opener], ActiveId = opener.Id });
        var instant = app.Prefs.InstantMotion;
        var host = new Window
        {
            WindowStyle = WindowStyle.None, ShowActivated = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -30000, Top = -30000,
            Width = 840, Height = 670
        };
        try
        {
            app.Prefs.InstantMotion = true;
            var page = window.GetPage(opener);
            await WaitFor(page, "/peek-skeleton", token);
            window.PeekLink(page, new Uri(origin + "/loading"));
            Grid? Current() => VisualChildren(window).OfType<Grid>()
                .FirstOrDefault(element => AutomationProperties.GetAutomationId(element) == "PeekSkeleton");
            Check(Current() == null, "A new Peek waits before showing its loading shapes.");
            for (var attempt = 0; attempt < 120 && Current() == null; attempt++) await Task.Delay(20, token);
            Check(Current() is { IsHitTestVisible: false } still && VisualChildren(still).OfType<Bones>().Single().Fill is SolidColorBrush,
                "Reduced motion shows a static, noninteractive placeholder.");
            window.RunShortcut(Key.Escape, ModifierKeys.None);
            Check(Current() == null, "Dismissing the loading page removes its placeholder.");

            // Exercise the motion branch even on desktops whose system
            // setting suppresses animation, without changing that setting.
            var surface = window.AnimatedPeekFixture();
            surface.Width = 800;
            var meter = new PeekLayoutHost { Child = surface };
            host.Content = meter;
            host.Show();
            await Idle(window, token);
            var bone = VisualChildren(surface).OfType<Bones>().Single();
            var brush = (LinearGradientBrush)bone.Fill;
            var offset = (TranslateTransform)brush.Transform;
            Check(bone.Data is GeometryGroup { IsFrozen: true } shapes && shapes.Children.Count == 18 &&
                Math.Abs(shapes.Bounds.Width - 736) < .1 && !surface.IsHitTestVisible &&
                brush.StartPoint.X == -240 && brush.EndPoint.X == 240 && offset.HasAnimatedProperties,
                "A 480-point sweep is confined to the loading shapes in an 800-point Peek.");
            var start = offset.X;
            var before = meter.Layouts;
            await Task.Delay(3000, token);
            var layouts = meter.Layouts - before;
            Check(Math.Abs(offset.X - start) > .01 && layouts < 10,
                $"The highlight moves on the brush without laying out the window each frame ({layouts} layouts).");
            host.Content = null;
            await Idle(window, token);
            Check(!offset.HasAnimatedProperties, "Removing the loading view stops its sweep.");
            host.Content = meter;
            await Idle(window, token);
            Check(offset.HasAnimatedProperties, "Reattaching the same view restarts the highlight.");
            surface.Width = 400;
            await Idle(window, token);
            Check(brush.StartPoint.X == -120 && brush.EndPoint.X == 120 && Math.Abs(bone.Data.Bounds.Width - 336) < .1,
                "A narrower Peek resizes both the sweep and the page outline.");
        }
        finally
        {
            host.Close();
            if (!window.IsClosed) window.CloseRequested();
            app.Prefs.InstantMotion = instant;
        }
    }
}

internal sealed partial class BrowserWindow
{
    internal Grid AnimatedPeekFixture() => PeekSkeleton(motion: true);
}
