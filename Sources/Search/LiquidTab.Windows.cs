using System.Windows.Media.Animation;

namespace Search.Windows;

internal sealed partial class BrowserWindow
{
    // The selection has its own material even when the desktop backdrop is off.
    // Keep the text, badges and reading-progress child out of the optical layer.
    private bool UseLiquidTab(bool square) =>
        Prefs.LiquidTabs && !SystemParameters.HighContrast && browser.Space.Panes.Count <= 1 &&
        (top || !icons && !OpeningIcons) && (!square || Prefs.LiquidPins && !PinSquareColours);

    private static readonly (Brush Fill, Brush Edge) DarkLens = LensBrushes(true);
    private static readonly (Brush Fill, Brush Edge) LightLens = LensBrushes(false);

    private static (Brush, Brush) LensBrushes(bool dark)
    {
        static Color White(byte alpha) => Color.FromArgb(alpha, 255, 255, 255);
        static Color Black(byte alpha) => Color.FromArgb(alpha, 0, 0, 0);
        var fill = new LinearGradientBrush
        {
            StartPoint = new Point(.5, 0), EndPoint = new Point(.5, 1),
            GradientStops =
            {
                new(dark ? White(48) : White(182), 0),
                new(dark ? White(32) : White(105), .18),
                new(dark ? White(34) : White(96), .75),
                new(dark ? White(46) : White(150), 1)
            }
        };
        var edge = new LinearGradientBrush
        {
            // The strongest reflections sit along the horizontal edges.
            // Keep the short ends dim, especially around the leading icon.
            StartPoint = new Point(.18, 0), EndPoint = new Point(.82, 1),
            GradientStops =
            {
                new(dark ? White(20) : Black(24), 0), new(White(108), .18),
                new(dark ? White(16) : Black(27), .38), new(dark ? White(12) : Black(28), .62),
                new(White(132), .82), new(dark ? White(20) : Black(25), 1)
            }
        };
        fill.Freeze();
        edge.Freeze();
        return (fill, edge);
    }

    private void PaintLens(Border surface)
    {
        (surface.Background, surface.BorderBrush) = Design.IsDark(Prefs.Look) ? DarkLens : LightLens;
        surface.BorderThickness = new Thickness(1 / VisualTreeHelper.GetDpi(this).DpiScaleX);
    }

    private static TranslateTransform StripOffset(Border selection) =>
        selection.RenderTransform is TransformGroup group
            ? (TranslateTransform)group.Children[^1] : (TranslateTransform)selection.RenderTransform;

    private void RefractTabs(FrameworkElement run, Border surface, Point start, Point end, bool horizontal)
    {
        if (!Design.MotionAllowed || Prefs.SavePower && SleepResources.Saving) return;
        var distance = (end - start).Length;
        if (distance < 1) return;
        var stretch = new ScaleTransform(1, 1, (surface.Width > 0 ? surface.Width : surface.ActualWidth) / 2,
            (surface.Height > 0 ? surface.Height : surface.ActualHeight) / 2);
        var group = surface.RenderTransform as TransformGroup ??
            new TransformGroup { Children = { surface.RenderTransform } };
        group.Children.Insert(0, stretch);
        surface.RenderTransform = group;
        var pulse = new LensPulse(distance);
        stretch.BeginAnimation(ScaleTransform.ScaleXProperty, Pulse(horizontal ? 1 : -.6));
        stretch.BeginAnimation(ScaleTransform.ScaleYProperty, Pulse(horizontal ? -.6 : 1));
        DoubleAnimation Pulse(double factor) => new(1, 1 + factor, TimeSpan.FromSeconds(.5))
            { EasingFunction = pulse, FillBehavior = FillBehavior.Stop };

        // Bend the icons and titles the pane crosses without moving hit targets.
        var direction = end - start;
        direction.Normalize();
        foreach (var row in shortcutRows.Values.OfType<Button>().Distinct())
        {
            if (!row.IsVisible || !run.IsAncestorOf(row) ||
                row.Template.FindName("Label", row) is not ContentPresenter label || !label.RenderTransform.Value.IsIdentity) continue;
            var center = row.TranslatePoint(new Point(row.ActualWidth / 2, row.ActualHeight / 2), run);
            var along = Vector.Multiply(center - start, direction);
            var radius = (horizontal ? row.ActualWidth : row.ActualHeight) / 2;
            if (along <= 1 || along >= distance - 1 || radius <= 0 ||
                Math.Abs(Vector.CrossProduct(center - start, direction)) > (horizontal ? row.ActualHeight : row.ActualWidth) / 2) continue;
            var bend = new TranslateTransform();
            label.RenderTransform = bend;
            var axis = horizontal ? TranslateTransform.XProperty : TranslateTransform.YProperty;
            bend.BeginAnimation(axis, new DoubleAnimation(0, (horizontal ? direction.X : direction.Y) * 3, TimeSpan.FromSeconds(.5))
            {
                EasingFunction = new LensPulse(distance, along, radius), FillBehavior = FillBehavior.Stop
            });
        }
    }

    // Sample the position and speed of the same spring as Design.Settle.
    // Search limits the stretch to 12 percent and attenuates the overlay
    // below 600 points per second. No rendering listener remains at rest.
    private sealed class LensPulse(double distance, double? crossing = null, double radius = 0) : IEasingFunction
    {
        public double Ease(double normalizedTime)
        {
            const double decay = 13.5;
            var t = normalizedTime * .5;
            var frequency = Math.Sqrt(320 - decay * decay);
            var envelope = Math.Exp(-decay * t);
            var sine = Math.Sin(frequency * t) / frequency;
            var speed = distance * Math.Abs(320 * envelope * sine);
            if (crossing == null) return Math.Min(.12, speed / 10000);
            var position = distance * (1 - envelope * (Math.Cos(frequency * t) + decay * sine));
            var phase = Math.Clamp((position - crossing.Value) / radius, -1, 1);
            return Math.Sin(phase * Math.PI) * Math.Min(1, speed / 600);
        }
    }

    private static DoubleAnimationBase? LensMotion(double from, double to) =>
        Design.Settle(from, to, liquid: true);
}
