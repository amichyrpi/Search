using System.Globalization;
using System.Windows.Automation;
using System.Windows.Automation.Peers;

namespace Search.Windows;

internal sealed class DeveloperPerformanceChart : FrameworkElement
{
    private static readonly Dictionary<string, Brush> ColorsByType = new()
    {
        ["Loading"] = Brushes.CornflowerBlue, ["Scripting"] = Brushes.Goldenrod, ["Rendering"] = Brushes.MediumPurple,
        ["Painting"] = Brushes.MediumSeaGreen, ["System"] = Brushes.Gray, ["Timings"] = Brushes.Coral
    };
    private readonly List<(Rect Bounds, int Index)> regions = [];
    private readonly Pen selectedPen = new(Brushes.DeepSkyBlue, 2);
    private readonly Pen matchPen = new(Brushes.OrangeRed, 1.5);
    private readonly Pen insightPen = new(Brushes.MediumTurquoise, 1.5);
    private static readonly IReadOnlySet<int> NoInsightEvents = new HashSet<int>();
    private IReadOnlySet<int> insightEvents = NoInsightEvents;
    private readonly Brush selection = new SolidColorBrush(Color.FromArgb(64, 87, 160, 255));
    private double? down;
    private double dragX;
    private PerformanceRange range;
    private DeveloperPerformanceEvent[] events = [];
    private HashSet<int> matches = [];
    private HashSet<int> dimmed = [];
    private DeveloperPerformanceHides? hides;
    internal void SetDimmed(HashSet<int> indices)
    {
        dimmed = indices;
        InvalidateVisual();
    }
    private int selected = -1;
    private IReadOnlyList<DeveloperPerformanceAnnotation> annotations = [];
    private DeveloperPerformanceAnnotation? currentNote;
    internal event Action<int>? Picked;
    internal event Action<PerformanceRange>? Zoomed;
    internal event Action? Reset;

    internal DeveloperPerformanceChart()
    {
        ClipToBounds = true;
        Focusable = true;
        ToolTip = "Click an event to inspect it. Drag to zoom. Double-click to show the full recording.";
        AutomationProperties.SetAutomationId(this, "WebInspectorPerformanceChart");
        AutomationProperties.SetName(this, "Performance timeline");
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);

