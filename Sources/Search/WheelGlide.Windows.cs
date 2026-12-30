using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Search.Windows;

internal sealed partial class TabPage
{
    private bool wheelRendering;
    private WheelGlide.Spring? wheelMotion;
    private Point wheelLocation;
    private long wheelTimestamp;
    private TimeSpan? lastWheelFrame;
    private int wheelInFlight;
    private bool wheelFrameDue;
    private bool wheelShift;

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
        wheelLocation = new(point.X / zoom, point.Y / zoom);
        wheelShift = shift;
        (wheelMotion ??= new()).Add(travel);
        if (!wheelRendering)
        {
            wheelRendering = true;
            CompositionTarget.Rendering += SendWheelFrame;
            RequestWheelStep();
        }
        return true;
    }

    private void StopWheelGlide()
    {
        if (wheelRendering)
        {
            CompositionTarget.Rendering -= SendWheelFrame;
            wheelRendering = false;
        }
        wheelMotion = null;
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
        if (wheelMotion is not { } motion || Core is not { } core || !visible || !app.Prefs.WheelGlides)
        {
            StopWheelGlide();
            return;
        }

        var now = Stopwatch.GetTimestamp();
        // Start with a visible step even on a single-line wheel setting.
        // Subtract it from the same spring so total travel stays exact.
        var dt = wheelTimestamp == 0 ? WheelGlide.FirstStep : Stopwatch.GetElapsedTime(wheelTimestamp, now).TotalSeconds;
        wheelTimestamp = now;
        var frame = motion.Step(dt);
        if (frame.Settled) StopWheelGlide();
        if (frame.X == 0 && frame.Y == 0) return;

        // Dispatch at the original pointer position within this WebView2 only. The page sees
        // real pixel wheel events and can cancel them or direct them to a nested scroller.
        var request = JsonSerializer.Serialize(new
        {
            type = "mouseWheel", x = wheelLocation.X, y = wheelLocation.Y,
            deltaX = frame.X, deltaY = frame.Y, modifiers = wheelShift ? 8 : 0
        });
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
