using System.Globalization;
using System.Windows.Automation;
using System.Windows.Automation.Peers;

namespace Search.Windows;

internal sealed class DeveloperNetworkOverview : FrameworkElement
{
    private DeveloperNetworkRequest[] requests = [];
    private double[] marks = [];
    private NetworkOverviewDrag? drag;
    private static readonly Brush Dim = new SolidColorBrush(Color.FromArgb(65, 122, 122, 122));
    private static readonly Dictionary<int, Brush> ColorsByType = [];
    internal bool ColorByType { get; set; } = true;
    internal DeveloperNetworkTiming Scale { get; private set; } = new(0, .1);
    internal DeveloperNetworkTiming? Selection { get; private set; }
    internal event Action? Changed;

    internal DeveloperNetworkOverview()
    {
        Height = 50;
        Margin = new Thickness(6, 0, 6, 1);
        ClipToBounds = true;
        Focusable = true;
        ToolTip = "Drag to select a time range. Drag its edges to resize. Double-click or press Escape to reset.";
        AutomationProperties.SetAutomationId(this, "WebInspectorNetworkOverview");
        AutomationProperties.SetName(this, "Overview time selection");
    }

    internal void Update(DeveloperNetworkRequest[] rows, double[] milestones)
    {
        requests = rows;
        marks = milestones;
        Scale = new(rows, milestones);
        AutomationProperties.SetHelpText(this, Selection is { } range
            ? $"{(range.Origin - Scale.Origin) * 1000:0} ms to {(range.End - Scale.Origin) * 1000:0} ms"
            : "Whole recording");
        InvalidateVisual();
    }

    internal void Reset()
    {
        Selection = null;
        drag = null;
        if (IsMouseCaptured) ReleaseMouseCapture();
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        if (e.ClickCount == 2)
        {
            Reset();
            Changed?.Invoke();
        }
        else if (CaptureMouse()) drag = new(Scale, Selection, ActualWidth, e.GetPosition(this).X);
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var x = e.GetPosition(this).X;
        if (drag is { } active)
        {
            var next = active.Move(x);
            if (next == Selection) return;
            Selection = next;
            Changed?.Invoke();
        }
        else
        {
            var mode = new NetworkOverviewDrag(Scale, Selection, ActualWidth, x).Mode;
            Cursor = mode is NetworkDrag.Lower or NetworkDrag.Upper ? Cursors.SizeWE :
                mode == NetworkDrag.Slide ? Cursors.SizeAll : Cursors.Arrow;
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (IsMouseCaptured) ReleaseMouseCapture();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e) => drag = null;

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        Reset();
        Changed?.Invoke();
        e.Handled = true;
    }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        var width = ActualWidth;
        var ink = TryFindResource("Ink") as Brush ?? SystemColors.ControlTextBrush;
        var font = new Typeface(ChromeFonts.Mono, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        foreach (var (offset, fraction) in Scale.Ticks(width))
        {
            var x = width * fraction;
            dc.DrawRectangle(Dim, null, new Rect(x, 15, 1, 35));
            var text = offset >= 1 ? $"{offset:0.##} s" : $"{offset * 1000:0.##} ms";
            dc.DrawText(new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                font, 10, ink, VisualTreeHelper.GetDpi(this).PixelsPerDip), new Point(x + 2, 0));
        }
        foreach (var request in requests)
        {
            if (request.Started is not double start) continue;
            var x = Scale.Fraction(start) * width;
            var end = Scale.Fraction(request.Ended ?? request.Received ?? start) * width;
            dc.DrawRectangle(ResourceBrush(request, ColorByType), null, new Rect(x, 16 + (request.Number % 6) * 5, Math.Max(1, end - x), 4));
        }
        foreach (var mark in marks)
            if (mark >= Scale.Origin && mark <= Scale.End)
                dc.DrawRectangle(Brushes.IndianRed, null, new Rect(Scale.Fraction(mark) * width, 15, 1, 35));
        if (Selection is not { } range) return;
        var low = Scale.Fraction(range.Origin) * width;
        var high = Scale.Fraction(range.End) * width;
        dc.DrawRectangle(Dim, null, new Rect(0, 15, low, 35));
        dc.DrawRectangle(Dim, null, new Rect(high, 15, width - high, 35));
        foreach (var x in new[] { low, high })
        {
            dc.DrawRectangle(Brushes.DodgerBlue, null, new Rect(x, 15, 1, 35));
            dc.DrawRoundedRectangle(Brushes.DodgerBlue, null, new Rect(x - 2, 25, 5, 14), 2, 2);
        }
    }

    internal static Brush ResourceBrush(DeveloperNetworkRequest request, bool color)
    {
        if (!color) return Brushes.DodgerBlue;
        var rgb = DeveloperNetworkTiming.ResourceColor(request);
        if (!ColorsByType.TryGetValue(rgb, out var brush))
        {
            brush = new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
            brush.Freeze();
            ColorsByType.Add(rgb, brush);
        }
        return brush;
    }
}

// Realize only the visible rows. Recycled cells receive the request and its shared ruler together.
internal sealed class NetworkWaterfall : FrameworkElement
{
    internal sealed record Bar(DeveloperNetworkRequest Request, DeveloperNetworkTiming Scale, bool Color,
        double? Received, double? Ended, int TypeColor);

    public static readonly DependencyProperty DataProperty = DependencyProperty.Register("Data", typeof(Bar),
        typeof(NetworkWaterfall), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public NetworkWaterfall() => Height = 14;

    protected override void OnRender(DrawingContext dc)
    {
        if (GetValue(DataProperty) is not Bar bar) return;
        foreach (var segment in DeveloperNetworkTiming.Segments(bar.Request))
        {
            if (segment.End < bar.Scale.Origin || segment.Start > bar.Scale.End) continue;
            var x = ActualWidth * bar.Scale.Fraction(segment.Start);
            var width = Math.Max(1, ActualWidth * bar.Scale.Fraction(segment.End) - x);
            var brush = segment.Phase switch
            {
                NetworkPhase.BeforeSend => Brushes.Gray,
                NetworkPhase.Waiting => Brushes.MediumSeaGreen,
                NetworkPhase.Receiving => DeveloperNetworkOverview.ResourceBrush(bar.Request, bar.Color),
                _ => Brushes.SlateGray
            };
            var height = segment.Phase == NetworkPhase.Receiving ? 10 : 5;
            dc.DrawRectangle(brush, null, new Rect(x, (14 - height) / 2.0, width, height));
        }
    }
}