    internal void Update(DeveloperPerformanceEvent[] data, PerformanceRange window, HashSet<int> found, int focus,
        IReadOnlyList<DeveloperPerformanceAnnotation>? notes = null, DeveloperPerformanceAnnotation? current = null,
        IReadOnlySet<int>? insight = null, DeveloperPerformanceHides? hidden = null)
    {
        annotations = notes ?? [];
        currentNote = current;
        insightEvents = insight ?? NoInsightEvents;
        hides = hidden;
        events = data;
        range = window;
        selected = focus;
        matches = found;
        var highlight = insightEvents.Count switch
        {
            0 => "",
            1 => " Insight highlights 1 event.",
            _ => $" Insight highlights {insightEvents.Count:N0} events."
        };
        AutomationProperties.SetHelpText(this, $"{window.Start:N1} ms to {window.End:N1} ms. {data.Length:N0} events.{highlight}");
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        regions.Clear();
        var width = ActualWidth;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        if (width <= 0 || range.Span <= 0 || events.Length == 0) return;
        var ink = TryFindResource("Ink") as Brush ?? SystemColors.ControlTextBrush;
        var guide = new Pen(TryFindResource("Hairline") as Brush ?? Brushes.DarkGray, 1);
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        foreach (var tick in DeveloperPerformanceRuler.Ticks(range, width))
        {
            var x = (tick - range.Start) * width / range.Span;
            dc.DrawLine(guide, new Point(x, 0), new Point(x, ActualHeight));
            Label(DeveloperPerformanceRuler.Label(tick), x + 3, 0, ink, Math.Min(75, width - x - 5));
        }
        var heap = events.Where(item => item.HeapBytes.HasValue && item.Start >= range.Start && item.Start <= range.End).ToArray();
        var heapHeight = heap.Length > 0 ? Math.Min(30, ActualHeight * .22) : 0;
        var lanes = Math.Clamp(events.Max(item => item.Depth) + 3, 4, 12);
        var laneHeight = Math.Clamp((ActualHeight - 15 - heapHeight) / lanes, 2, 18);
        // Timings, network and the sampled JS call stack occupy separate lanes.
        for (var i = 0; i < events.Length; i++)
        {
            if (hides?.Hidden.Contains(i) == true) continue;
            var item = events[i];
            if (item.Start > range.End) break;
            if (item.End < range.Start || item.HeapBytes.HasValue) continue;
            var depth = hides?.Depths[i] ?? item.Depth;
            var lane = item switch
            {
                { Type: "JavaScriptFrame" } => 2 + Math.Min(depth, lanes - 3),
                { Category: "Loading" } => 1,
                { Category: "Timings" or "Painting" } => 0,
                _ => 2 + Math.Min(depth, lanes - 3)
            };
            // Keep a point event at the end of the range visible and selectable.
            var left = Math.Min(Math.Max(0, width - 1.5), Math.Clamp((item.Start - range.Start) / range.Span, 0, 1) * width);
            var right = Math.Clamp((item.End - range.Start) / range.Span, 0, 1) * width;
            var rect = new Rect(left, 15 + lane * laneHeight, Math.Min(width - left, Math.Max(1.5, right - left - 0.5)), laneHeight - 1);
            regions.Add((rect, i));
            var color = SystemParameters.HighContrast ? SystemColors.HighlightBrush : ColorsByType[item.Category];
            var dim = !SystemParameters.HighContrast && dimmed.Contains(i) && i != selected && !matches.Contains(i) && !insightEvents.Contains(i);
            if (dim) dc.PushOpacity(.35);
            dc.DrawRectangle(color, null, rect);
            if (rect.Width >= 38 && laneHeight >= 11) Label(item.Title, left + 3, rect.Y - 1,
                SystemParameters.HighContrast ? SystemColors.HighlightTextBrush : Brushes.Black, rect.Width - 6);
            if (dim) dc.Pop();
        }
        if (heapHeight > 0)
        {
            var lower = heap.Min(sample => sample.HeapBytes!.Value);
            var upper = heap.Max(sample => sample.HeapBytes!.Value);
            var line = new Pen(SystemParameters.HighContrast ? ink : Brushes.MediumSeaGreen, 1.5);
            Point? previous = null;
            foreach (var sample in heap)
            {
                var fraction = (sample.HeapBytes!.Value - lower) / Math.Max(1, upper - lower);
                var point = new Point(X(sample.Start), ActualHeight - 2 - fraction * Math.Max(1, heapHeight - 4));
                if (previous != null) dc.DrawLine(line, previous.Value, point);
                dc.DrawEllipse(line.Brush, null, point, 1.5, 1.5);
                previous = point;
            }
            if (heapHeight > 14) Label($"JS heap · {lower / 1048576:N1}–{upper / 1048576:N1} MiB", 3, ActualHeight - heapHeight, ink, width - 6);
        }
        foreach (var hit in regions)
            if (hit.Index == selected) dc.DrawRectangle(null, selectedPen, hit.Bounds);
            else if (matches.Contains(hit.Index)) dc.DrawRectangle(null, matchPen, hit.Bounds);
            else if (insightEvents.Contains(hit.Index))
                dc.DrawRectangle(null, SystemParameters.HighContrast ? guide : insightPen, hit.Bounds);
        double X(double time) => Math.Clamp((time - range.Start) / range.Span, 0, 1) * width;
        foreach (var note in annotations)
        {
            if (note.Range.End < range.Start || note.Range.Start > range.End) continue;
            var pen = note == currentNote ? selectedPen : matchPen;
            var left = X(note.Range.Start);
            dc.DrawLine(pen, new(left, 13), new(Math.Max(left + 3, X(note.Range.End)), 13));
            if (note != currentNote || note.From == null || note.To == null) continue;
            var source = note.From.Find(events);
            var target = note.To.Find(events);
            if (source < 0 || target < 0) continue;
            var startBox = regions.FirstOrDefault(region => region.Index == source).Bounds;
            var endBox = regions.FirstOrDefault(region => region.Index == target).Bounds;
            if (startBox.Width <= 0 || endBox.Width <= 0) continue;
            var startPoint = new Point(startBox.Left + startBox.Width / 2, startBox.Top + 5);
            var endPoint = new Point(endBox.Left + endBox.Width / 2, endBox.Top + 5);
            dc.DrawLine(pen, startPoint, endPoint);
            dc.DrawEllipse(pen.Brush, null, endPoint, 3, 3);
        }
        if (down is double start)
            dc.DrawRectangle(selection, null, new Rect(new Point(start, 0), new Point(dragX, ActualHeight)));

        void Label(string value, double x, double y, Brush brush, double room)
        {
            if (room < 5) return;
            var text = new FormattedText(value, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                new Typeface(ChromeFonts.Text, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal), 10, brush, dpi)
            { MaxTextWidth = room, MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis };
            dc.DrawText(text, new Point(x, y));
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) Reset?.Invoke();
        else if (CaptureMouse()) down = dragX = e.GetPosition(this).X;
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (!down.HasValue) return;
        dragX = Math.Clamp(e.GetPosition(this).X, 0, ActualWidth);
        InvalidateVisual();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        down = null;
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (down is not double start || ActualWidth <= 0) return;
        var point = e.GetPosition(this);
        ReleaseMouseCapture();
        if (Math.Abs(point.X - start) < 4)
        {
            if (EventAt(point) is { } hit) Picked?.Invoke(hit);
        }
        else
        {
            var stop = Math.Clamp(point.X, 0, ActualWidth);
            double At(double x) => range.Start + x / ActualWidth * range.Span;
            Zoomed?.Invoke(new PerformanceRange(At(Math.Min(start, stop)), At(Math.Max(start, stop))));
        }
        e.Handled = true;
    }
    internal int? EventAt(Point point)
    {
        for (var i = regions.Count - 1; i >= 0; i--)
            if (regions[i].Bounds.Contains(point)) return regions[i].Index;
        return null;
    }

}
