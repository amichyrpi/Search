using System.Windows.Media.Animation;
using System.Windows.Media.Effects;

namespace Search.Windows;

internal sealed partial class BrowserWindow
{
    // The selection has its own material even when the desktop backdrop is off.
    // Keep the text, badges and reading-progress child out of the optical layer.
    private bool UseLiquidTab(bool square) =>
        Prefs.LiquidTabs && !SystemParameters.HighContrast && browser.Space.Panes.Count <= 1 &&
        (!square || Prefs.LiquidPins && !PinSquareColours);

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
                // A thin highlight falls off quickly into a nearly even centre.
                new(dark ? White(66) : White(194), 0),
                new(dark ? White(46) : White(151), .06),
                new(dark ? White(37) : White(105), .19),
                new(dark ? White(37) : White(100), .78),
                new(dark ? White(44) : White(134), .92),
                new(dark ? White(54) : White(155), .96),
                new(dark ? White(124) : White(208), 1)
            }
        };
        var edge = new LinearGradientBrush
        {
            // Light spans the long edges and fades around both corners.
            StartPoint = new Point(0, .5), EndPoint = new Point(1, .5),
            GradientStops =
            {
                new(dark ? White(32) : Black(38), 0),
                new(dark ? White(89) : White(153), .08),
                new(dark ? White(119) : White(231), .35),
                new(dark ? White(116) : White(225), .72),
                new(dark ? White(86) : White(148), .93),
                new(dark ? White(32) : Black(38), 1)
            }
        };
        fill.Freeze();
        edge.Freeze();
        return (fill, edge);
    }

    private void PaintLens(Border surface)
    {
        var dark = Design.IsDark(Prefs.Look);
        var pixel = 1 / VisualTreeHelper.GetDpi(this).DpiScaleX;
        (surface.Background, surface.BorderBrush) = dark ? DarkLens : LightLens;
        surface.BorderThickness = new Thickness(pixel);
        if (surface is LensBorder lens) lens.SetShadow(dark, pixel);
    }

    private static TranslateTransform StripOffset(Border selection) =>
        selection.RenderTransform is TransformGroup group
            ? (TranslateTransform)group.Children[^1] : (TranslateTransform)selection.RenderTransform;

    private static bool StripInMotion(Border selection)
    {
        var offset = StripOffset(selection);
        return Math.Abs(offset.X - (double)offset.GetAnimationBaseValue(TranslateTransform.XProperty)) > .01 ||
            Math.Abs(selection.Width - (double)selection.GetAnimationBaseValue(FrameworkElement.WidthProperty)) > .01;
    }

    // A row, strip or pin grid can leave the visual tree during a glide.
    // Pause every part of the same lens together, including the optical pass.
    private static readonly DependencyProperty LensClocksProperty =
        DependencyProperty.RegisterAttached("LensClocks", typeof(List<AnimationClock>), typeof(BrowserWindow));

    private static void PlayLens(FrameworkElement surface, IAnimatable target, DependencyProperty property,
        AnimationTimeline? timeline)
    {
        if (timeline == null) return;
        if (surface.GetValue(LensClocksProperty) is not List<AnimationClock> clocks)
        {
            clocks = [];
            surface.SetValue(LensClocksProperty, clocks);
            surface.Unloaded += (_, _) =>
            {
                foreach (var active in clocks) active.Controller!.Pause();
            };
            surface.Loaded += (_, _) =>
            {
                foreach (var active in clocks)
                    if (active.IsPaused) active.Controller!.Resume();
            };
        }
        var clock = timeline.CreateClock();
        clocks.Add(clock);
        clock.Completed += (_, _) =>
        {
            // FillBehavior.Stop restores the base value but leaves a clock
            // attached. Remove only this clock, never a newer retargeted one.
            clocks.Remove(clock);
            clock.Controller!.Remove();
        };
        target.ApplyAnimationClock(property, clock);
    }

    private void RefractTabs(FrameworkElement run, Border surface, Point start, Point end, bool horizontal)
    {
        if (!Design.MotionAllowed || Prefs.SavePower && SleepResources.Saving) return;
        var distance = (end - start).Length;
        if (distance < 1) return;
        var stretch = new ScaleTransform(1, 1, (surface.Width > 0 ? surface.Width : surface.ActualWidth) / 2,
            (surface.Height > 0 ? surface.Height : surface.ActualHeight) / 2);
        if (horizontal && surface == stripSelection)
        {
            // Replace the previous pulse on every resize. Stacking them would
            // multiply the deformation and retain clocks for the entire drag.
            surface.RenderTransform = new TransformGroup { Children = { stretch, StripOffset(surface) } };
        }
        else
        {
            var group = (TransformGroup)surface.RenderTransform;
            group.Children.Insert(0, stretch);
        }
        var pulse = new LensPulse(distance);
        PlayLens(surface, stretch, ScaleTransform.ScaleXProperty, Pulse(horizontal ? 1 : -.6));
        PlayLens(surface, stretch, ScaleTransform.ScaleYProperty, Pulse(horizontal ? -.6 : 1));
        DoubleAnimation Pulse(double factor) => new(1, 1 + factor, TimeSpan.FromSeconds(.5))
            { EasingFunction = pulse, FillBehavior = FillBehavior.Stop };

        // Bend the icons and titles the pane crosses without moving hit targets.
        var direction = end - start;
        direction.Normalize();
        foreach (var row in shortcutRows.Values.OfType<Button>().Distinct())
        {
            if (!row.IsVisible || !run.IsAncestorOf(row)) continue;
            var center = row.TranslatePoint(new Point(row.ActualWidth / 2, row.ActualHeight / 2), run);
            var along = Vector.Multiply(center - start, direction);
            var radius = (horizontal ? row.ActualWidth : row.ActualHeight) / 2;
            if (along < -radius || along > distance + radius || radius <= 0 ||
                Math.Abs(Vector.CrossProduct(center - start, direction)) > (horizontal ? row.ActualHeight : row.ActualWidth) / 2) continue;
            if (row.Template.FindName("Label", row) is not ContentPresenter label || !label.RenderTransform.Value.IsIdentity) continue;
            // A sidebar selection belongs to a row that can be replaced
            // mid-glide. Its neighbours must still finish and release their
            // shaders when that row unloads. The strip has a persistent lens.
            FrameworkElement clockOwner = surface == stripSelection ? surface : label;
            if (label.Effect is RefractingLabel) label.ClearValue(EffectProperty);
            var extent = horizontal ? label.ActualWidth : label.ActualHeight;
            if (label.Effect == null && extent > 2 && RenderCapability.IsPixelShaderVersionSupported(2, 0))
            {
                var travelAxis = horizontal ? new Point(Math.Sign(direction.X), 0) : new Point(0, Math.Sign(direction.Y));
                var effect = new RefractingLabel(travelAxis, extent);
                label.Effect = effect;
                var travel = new LensTravel(distance, along, extent);
                travel.Completed += (_, _) =>
                {
                    if (label.Effect == effect) label.ClearValue(EffectProperty);
                };
                PlayLens(clockOwner, effect, RefractingLabel.LensProperty, travel);
                continue;
            }
            if (along <= 1 || along >= distance - 1) continue;
            var bend = new TranslateTransform();
            label.RenderTransform = bend;
            var axis = horizontal ? TranslateTransform.XProperty : TranslateTransform.YProperty;
            PlayLens(clockOwner, bend, axis, new DoubleAnimation(0, (horizontal ? direction.X : direction.Y) * 3, TimeSpan.FromSeconds(.5))
            {
                EasingFunction = new LensPulse(distance, along, radius), FillBehavior = FillBehavior.Stop
            });
        }
    }

    // Sample the position and speed of the same spring as Design.Settle.
    // Search limits the stretch to 12 percent and attenuates the overlay
    // below 600 points per second. No rendering listener remains at rest.
    private static (double Position, double Speed) LensSample(double distance, double progress)
    {
        const double decay = 13.5;
        var t = progress * .5;
        var frequency = Math.Sqrt(320 - decay * decay);
        var envelope = Math.Exp(-decay * t);
        var sine = Math.Sin(frequency * t) / frequency;
        return (distance * (1 - envelope * (Math.Cos(frequency * t) + decay * sine)),
            distance * Math.Abs(320 * envelope * sine));
    }

    private sealed class LensPulse(double distance, double? crossing = null, double radius = 0) : IEasingFunction
    {
        public double Ease(double normalizedTime)
        {
            var (position, speed) = LensSample(distance, normalizedTime);
            if (crossing == null) return Math.Min(.12, speed / 10000);
            var phase = Math.Clamp((position - crossing.Value) / radius, -1, 1);
            return Math.Sin(phase * Math.PI) * Math.Min(1, speed / 600);
        }
    }

    private sealed class LensTravel : PointAnimationBase
    {
        private readonly double distance, along, extent;

        internal LensTravel(double distance, double along, double extent)
        {
            (this.distance, this.along, this.extent) = (distance, along, extent);
            Duration = TimeSpan.FromSeconds(.5);
            FillBehavior = FillBehavior.Stop;
        }

        protected override Freezable CreateInstanceCore() => new LensTravel(distance, along, extent);

        protected override Point GetCurrentValueCore(Point from, Point to, AnimationClock clock)
        {
            var (position, speed) = LensSample(distance, clock.CurrentProgress ?? 0);
            return new Point((position - along) / extent, Math.Min(1, speed / 600));
        }
    }

    private static DoubleAnimationBase? LensMotion(double from, double to) =>
        Design.Settle(from, to, liquid: true);
}

