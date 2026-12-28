using System.Runtime.InteropServices;

namespace Search.Windows;

internal static partial class SmokeTest
{
    [DllImport("user32.dll")]
    private static extern int GetKeyboardLayoutList(int count, [Out] nint[] layouts);

    [DllImport("user32.dll", EntryPoint = "MapVirtualKeyExW")]
    private static extern uint ShortcutVirtualKey(uint code, uint kind, nint layout);

    private static void CheckShortcutLayouts(BrowserWindow window)
    {
        // Inspect virtual keys already supplied by Windows. Never activate a
        // layout or generate keystrokes on the user's desktop.
        var layouts = new nint[128];
        var count = GetKeyboardLayoutList(layouts.Length, layouts);
        Check(count > 0, "Windows reports at least one active layout.");
        foreach (var layout in layouts.Take(count))
        {
            Key At(uint scan) => KeyInterop.KeyFromVirtualKey((int)ShortcutVirtualKey(scan, 3, layout));
            Check(At(0x02) == Key.D1 && At(0x0a) == Key.D9,
                "The number row uses virtual digits independently of the unshifted characters.");
            // Ask the layout where T and W live instead of assuming QWERTY.
            foreach (var (key, command) in new[] { (Key.T, "newTab"), (Key.W, "closeTab"), (Key.L, "address") })
            {
                var scan = ShortcutVirtualKey((uint)KeyInterop.VirtualKeyFromKey(key), 0, layout);
                if (scan == 0) continue;
                Check(window.ShortcutOwner(At(scan), ModifierKeys.Control, "")?.Id == command,
                    "The shortcut follows the letter mapped by the installed keyboard layout.");
            }
        }
    }
}
