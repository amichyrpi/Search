using System.Windows.Interop;
using Microsoft.Win32.SafeHandles;

namespace Search.Windows;

internal sealed partial class TabPage
{
    internal async Task CheckVideoCursor(CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(6));
        while (!videoPacing) await Task.Delay(20, limit.Token);
        var focus = Keyboard.FocusedElement;

        Cursor Query()
        {
            var query = new QueryCursorEventArgs(Mouse.PrimaryDevice, Environment.TickCount)
                { RoutedEvent = Mouse.QueryCursorEvent, Cursor = Cursors.Arrow };
            control.RaiseEvent(query);
            return query.Cursor;
        }

        // Exercise the real control on the playing page without moving the
        // desktop pointer. Recreate WebView2's wrapper around a null HCURSOR.
        var saved = control.Cursor;
        var wasLocked = pointerLocked;
        using var hidden = CursorInteropHelper.Create(new SafeFileHandle(IntPtr.Zero, ownsHandle: false));
        using var link = CursorInteropHelper.Create(new SafeFileHandle(System.Windows.Forms.Cursors.Hand.Handle, ownsHandle: false));
        try
        {
            ResetVideoPointer();
            control.Cursor = hidden;
            if (Query() != hidden) throw new InvalidOperationException("An idle video can hide its cursor.");
            VideoPointerMoved(new Point(34, 30));
            if (Query() != Cursors.Arrow) throw new InvalidOperationException("Motion must restore a hidden video pointer.");
            pointerLocked = true;
            if (Query() != hidden) throw new InvalidOperationException("Pointer lock must keep the cursor hidden.");
            pointerLocked = false;
            control.Cursor = link;
            if (Query() != link) throw new InvalidOperationException("A video link keeps its hand cursor.");
            control.Cursor = hidden;
            VideoPointerMoved(new Point(52, 30));
            if (Query() != Cursors.Arrow) throw new InvalidOperationException("Motion restores the pointer again.");
            await Task.Delay(CursorIdleMs + 100, limit.Token);
            control.Cursor = hidden;
            VideoPointerMoved(new Point(52, 30));
            if (Query() != hidden)
                throw new InvalidOperationException("Idle hiding did not resume after the last pointer motion.");
            if (Keyboard.FocusedElement != focus)
                throw new InvalidOperationException("Keyboard focus changed during the video cursor check.");
            VideoPointerMoved(new Point(53, 30));
            if (Query() != Cursors.Arrow) throw new InvalidOperationException("Movement after idle reveals the pointer.");
            ResetVideoPointer();
            if (Query() != hidden) throw new InvalidOperationException("Leaving the view clears cursor recovery.");
        }
        finally
        {
            pointerLocked = wasLocked;
            control.Cursor = saved;
            ResetVideoPointer();
        }
    }
}