// Paint the contact shadow with the moving selection. An effect on the row
// would also rasterize the title, icon and controls during the transition.
internal sealed class LensBorder : Border
{
    private static readonly Brush DarkContact = Shadow(52, 200);
    private static readonly Brush LightContact = Shadow(18, 54);
    private Pen? contact;

    internal void SetShadow(bool dark, double pixel)
    {
        var brush = dark ? DarkContact : LightContact;
        if (contact?.Brush == brush && contact.Thickness == pixel) return;
        contact = new Pen(brush, pixel);
        contact.Freeze();
        InvalidateVisual();
    }

    private static Brush Shadow(byte top, byte bottom)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(.5, 0), EndPoint = new Point(.5, 1),
            GradientStops =
            {
                new(Color.FromArgb(top, 0, 0, 0), 0),
                new(Color.FromArgb(0, 0, 0, 0), .32),
                new(Color.FromArgb(0, 0, 0, 0), .68),
                new(Color.FromArgb(bottom, 0, 0, 0), 1)
            }
        };
        brush.Freeze();
        return brush;
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (contact != null && ActualWidth > 0 && ActualHeight > 0)
        {
            var pixel = BorderThickness.Top;
            var radius = CornerRadius.TopLeft;
            dc.DrawRoundedRectangle(null, contact,
                new Rect(-pixel / 2, -pixel / 2, ActualWidth + pixel, ActualHeight + pixel),
                radius + pixel / 2, radius + pixel / 2);
        }
        base.OnRender(dc);
    }
}

