using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Globalization;
using System.Windows.Threading;

namespace Search.Windows;

internal sealed partial class TabPage
{
    private bool wheelRendering;
    private WheelGlide.Spring? wheelMotion;
    private string? wheelOrigin;
    private (Point Point, double Zoom, bool Shift) wheelLocation;
    private long wheelTimestamp;
    private long wheelInputTimestamp;
    private TimeSpan? lastWheelFrame;
    private int wheelInFlight;
    private bool wheelFrameDue;
    private DispatcherTimer? wheelRecovery;

    private bool TryGlide(MouseWheelEventArgs args) =>
        StartWheelGlide(args.Delta, SystemParameters.WheelScrollLines, args.GetPosition(control),
            Keyboard.Modifiers, args.StylusDevice != null, app.Prefs.InstantMotion || !SystemParameters.ClientAreaAnimation);

    internal bool StartWheelGlide(int delta, int lines, Point point, ModifierKeys modifiers, bool precise, bool reduceMotion)
    {
        var shift = (modifiers & ModifierKeys.Shift) != 0;
        var modified = (modifiers & ~ModifierKeys.Shift) != ModifierKeys.None;
        if (!visible || WheelGlide.Travel(delta, lines, app.Prefs.WheelGlides, precise, modified, shift, reduceMotion) is not { } travel ||
            Core is not { IsSuspended: false })
            return false;

        var zoom = control.ZoomFactor;
        // The pointer and modifiers change with hardware input, not with
        // each animation frame. Keep the protocol's coordinates in CSS pixels.
        if (wheelOrigin == null || wheelLocation != (point, zoom, shift))
        {
            wheelLocation = (point, zoom, shift);
            wheelOrigin = string.Create(CultureInfo.InvariantCulture,
                $"{{\"type\":\"mouseWheel\",\"x\":{point.X / zoom},\"y\":{point.Y / zoom},\"modifiers\":{(shift ? 8 : 0)}");
        }
        wheelInputTimestamp = Stopwatch.GetTimestamp();
        (wheelMotion ??= new()).Add(travel);
        if (!wheelRendering)
        {
            wheelRendering = true;
            // Send the initial delta before waking WPF's render loop.
            // A synchronous failure or settled step needs no subscriptions.
            RequestWheelStep();
            if (wheelRendering)
            {
                CompositionTarget.Rendering += SendWheelFrame;
                wheelRecovery ??= new DispatcherTimer(TimeSpan.FromMilliseconds(32),
                    DispatcherPriority.Input, RecoverWheelFrame, control.Dispatcher);
                wheelRecovery.Start();
            }
        }
        else if (Stopwatch.GetElapsedTime(wheelTimestamp).TotalMilliseconds >= 7)
            RequestWheelStep();
        return true;
    }

    private void StopWheelGlide()
    {
        if (wheelRendering)
        {
            CompositionTarget.Rendering -= SendWheelFrame;
            wheelRecovery?.Stop();
            wheelRendering = false;
        }
        wheelMotion = null;
        wheelOrigin = null;
        wheelTimestamp = 0;
        lastWheelFrame = null;
        wheelFrameDue = false;
    }

    private void SendWheelFrame(object? sender, EventArgs args)
    {
        if (args is not RenderingEventArgs tick || lastWheelFrame == tick.RenderingTime) return;
        lastWheelFrame = tick.RenderingTime;
        RequestWheelStep();
    }

    // WPF can stop sending render ticks while the page is busy. A fast
    // acknowledgement then has no next frame to hand the spring back to.
    // Only bridge missing ticks, through the same bounded dispatch queue.
    private void RecoverWheelFrame(object? sender, EventArgs args)
    {
        if (wheelRendering && Stopwatch.GetElapsedTime(wheelTimestamp).TotalMilliseconds >= 28)
            RequestWheelStep();
    }

    private void RequestWheelStep()
    {
        // The compositor tick and a WebView acknowledgement can arrive together.
        // Keep at most one event behind the one being handled, even on a busy page.
        if (wheelTimestamp != 0 && Stopwatch.GetElapsedTime(wheelTimestamp).TotalMilliseconds < 3) return;
        if (wheelInFlight >= 2) wheelFrameDue = true;
        else DispatchWheelStep();
    }

    private async void DispatchWheelStep()
    {
        wheelFrameDue = false;
        if (wheelMotion is not { } motion || wheelOrigin is not { } origin ||
            Core is not { } core || !visible || !app.Prefs.WheelGlides)
        {
            StopWheelGlide();
            return;
        }

        var now = Stopwatch.GetTimestamp();
        // Start with a visible step even on a single-line wheel setting.
        // Subtract it from the same spring so total travel stays exact.
        var inputAge = Stopwatch.GetElapsedTime(wheelInputTimestamp, now).TotalSeconds;
        var dt = wheelTimestamp == 0 ? Math.Max(WheelGlide.FirstStep, inputAge) :
            Stopwatch.GetElapsedTime(wheelTimestamp, now).TotalSeconds;
        wheelTimestamp = now;
        var frame = motion.Step(dt, inputAge);
        if (frame.Settled) StopWheelGlide();
        if (frame.X == 0 && frame.Y == 0) return;

        // Dispatch at the original pointer position within this WebView2 only. The page sees
        // real pixel wheel events and can cancel them or direct them to a nested scroller.
        var request = string.Create(CultureInfo.InvariantCulture,
            $"{origin},\"deltaX\":{frame.X},\"deltaY\":{frame.Y}}}");
        try
        {
            wheelInFlight++;
            await core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", request);
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or OperationCanceledException)
        {
            if (motion == wheelMotion) StopWheelGlide();
        }
        finally { wheelInFlight--; }
        // A late acknowledgement can miss the WPF frame. Recompute the spring
        // from elapsed time, never replay a backlog of old deltas.
        if (wheelRendering && (wheelFrameDue ||
            motion == wheelMotion && Stopwatch.GetElapsedTime(wheelTimestamp).TotalMilliseconds >= 7))
            RequestWheelStep();
    }
}
