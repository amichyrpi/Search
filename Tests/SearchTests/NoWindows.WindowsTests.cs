using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace Search.Windows;

internal static partial class SmokeTest
{
    [DllImport("dwmapi.dll", EntryPoint = "DwmSetWindowAttribute")]
    private static extern int SetFixtureCloak(nint hwnd, int attribute, ref int enabled, int size);

    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
    private static extern int GetFixtureCloak(nint hwnd, int attribute, out int state, int size);

    [DllImport("user32.dll", EntryPoint = "GetWindowRect")]
    private static extern bool FixtureBounds(nint hwnd, out FixtureRect bounds);

    [StructLayout(LayoutKind.Sequential)]
    private struct FixtureRect { public int Left, Top, Right, Bottom; }

    private static void ShowCloakedFixture(Window window)
    {
        // Restrict cloaking to these disposable HWNDs. Even before their first
        // render keep their frames outside the desktop and prevent activation.
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.ShowInTaskbar = window.ShowActivated = false;
        window.Top = window.Left = -30000;
        var hwnd = new WindowInteropHelper(window).EnsureHandle();
        int enabled = 1;
        Check(SetFixtureCloak(hwnd, 13 /* DWMWA_CLOAK */, ref enabled, sizeof(int)) == 0,
            "The fixture must be cloaked before it is shown.");
        window.Show();
        window.Opacity = .5;
        window.Opacity = 1;
    }

    private static void CheckCloakedFixture(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        Check(window.IsVisible && !window.IsActive && !window.ShowInTaskbar && window.Opacity == 1 &&
            FixtureBounds(hwnd, out var bounds) && bounds.Right > bounds.Left && bounds.Bottom > bounds.Top &&
            GetFixtureCloak(hwnd, 14 /* DWMWA_CLOAKED */, out var state, sizeof(int)) == 0 && (state & 1) != 0,
            "The desktop compositor must keep a live, full-opacity fixture window cloaked.");
    }
}
