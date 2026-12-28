using System.Windows.Media.Effects;

namespace Search.Windows;

internal sealed partial class BrowserWindow
{
    // Use the sibling below the overlay, never the whole window. This keeps
    // controls out of the texture and avoids a recursive visual brush.
    internal void PanelGround(Border panel, FrameworkElement? page = null)
    {
        if (!LoginOfferGlass) return;
        var source = page ?? chrome;
        var original = panel.Background;
        var originalEdge = panel.BorderBrush;
        var material = new PanelMaterial();
        Rect region = Rect.Empty;
        double corner = 0;
        var style = Prefs.GlassStyle;

        void Update(object? sender, EventArgs args)
        {
            if (!panel.IsVisible || !source.IsVisible || !LoginOfferGlass ||
                panel.ActualWidth <= 0 || panel.ActualHeight <= 0 ||
                PresentationSource.FromVisual(panel) != PresentationSource.FromVisual(source))
            {
                Clear();
                return;
            }
            var crop = new Rect(panel.TranslatePoint(new Point(), source), panel.RenderSize);
            if (region != crop || corner != panel.CornerRadius.TopLeft || style != Prefs.GlassStyle)
            {
                region = crop;
                corner = panel.CornerRadius.TopLeft;
                style = Prefs.GlassStyle;
                material.Update(source, crop, corner, style, (Brush)FindResource("Ground"));
            }
            // Themes can change the opacity of Home while its editor is open.
            if (panel.Background != material.Brush)
            {
                original = panel.Background;
                material.Brush.Opacity = original?.Opacity ?? 1;
                panel.SetCurrentValue(Border.BackgroundProperty, material.Brush);
                if (page != null || panel.BorderBrush == originalEdge)
                    panel.SetCurrentValue(Border.BorderBrushProperty, LoginOfferEdge);
            }
        }

        void Clear()
        {
            if (region.IsEmpty) return;
            region = Rect.Empty;
            material.Disconnect();
            if (panel.Background == material.Brush) panel.SetCurrentValue(Border.BackgroundProperty, original);
            if (panel.BorderBrush == FrostedEdge || panel.BorderBrush == LiquidEdge)
                panel.SetCurrentValue(Border.BorderBrushProperty, originalEdge);
        }

        panel.Loaded += (_, _) =>
        {
            panel.LayoutUpdated += Update;
            Update(null, EventArgs.Empty);
        };
        panel.Unloaded += (_, _) =>
        {
            panel.LayoutUpdated -= Update;
            Clear();
        };
    }
}

// Hold one live, downsampled crop per visible panel. The overscan keeps the
// blur kernel away from the rectangle's own boundary. Only the paint is
// filtered, leaving the field, list and caret at native screen resolution.
internal sealed class PanelMaterial
{
    private readonly VisualBrush sample = new() { ViewboxUnits = BrushMappingMode.Absolute, AutoLayoutContent = false };
    private readonly Border glass = new();
    private readonly Border veil = new();
    private readonly Grid surface = new() { ClipToBounds = true };
    internal VisualBrush Brush { get; }

    internal PanelMaterial()
    {
        surface.Children.Add(glass);
        surface.Children.Add(veil);
        Brush = new VisualBrush(surface) { AutoLayoutContent = false, ViewboxUnits = BrushMappingMode.Absolute };
    }

    internal void Disconnect() => sample.Visual = null;

    internal void Update(FrameworkElement source, Rect region, double radius, GlassStyle style, Brush ground)
    {
        const double pad = 12;
        var liquid = style == GlassStyle.Liquid;
        var size = new Size(region.Width / 2, region.Height / 2);
        sample.Visual = source;
        region.Inflate(pad * 2, pad * 2);
        sample.Viewbox = region;
        if (glass.Child is not Border blur)
        {
            blur = new Border { Background = sample, Margin = new Thickness(-pad) };
            glass.Child = blur;
        }
        blur.Effect = new BlurEffect { Radius = liquid ? 5 : 10, RenderingBias = RenderingBias.Performance };
        glass.Effect = liquid ? new PanelLens(size, radius) : null;
        var tint = ground.CloneCurrentValue();
        tint.Opacity = liquid ? .76 : .86;
        veil.Background = tint;
        Brush.Viewbox = new Rect(size);
        surface.Measure(size);
        surface.Arrange(new Rect(size));
    }
}

internal sealed class PanelLens : ShaderEffect
{
    private static readonly PixelShader Shader = LoadShader();
    private static readonly DependencyProperty InputProperty =
        RegisterPixelShaderSamplerProperty("Input", typeof(PanelLens), 0, SamplingMode.Bilinear);
    private static readonly DependencyProperty StepProperty = DependencyProperty.Register("Step", typeof(Point),
        typeof(PanelLens), new UIPropertyMetadata(default(Point), PixelShaderConstantCallback(0)));
    private static readonly DependencyProperty RadiusProperty = DependencyProperty.Register("Radius", typeof(double),
        typeof(PanelLens), new UIPropertyMetadata(10d, PixelShaderConstantCallback(1)));

    public PanelLens()
    {
        PixelShader = Shader;
        UpdateShaderValue(InputProperty);
        UpdateShaderValue(StepProperty);
        UpdateShaderValue(RadiusProperty);
    }

    internal PanelLens(Size size, double radius) : this()
    {
        SetValue(StepProperty, new Point(.5 / size.Width, .5 / size.Height));
        SetValue(RadiusProperty, radius);
    }

    private static PixelShader LoadShader()
    {
        using var stream = typeof(PanelLens).Assembly.GetManifestResourceStream("LiquidPanel.ps");
        var shader = new PixelShader();
        shader.SetStreamSource(stream!);
        shader.Freeze();
        return shader;
    }
}
