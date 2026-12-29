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
    private bool wheelSending;
    private bool wheelFrameDue;
    private bool wheelShift;

    private bool TryGlide(MouseWheelEventArgs args) =>
        StartWheelGlide(args.Delta, SystemParameters.WheelScrollLines, args.GetPosition(control),
            Keyboard.Modifiers, args.StylusDevice != null, app.Prefs.InstantMotion || !SystemParameters.ClientAreaAnimation);

    internal bool StartWheelGlide(int delta, int lines, Point point, ModifierKeys modifiers, bool precise, bool reduceMotion)
    {
        var shift = (modifiers & ModifierKeys.Shift) != 0;
        var modified = (modifiers & ~ModifierKeys.Shift) != ModifierKeys.None;
        if (Core is not { IsSuspended: false } || !visible ||
            WheelGlide.Travel(delta, lines, app.Prefs.WheelGlides, precise, modified, shift, reduceMotion) is not { } travel)
            return false;

        wheelLocation = new(point.X / control.ZoomFactor, point.Y / control.ZoomFactor);
        wheelShift = shift;
        (wheelMotion ??= new()).Add(travel);
        if (!wheelRendering)
        {
            wheelRendering = true;
            CompositionTarget.Rendering += SendWheelFrame;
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
        // A busy renderer may still be handling the previous wheel event.
        // Remember one missed frame so we can send the next step as soon
        // as it replies. Never build a backlog of stale input.
        if (wheelSending) wheelFrameDue = true;
        else DispatchWheelStep();
    }

    private async void DispatchWheelStep()
    {
        wheelFrameDue = false;
        if (wheelMotion is not { } motion || Core is not { IsSuspended: false } core || !visible || !app.Prefs.WheelGlides)
        {
            StopWheelGlide();
            return;
        }

        var now = Stopwatch.GetTimestamp();
        var dt = wheelTimestamp == 0 ? 1.0 / 120 : Stopwatch.GetElapsedTime(wheelTimestamp, now).TotalSeconds;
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
            wheelSending = true;
            await core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", request);
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or OperationCanceledException)
        {
            if (motion == wheelMotion) StopWheelGlide();
        }
        finally { wheelSending = false; }
        if (wheelFrameDue && wheelRendering) DispatchWheelStep();
    }
}
