using System.Diagnostics;
using System.Windows.Threading;

namespace Search.Windows;

/// <summary>Remember each Settings section independently. Search results have no saved position.</summary>
internal sealed class ScrollKept
{
    private readonly ScrollViewer scroll;
    private readonly ScrollGlide glide;
    private readonly Dictionary<string, double> offsets = [];
    private readonly DispatcherTimer settle;
    private string? section;
    private double? pending;

    internal ScrollKept(ScrollViewer scroll, Func<bool> smooth)
    {
        this.scroll = scroll;
        settle = new DispatcherTimer(DispatcherPriority.Background, scroll.Dispatcher) { Interval = TimeSpan.FromMilliseconds(500) };
        settle.Tick += (_, _) => Settle();
        scroll.Loaded += (_, _) => Restore();
        scroll.Unloaded += (_, _) => settle.Stop();
        scroll.ScrollChanged += (_, args) =>
        {
            if (args.OriginalSource != scroll || !scroll.IsLoaded || section == null) return;
            if (pending.HasValue) RestoreAfterLayout();
            else offsets[section] = Math.Max(0, args.VerticalOffset);
        };
        scroll.PreviewMouseDown += (_, _) => Settle();
        scroll.PreviewKeyDown += (_, _) => Settle();
        scroll.PreviewMouseWheel += (_, _) => Settle();
        glide = new ScrollGlide(scroll, smooth);
    }

    internal void Show(string? name)
    {
        if (section == name && name != null) return;
        glide.Stop();
        section = name;
        Restore();
    }

    private void Restore()
    {
        settle.Stop();
        pending = section == null ? 0 : offsets.GetValueOrDefault(section);
        if (!scroll.IsLoaded) return;
        _ = scroll.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, RestoreAfterLayout);
        settle.Start();
    }

    private void RestoreAfterLayout()
    {
        if (!scroll.IsLoaded || pending is not { } target) return;
        var reach = scroll.ScrollableHeight;
        var offset = Math.Min(target, reach);
        if (scroll.VerticalOffset != offset) scroll.ScrollToVerticalOffset(offset);
        if (reach >= target) Settle();
    }

    private void Settle()
    {
        pending = null;
        settle.Stop();
    }
}

// Use the same notch motion in the vertical tab column and Settings.
// Precision input and nested controls keep their native wheel routing.
internal sealed class ScrollGlide
{
    private readonly ScrollViewer scroll;
    private readonly Func<bool> smooth;
    private TimeSpan? lastFrame;
    private WheelGlide.Spring? spring;
    private long timestamp;
    private double x, y;

    internal ScrollGlide(ScrollViewer scroll, Func<bool> smooth)
    {
        this.scroll = scroll;
        this.smooth = smooth;
        scroll.Unloaded += (_, _) => Stop();
        scroll.PreviewMouseDown += (_, _) => Stop();
        scroll.PreviewKeyDown += (_, _) => Stop();
        scroll.PreviewMouseWheel += Wheel;
    }

    private void Wheel(object sender, MouseWheelEventArgs args)
    {
        if (args.Handled || args.OriginalSource is not DependencyObject source) return;
        // With native scrolling there is no need to walk the visual tree
        // looking for nested editors on every wheel notification.
        if (!smooth())
        {
            if (spring != null) Stop();
            return;
        }
        // Nested code editors and lists keep their own wheel.
        for (var item = source; item != scroll && item is Visual; item = VisualTreeHelper.GetParent(item))
            if (item is ScrollViewer) return;
        var modifiers = Keyboard.Modifiers;
        var shift = (modifiers & ModifierKeys.Shift) != 0;
        if ((shift ? scroll.ScrollableWidth : scroll.ScrollableHeight) <= 0 ||
            WheelGlide.Travel(args.Delta, SystemParameters.WheelScrollLines, true, args.StylusDevice != null,
                (modifiers & ~ModifierKeys.Shift) != ModifierKeys.None, shift, !SystemParameters.ClientAreaAnimation) is not { } delta)
        {
            Stop();
            return;
        }
        args.Handled = true;
        if (spring != null) { spring.Add(delta); return; }
        x = scroll.HorizontalOffset;
        y = scroll.VerticalOffset;
        spring = new();
        spring.Add(delta);
        CompositionTarget.Rendering += OnFrame;
        Step();
    }

    private void OnFrame(object? sender, EventArgs args)
    {
        if (args is not RenderingEventArgs tick || lastFrame == tick.RenderingTime) return;
        lastFrame = tick.RenderingTime;
        Step();
    }

    private void Step()
    {
        if (spring == null || !scroll.IsLoaded || !smooth())
        {
            Stop();
            return;
        }
        var now = Stopwatch.GetTimestamp();
        var step = spring.Step(timestamp == 0 ? WheelGlide.FirstStep : Stopwatch.GetElapsedTime(timestamp, now).TotalSeconds);
        timestamp = now;
        // ScrollViewer applies the queued offset during layout. Two steps
        // before that pass must accumulate instead of losing the first one.
        if (step.X != 0) scroll.ScrollToHorizontalOffset(x = Math.Clamp(x + step.X, 0, scroll.ScrollableWidth));
        if (step.Y != 0) scroll.ScrollToVerticalOffset(y = Math.Clamp(y + step.Y, 0, scroll.ScrollableHeight));
        if (step.Settled) Stop();
    }

    internal void Stop()
    {
        if (spring != null) CompositionTarget.Rendering -= OnFrame;
        lastFrame = null;
        spring = null;
        timestamp = 0;
    }
}
