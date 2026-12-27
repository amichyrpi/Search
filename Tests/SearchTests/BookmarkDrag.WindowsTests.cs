using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;
using System.Windows.Interop;
using ScreenPoint = System.Drawing.Point;
using Forms = System.Windows.Forms;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseNativeBookmarkDrag(App app, string desktop, CancellationToken token)
    {
        Check(desktop.StartsWith("SearchBookmarkSmoke-", StringComparison.Ordinal) &&
            BookmarkDesktopName(GetThreadDesktop(GetCurrentThreadId())) == desktop &&
            new DirectoryInfo(app.DataPath) is { Name: "profile", Parent.Name: var parent } && parent == desktop,
            "Run native bookmark drag with RunWindowsBookmarkSmoke.ps1 -NativeDrag on a disposable desktop and profile.");

        app.Prefs.Welcomed = true;
        var library = app.Library("Default");
        Check(library.BookmarkTree().Count == 0, "The disposable bookmark profile starts empty.");
        library.AddBookmark("First", "https://first.example/");
        var folder = library.AddBookmarkFolder("Reference")!;
        library.AddBookmark("Existing child", "https://child.example/", folder);
        library.AddBookmark("Last", "https://last.example/");
        var window = app.OpenWindow(new WindowSession { Maximized = true });
        try
        {
            window.ShowLibrary(LibraryPage.Bookmarks);
            await Idle(window, token);
            File.WriteAllText(Path.Combine(app.DataPath, "native-drag-ready"), "Ready");

            var handle = new WindowInteropHelper(window).Handle;
            await Until(() =>
            {
                if (!InputDesktopIs(desktop)) return false;
                if (!window.IsActive || HoverForeground() != handle) window.Activate();
                return window.IsActive && HoverForeground() == handle;
            }, "Activate the bookmark window on its input desktop.");

            var original = library.ExportBookmarks();
            var tab = window.Active;
            await Drag("Last", "First", .2, cancel: true);
            Check(library.ExportBookmarks() == original && window.Active == tab,
                "Escape and the ensuing button release leave the bookmark tree and active tab intact.");

            await Drag("Last", "First", .2);
            Check(library.BookmarkTree().Select(node => node.Label).SequenceEqual(["Last", "First", "Reference"]),
                "A native drop above a bookmark reorders the root rows.");

            await Drag("Last", "Reference", .5);
            var root = library.BookmarkTree();
            Check(root.Select(node => node.Label).SequenceEqual(["First", "Reference"]) &&
                root[1].Children.Select(node => node.Label).SequenceEqual(["Existing child", "Last"]) &&
                AutomationProperties.GetItemStatus(Row("Reference")) == "Open" && Row("Last").IsVisible,
                "A native drop in a folder's center appends the bookmark and opens the folder.");

            async Task Drag(string from, string to, double ratio, bool cancel = false)
            {
                var source = Row(from);
                var target = Row(to);
                var outline = ((Grid)target.Content).Children.OfType<Border>().Single();
                await Move(DragPoint(source, .4, .5));
                await Until(() => source.IsMouseOver, $"WPF observes the native pointer over '{from}' before the press.");
                Check(!LeftDown(), "The mouse button is free before starting the drag.");
                MouseButton(0x0002); // MOUSEEVENTF_LEFTDOWN
                try
                {
                    await Until(() => source.IsMouseCaptured, $"The native press captures '{from}'.");
                    await Move(DragPoint(source, .65, .5));
                    await Until(() => !source.IsMouseCaptured, $"Moving past the drag threshold releases '{from}' to OLE.");
                    await Move(DragPoint(target, .4, ratio));
                    await Task.Delay(60, token);
                    await Move(DragPoint(target, .5, ratio));
                    await Until(() => outline.BorderThickness != new Thickness(0), $"OLE shows a drop marker on '{to}'.");
                    if (cancel)
                    {
                        VerifyInput(Forms.Cursor.Position);
                        HoverKeyEvent(0x1B, 0, 0, 0); // VK_ESCAPE
                        HoverKeyEvent(0x1B, 0, 0x0002, 0); // KEYEVENTF_KEYUP
                        await Until(() => outline.BorderThickness == new Thickness(0), "Escape clears the active drop marker.");
                        Check(LeftDown(), "Escape cancels while the mouse button is still held.");
                    }
                }
                finally { MouseButton(0x0004); } // MOUSEEVENTF_LEFTUP
                await Idle(window, token);
                Check(!LeftDown() && outline.BorderThickness == new Thickness(0), "The native gesture leaves no held button or drop marker.");
            }

            Button Row(string name) => VisualChildren(window).OfType<Button>().Single(button =>
                button.IsVisible && AutomationProperties.GetName(button) == name);

            void VerifyInput(ScreenPoint point) => Check(InputDesktopIs(desktop) && HoverForeground() == handle &&
                HoverWindowAt(point) == handle, "Native input requires the focused bookmark window on the disposable desktop.");

            async Task Move(ScreenPoint point)
            {
                VerifyInput(point);
                var screen = Forms.SystemInformation.VirtualScreen;
                // SendInput addresses pixel centers in normalized virtual-desktop coordinates.
                var x = (int)(((long)(point.X - screen.Left) * 65536 + 32768) / screen.Width);
                var y = (int)(((long)(point.Y - screen.Top) * 65536 + 32768) / screen.Height);
                const uint moveAbsolute = 0x0001 | 0x2000 | 0x4000 | 0x8000; // MOVE, NOCOALESCE, VIRTUALDESK, ABSOLUTE
                SendBookmarkMouse(moveAbsolute, x, y);
                await Until(() => Forms.Cursor.Position == point, "The native pointer reaches the requested bookmark row.");
            }

            void MouseButton(uint flags)
            {
                VerifyInput(Forms.Cursor.Position);
                SendBookmarkMouse(flags);
            }
        }
        finally { window.CloseRequested(); }

        async Task Until(Func<bool> ready, string message)
        {
            var until = DateTime.UtcNow.AddSeconds(5);
            while (!ready())
            {
                Check(DateTime.UtcNow < until, message);
                await Task.Delay(25, token);
            }
        }
    }

    private static bool LeftDown() => GetAsyncKeyState(1) < 0; // VK_LBUTTON

    private static void SendBookmarkMouse(uint flags, int x = 0, int y = 0)
    {
        var input = new BookmarkInput { Type = 0, Mouse = new BookmarkMouseInput { X = x, Y = y, Flags = flags } }; // INPUT_MOUSE
        if (SendInput(1, ref input, Marshal.SizeOf<BookmarkInput>()) != 1)
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Could not queue native bookmark mouse input.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BookmarkInput
    {
        public uint Type;
        public BookmarkMouseInput Mouse;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BookmarkMouseInput
    {
        public int X, Y;
        public uint Data, Flags, Time;
        public nuint ExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, ref BookmarkInput input, int size);

    private static bool InputDesktopIs(string expected)
    {
        var desktop = OpenInputDesktop(0, false, 1); // DESKTOP_READOBJECTS
        if (desktop == 0) return false;
        try { return BookmarkDesktopName(desktop) == expected; }
        finally { CloseDesktop(desktop); }
    }

    private static string? BookmarkDesktopName(nint desktop)
    {
        var name = new StringBuilder(256);
        return desktop != 0 && GetUserObjectInformationW(desktop, 2, name, (uint)name.Capacity * 2, out _)
            ? name.ToString() : null; // UOI_NAME
    }

    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern nint GetThreadDesktop(uint thread);
    [DllImport("user32.dll")] private static extern nint OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] private static extern bool CloseDesktop(nint desktop);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool GetUserObjectInformationW(nint handle, int index, StringBuilder value, uint bytes, out uint needed);
}
