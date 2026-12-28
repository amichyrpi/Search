using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Windows.Interop;
using System.Windows.Shell;
using Forms = System.Windows.Forms;

namespace Search.Windows;

internal static partial class SmokeTest
{
    [StructLayout(LayoutKind.Sequential)]
    private struct FrameRect
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll")] private static extern bool GetClientRect(nint hwnd, out FrameRect bounds);
    [DllImport("user32.dll")] private static extern int GetWindowRgn(nint hwnd, nint region);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetFrameStyle(nint hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostCaptionMessage(nint hwnd, uint message, nint hit, nint point);
    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out int value, int size);
    [DllImport("gdi32.dll")] private static extern nint CreateRectRgn(int x, int y, int right, int bottom);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint handle);

    private static async Task ExerciseWindowCorners(App app, CancellationToken token)
    {
        var p = app.Prefs;
        var before = (p.Look, p.Sidebar, p.Layout, p.HideSidebarUntilHover, p.SquareFolded, p.InstantMotion, p.Glass);
        p.Look = Look.Dark;
        p.Layout = TabLayout.Sidebar;
        p.Sidebar = SidebarState.Full;
        p.HideSidebarUntilHover = p.Glass = false;
        p.SquareFolded = p.InstantMotion = true;
        var window = app.OpenWindow(new WindowSession { Width = 860, Height = 554 }, show: false);
        window.ShowActivated = window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -8000;
        try
        {
            window.Show();
            await Idle(window, token);
            var handle = new WindowInteropHelper(window).Handle;
            var chrome = WindowChrome.GetWindowChrome(window)!;
            var restored = window.RestoreBounds;

            void CheckFrame(bool rounded, bool fullScreen = false)
            {
                var region = CreateRectRgn(0, 0, 0, 0);
                try { Check(GetWindowRgn(handle, region) == 0, "The browser leaves its window region to DWM."); }
                finally { DeleteObject(region); }

                const int caption = 0x00C00000, thickFrame = 0x00040000;
                var style = GetFrameStyle(handle, -16);
                Check((style & caption) == 0 && ((style & thickFrame) != 0) != fullScreen,
                    "The browser has a native resize frame without legacy caption buttons.");
                Check(!window.AllowsTransparency && (fullScreen
                    ? WindowChrome.GetWindowChrome(window) == null
                    : WindowChrome.GetWindowChrome(window) == chrome && chrome.GlassFrameThickness.Left != 0 &&
                        chrome.CaptionHeight == 0 && !chrome.UseAeroCaptionButtons && chrome.ResizeBorderThickness.Left == 6),
                    "The normal window keeps compositor chrome and resize grips.");
                Check(DwmGetWindowAttribute(handle, 1, out var rendered, sizeof(int)) == 0 &&
                    (rendered != 0) != fullScreen, "DWM draws the normal window frame and drops it in full screen.");
                if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
                    Check(DwmGetWindowAttribute(handle, 33, out var value, sizeof(int)) == 0 && value == (rounded ? 2 : 1),
                        "The native corner preference follows the window state.");
            }

            var glassAvailable = false;
            void CheckMaximized()
            {
                var work = Forms.Screen.FromHandle(handle).WorkingArea;
                var origin = window.PointToScreen(new Point());
                Check(GetClientRect(handle, out var client) && origin == new Point(work.Left, work.Top) &&
                    client.Right == work.Width && client.Bottom == work.Height,
                    $"The maximized client fills the monitor work area ({origin}, {client.Right}x{client.Bottom}, {work}).");
                var close = VisualChildren(window).OfType<CaptionButton>().FirstOrDefault(button =>
                    button.IsVisible && AutomationProperties.GetName(button) == "Close");
                var surface = (Grid)window.Content;
                Check(close != null && window.WindowState == WindowState.Maximized && window.GlassActive == glassAvailable &&
                    surface.Background is SolidColorBrush brush &&
                    (glassAvailable ? brush.Color.A == 0 : brush.Color.R is Design.DarkFrame or Design.DarkGround),
                    "Maximizing preserves the available glass material or its opaque fallback and the caption controls.");
                CheckFrame(rounded: false);
            }

            async Task ClickCaption(string name, bool releaseInside = true)
            {
                var button = VisualChildren(window).OfType<CaptionButton>().Single(item =>
                    item.IsVisible && AutomationProperties.GetName(item) == name);
                var center = button.PointToScreen(new Point(button.ActualWidth / 2, button.ActualHeight / 2));
                static nint Pack(Point point) => (nint)((uint)(ushort)(short)point.X | (uint)(ushort)(short)point.Y << 16);
                var release = releaseInside ? center : button.PointToScreen(new Point(button.ActualWidth + 4, button.ActualHeight + 4));
                foreach (var target in ((CaptionButtons)button.Parent).Children.OfType<CaptionButton>())
                {
                    var screen = target.PointToScreen(new Point(target.ActualWidth / 2, target.ActualHeight / 2));
                    var hit = SendMessage(handle, 0x0084, 0, Pack(screen));
                    Check(hit == target.NativeHit, $"Windows hit testing recognizes {target.Action} at its custom position.");
                    var surface = (Border)target.Template.FindName("Surface", target);
                    var resting = surface.Background;
                    SendMessage(handle, 0x00A0, hit, Pack(screen));
                    Check(surface.Background != resting, "Non-client pointer entry highlights the button.");
                    SendMessage(handle, 0x02A2, 0, 0);
                    Check(surface.Background == resting, "Leaving the caption clears the hover state.");
                }
                Check(PostCaptionMessage(handle, 0x00A1, button.NativeHit, Pack(center)) &&
                    PostCaptionMessage(handle, 0x00A2, button.NativeHit, Pack(release)),
                    $"Windows accepted the {name} press and release messages.");
                await Idle(window, token);
            }

            Point[] CaptionPlacements(bool vertical)
            {
                var group = VisualChildren(window).OfType<CaptionButtons>().Single(item => item.IsVisible);
                Check(group.Orientation == (vertical ? Orientation.Vertical : Orientation.Horizontal),
                    $"Caption controls use the expected {(vertical ? "rail" : "top-bar")} layout.");
                return group.Children.OfType<CaptionButton>()
                    .Select(button => button.TranslatePoint(new Point(button.ActualWidth / 2, button.ActualHeight / 2), window))
                    .ToArray();
            }

            void CheckCaptionHits(string layout, bool vertical)
            {
                var buttons = VisualChildren(window).OfType<CaptionButton>().Where(button => button.IsVisible).ToArray();
                Check(buttons.Length == 3 && buttons[1].Action ==
                    (window.WindowState == WindowState.Maximized ? CaptionAction.Restore : CaptionAction.Maximize),
                    $"{layout} exposes the correct maximize or restore control.");
                foreach (var target in buttons)
                {
                    var center = target.PointToScreen(new Point(target.ActualWidth / 2, target.ActualHeight / 2));
                    var point = (nint)((uint)(ushort)(short)center.X | (uint)(ushort)(short)center.Y << 16);
                    Check(SendMessage(handle, 0x0084, 0, point) == target.NativeHit,
                        $"Native hit testing returns {target.Action} at its {layout} position while " +
                        $"{(window.WindowState == WindowState.Maximized ? "maximized" : "normal")}.");
                }
                _ = CaptionPlacements(vertical);
            }

            async Task ExerciseCaptionLayout(string layout, TabLayout tabLayout, SidebarState sidebar, bool vertical)
            {
                p.Layout = tabLayout;
                p.Sidebar = sidebar;
                window.RefreshPreferences();
                await Idle(window, token);
                window.WindowState = WindowState.Normal;
                await Idle(window, token);
                CheckCaptionHits(layout, vertical);
                var beforeMaximize = CaptionPlacements(vertical);

                window.WindowState = WindowState.Maximized;
                await Idle(window, token);
                CheckCaptionHits(layout, vertical);
                window.WindowState = WindowState.Normal;
                await Idle(window, token);
                CheckCaptionHits(layout, vertical);
                var afterRestore = CaptionPlacements(vertical);
                Check(beforeMaximize.Length == afterRestore.Length && beforeMaximize.Zip(afterRestore)
                    .All(pair => (pair.First - pair.Second).Length < .6),
                    $"Restoring retains the custom {layout} caption placement.");
            }

            CheckFrame(rounded: true);
            p.Sidebar = SidebarState.Hidden;
            window.RefreshPreferences();
            await Idle(window, token);
            Check(window.HasSquareCorners, "A folded sidebar can request square corners.");
            CheckFrame(rounded: false);
            p.Sidebar = SidebarState.Full;
            p.Glass = true;
            window.RefreshPreferences();
            await Idle(window, token);
            Check(!window.HasSquareCorners, "Unfolding the column restores the original corner preference.");
            CheckFrame(rounded: true);

            await ExerciseCaptionLayout("full sidebar", TabLayout.Sidebar, SidebarState.Full, vertical: false);
            await ExerciseCaptionLayout("icon rail", TabLayout.Sidebar, SidebarState.Icons, vertical: true);
            await ExerciseCaptionLayout("across-top", TabLayout.AcrossTop, SidebarState.Full, vertical: false);
            p.Layout = TabLayout.Sidebar;
            p.Sidebar = SidebarState.Full;
            window.RefreshPreferences();
            await Idle(window, token);

            glassAvailable = window.GlassActive;
            await ClickCaption("Maximize", releaseInside: false);
            Check(window.WindowState == WindowState.Normal, "Releasing outside the maximize button cancels the click.");
            await ClickCaption("Maximize");
            await Idle(window, token);
            CheckMaximized();
            window.ExecuteCommand("fullscreen");
            await Idle(window, token);
            var saved = window.Capture();
            Check(window.WindowFillsScreen && saved.Maximized &&
                saved.Width == restored.Width && saved.Height == restored.Height, "Full screen preserves the maximized window's restored size.");
            CheckFrame(rounded: false, fullScreen: true);
            window.ExecuteCommand("fullscreen");
            await Idle(window, token);
            CheckMaximized();
            await ClickCaption("Restore");
            await Idle(window, token);
            Check(window.RestoreBounds == restored, "Restoring from maximize returns the normal window bounds.");
            CheckFrame(rounded: true);

            p.Sidebar = SidebarState.Icons;
            window.RefreshPreferences();
            await Idle(window, token);
            Check(VisualChildren(window).OfType<CaptionButtons>().Single(item => item.IsVisible).Orientation == Orientation.Vertical,
                "The native hits follow the compact column.");
            await ClickCaption("Close", releaseInside: false);
            Check(window.IsVisible, "Sliding off Close cancels it.");
            await ClickCaption("Minimize");
            await Idle(window, token);
            Check(window.WindowState == WindowState.Minimized, "The compact Minimize command reaches Windows.");
            window.WindowState = WindowState.Normal;
            await Idle(window, token);
            await ClickCaption("Close");
            await Idle(window, token);
            Check(!window.IsVisible, "The compact Close command follows the configured close policy.");
        }
        finally
        {
            if (!window.IsClosed) window.CloseRequested();
            (p.Look, p.Sidebar, p.Layout, p.HideSidebarUntilHover, p.SquareFolded, p.InstantMotion, p.Glass) = before;
            app.PreferencesChanged();
        }
    }
}