// Only the content presenter is sampled. The lens, progress fill, focus and
// pointer targets are live WPF visuals outside the shader, even during a drag.
internal sealed class RefractingLabel : ShaderEffect
{
    private static readonly PixelShader Shader = LoadShader();
    private static readonly DependencyProperty InputProperty =
        RegisterPixelShaderSamplerProperty("Input", typeof(RefractingLabel), 0, SamplingMode.Bilinear);
    private static readonly DependencyProperty AxisProperty = DependencyProperty.Register("Axis", typeof(Point),
        typeof(RefractingLabel), new UIPropertyMetadata(default(Point), PixelShaderConstantCallback(0)));
    internal static readonly DependencyProperty LensProperty = DependencyProperty.Register("Lens", typeof(Point),
        typeof(RefractingLabel), new UIPropertyMetadata(default(Point), PixelShaderConstantCallback(1)));
    private static readonly DependencyProperty StrengthProperty = DependencyProperty.Register("Strength", typeof(double),
        typeof(RefractingLabel), new UIPropertyMetadata(0d, PixelShaderConstantCallback(2)));

    public RefractingLabel()
    {
        PixelShader = Shader;
        UpdateShaderValue(InputProperty);
        UpdateShaderValue(AxisProperty);
        UpdateShaderValue(LensProperty);
        UpdateShaderValue(StrengthProperty);
    }

    internal RefractingLabel(Point axis, double extent) : this()
    {
        SetValue(AxisProperty, axis);
        SetValue(StrengthProperty, Math.Min(.10, 3 / extent));
    }

    private static PixelShader LoadShader()
    {
        using var stream = typeof(RefractingLabel).Assembly.GetManifestResourceStream("LiquidTab.ps");
        var shader = new PixelShader();
        shader.SetStreamSource(stream!);
        shader.Freeze();
        return shader;
    }
}
