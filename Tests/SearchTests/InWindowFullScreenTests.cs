using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;
using System.Windows.Interop;
using System.Windows.Shell;

namespace Search.Windows;

internal static partial class SmokeTest
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(nint handle, StringBuilder buffer, int capacity);

    private static string NativeWindowTitle(System.Windows.Window window)
    {
        var buffer = new StringBuilder(512);
        GetWindowText(new WindowInteropHelper(window).Handle, buffer, buffer.Capacity);
        return buffer.ToString();
    }

    private static async Task ExerciseFullScreen(App app, string origin, CancellationToken token)
    {
        Check(app.IsTest, "Full-screen tests use an isolated offscreen window.");
        var prefs = app.Prefs;
        var savedSettingsPage = prefs.SettingsPage;
        var before = (prefs.FullScreenInWindow, prefs.KeepsWindow, prefs.EscapeTwice, prefs.LightsInFullScreen,
            prefs.CardsInFullScreen, prefs.PageCard, prefs.Sidebar, prefs.Layout, prefs.HideSidebarUntilHover, prefs.Narrowed);
        prefs.FullScreenInWindow = prefs.KeepsWindow = prefs.EscapeTwice = false;
        prefs.LightsInFullScreen = prefs.CardsInFullScreen = prefs.HideSidebarUntilHover = prefs.Narrowed = false;
        prefs.PageCard = true;
        prefs.Sidebar = SidebarState.Full;
        prefs.Layout = TabLayout.Sidebar;
        var window = app.OpenWindow(new WindowSession { Width = 917, Height = 623 }, show: false);
        window.ShowActivated = false;
        window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -30000;
        window.Show();
        try
        {
            async Task EnableFromSettings(string key)
            {
                window.ShowSettingsCategory("General");
                await Idle(window, token);
                var settings = VisualChildren(window).OfType<WpfSettings>().Single();
                var search = VisualChildren(settings).OfType<TextBox>().Single(box =>
                    AutomationProperties.GetName(box) == "Find a setting");
                search.Text = key;
                await WaitForSettingsSearch(window, settings, key, token);
                var toggle = VisualChildren(settings).OfType<CheckBox>().Single(box =>
                    AutomationProperties.GetAutomationId(box) == key);
                Check(toggle.IsEnabled && toggle.IsChecked == false && AutomationProperties.GetHelpText(toggle).Length > 0,
                    $"Settings search exposes {key} with its activation requirements.");
                toggle.IsChecked = true;
                toggle.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                await Idle(window, token);
                window.CloseSettings();
                await Idle(window, token);
            }
            // A WebView hidden behind Settings in an offscreen test window can lose
            // eligibility for HTML fullscreen. Choose the options before loading the page.
            await EnableFromSettings("fullscreen.inWindow");
            await EnableFromSettings("layout.cardsFullScreen");
            Check(prefs.FullScreenInWindow && prefs.CardsInFullScreen, "Both choices apply from the search results.");
            var keepCard = prefs.CardsInFullScreen;
            prefs.CardsInFullScreen = false;
            var tab = window.OpenTab(origin + "/fullscreen-test");
            var page = window.GetPage(tab);
            await WaitFor(page, "/fullscreen-test", token);
            await Idle(window, token);
            var controller = page.Core!;
            var bounds = window.RestoreBounds;
            var grade = window.ResizeMode;
            var style = window.WindowStyle;
            var chrome = WindowChrome.GetWindowChrome(window);
            void Restored()
            {
                var rect = window.RestoreBounds;
                Check(!window.WindowFillsScreen && window.IsVisible && rect.Width == bounds.Width &&
                    rect.Height == bounds.Height && Math.Abs(rect.X - bounds.X) < 1 && Math.Abs(rect.Y - bounds.Y) < 1 &&
                    window.WindowStyle == style && window.ResizeMode == grade && WindowChrome.GetWindowChrome(window) == chrome,
                    "The browser restores its original position, dimensions, chrome and resizing policy.");
            }
            async Task Expect(Func<bool> test, string message)
            {
                for (var n = 0; n < 100 && !test(); n++) await Task.Delay(25, token);
                if (!test())
                    throw new InvalidOperationException(message + " " + await page.Execute(
                        "[document.fullscreenEnabled,!!document.fullscreenElement,window.enterError,document.visibilityState,window.entries,window.clickState,document.hasFocus(),navigator.userActivation.hasBeenActive]"));
            }
            var entry = 0;
            async Task Enter()
            {
                // Chromium can deny a click delivered during the preceding
                // HWND resize. Wait for layout and the compositor to settle
                // before sending the next gesture to this local fixture.
                await Idle(window, token);
                entry++;
                await Task.Delay(200, token);
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    await page.Execute("window.enterError = null");
                    foreach (var action in new[] { "mousePressed", "mouseReleased" })
                        await controller.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent",
                            $$"""{"type":"{{action}}","x":32,"y":32,"button":"left","clickCount":1}""").WaitAsync(token);
                    await Task.Delay(100, token);
                    if (controller.ContainsFullScreenElement || await page.Execute("window.enterError") != "\"TypeError: not granted\"")
                        break;
                    await Task.Delay(300, token);
                }
                await Expect(() => controller.ContainsFullScreenElement && window.PageFillsScreen(page),
                    $"A user click in the fixture enters HTML full screen (request {entry}).");
                await Idle(window, token);
                Check(page.Core == controller && await page.Execute("document.fullscreenElement?.id") == "\"stage\"",
                    "Fullscreen keeps the original WebView2 controller and the document's chosen element.");
            }
            async Task Exited()
            {
                await Expect(() => !window.PageFillsScreen(page) && !controller.ContainsFullScreenElement,
                    "Search and the document both leave full screen.");
                await Idle(window, token);
                Check(!window.ShowingFullScreenReminder && window.FullScreenVideo == null && page.Core == controller,
                    "The exit removes the reminder and returns the same controller.");
            }
            void CheckFullScreenCard()
            {
                var card = VisualChildren(window).OfType<CardEdge>().Single(item =>
                    AutomationProperties.GetAutomationId(item) == "PageCard");
                Check(window.WindowHasPageCard && card.HasCard && card.Child?.Clip != null &&
                    card.Margin.Top == Design.CardGap && card.CornerRadius.TopLeft == Design.CardRadius,
                    "The rendered F11 page retains its clip and inset when the column changes.");
            }
            bool Escape() => window.RunShortcut(Key.Escape, ModifierKeys.None);
            Button? Control(string name) => VisualChildren(window).OfType<Button>().FirstOrDefault(button =>
                button.IsVisible && AutomationProperties.GetName(button) == name);
            void VideoEscape(Window video)
            {
                // Raise only the detached window's own routed events. Never
                // inject keys into the desktop or make a test window active.
                var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(video)!,
                    Environment.TickCount, Key.Escape) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
                video.RaiseEvent(args);
                Check(args.Handled, "The video consumes Escape.");
            }

            window.ExecuteCommand("fullscreen");
            await Idle(window, token);
            var saved = window.Capture();
            Check(window.WindowFillsScreen && window.WindowStyle == WindowStyle.None &&
                window.ResizeMode == ResizeMode.NoResize && !window.WindowHasPageCard &&
                saved.Width == bounds.Width && saved.Height == bounds.Height && !saved.Maximized,
                "F11 removes the card and frame without replacing the saved session dimensions.");
            Check(!Escape() && window.WindowFillsScreen, "With the setting off, a plain Escape remains the page's.");
            prefs.EscapeTwice = true;
            window.ExecuteCommand("find");
            Check(Escape() && !window.ShowingFullScreenReminder && window.WindowFillsScreen,
                "Find uses the first Escape even in a full-screen window.");
            Check(Escape() && window.ShowingFullScreenReminder && window.WindowFillsScreen,
                "The first unclaimed Escape raises the reminder.");
            Check(Escape() && !window.ShowingFullScreenReminder, "The second press dismisses the reminder.");
            Restored();

            prefs.LightsInFullScreen = true;
            prefs.CardsInFullScreen = keepCard;
            Check(window.RunShortcut(Key.F11, ModifierKeys.None), "F11 enters browser full screen.");
            await Idle(window, token);
            Check(window.WindowHasPageCard && Control("Exit full screen")?.Parent is StackPanel { Orientation: Orientation.Horizontal },
                "The optional full-screen card and caption buttons are visible.");
            Check(Control("Minimize") is { IsEnabled: false } && Control("Exit full screen") is CaptionButton { Action: CaptionAction.Restore },
                "Full screen dims yellow and gives green the inward corners.");
            prefs.Sidebar = SidebarState.Icons;
            window.RefreshPreferences();
            await Idle(window, token);
            Check(Control("Exit full screen")?.Parent is StackPanel { Orientation: Orientation.Vertical },
                "The full-screen controls stack vertically in the narrow sidebar.");
            CheckFullScreenCard();
            prefs.Sidebar = SidebarState.Full;
            prefs.HideSidebarUntilHover = true;
            window.RefreshPreferences();
            await Idle(window, token);
            CheckFullScreenCard();
            prefs.HideSidebarUntilHover = false;
            window.RefreshPreferences();
            await Idle(window, token);
            Control("Exit full screen")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Restored();

            await page.Execute("""
                document.body.style.margin = '0';
                document.body.innerHTML = '<button id="stage" style="position:fixed;inset:0;width:100%;height:100%">Play</button>';
                window.entries = 0;
                document.getElementById('stage').onclick = () => {
                  window.entries++; window.clickState = [navigator.userActivation.isActive,document.hasFocus(),document.visibilityState];
                  document.getElementById('stage').requestFullscreen().catch(e => {window.enterError = String(e)});
                };
                """);
            await Enter();
            Check(window.WindowFillsScreen && window.FullScreenVideo == null && window.IsVisible,
                "In-window full screen covers the original browser.");
            Check(Escape() && window.ShowingFullScreenReminder && controller.ContainsFullScreenElement,
                "The first Escape leaves HTML full screen intact.");
            await page.Execute("document.exitFullscreen(); void 0");
            await Exited();
            Restored();

            window.ExecuteCommand("fullscreen");
            await Enter();
            prefs.FullScreenInWindow = false;
            window.RefreshPreferences();
            await Idle(window, token);
            Check(window.FullScreenVideo == null && window.PageFillsScreen(page) && controller.ContainsFullScreenElement,
                "Changing the video host preference leaves the current player intact until the next request.");
            Check(Escape() && window.ShowingFullScreenReminder && Escape(), "Two Escapes leave the inner player.");
            await Exited();
            Check(window.WindowFillsScreen, "A video entered from F11 leaves the browser in F11.");
            window.ExecuteCommand("fullscreen");
            Restored();

            prefs.EscapeTwice = false;
            await Enter();
            Check(window.FullScreenVideo?.IsVisible == true && window.WindowState == WindowState.Minimized,
                "By default the video has its own full-screen window and Search steps aside.");
            await Expect(ViewportMatches,
                "The full-screen WebView fills the detached player while the browser is minimized.");
            VideoEscape(window.FullScreenVideo!);
            await Exited();
            Restored();

            bool ViewportMatches() => window.FullScreenVideo is { } videoWindow && VisualChildren(videoWindow)
                .OfType<Microsoft.Web.WebView2.Wpf.WebView2CompositionControl>()
                .Any(view => view.CoreWebView2 == controller && view.IsVisible &&
                    Math.Abs(view.ActualWidth - videoWindow.ActualWidth) < 1 &&
                    Math.Abs(view.ActualHeight - videoWindow.ActualHeight) < 1);

            prefs.KeepsWindow = true;
            await Enter();
            Check(window.FullScreenVideo?.IsVisible == true && window.IsVisible && Control("Return to tab") != null,
                "Keep browsing leaves the original browser usable and the tab has a return control.");
            var other = window.OpenTab(origin + "/alongside-video");
            await WaitFor(window.GetPage(other), "/alongside-video", token);
            Check(window.PageFillsScreen(page) && controller.ContainsFullScreenElement,
                "Another tab opens without ending playback in the separate window.");
            await Idle(window, token);
            var video = window.FullScreenVideo!;
            var oldTitle = NativeWindowTitle(video);
            await window.GetPage(other).Core!.ExecuteScriptAsync("document.title = 'Alongside playback'");
            await Idle(window, token);
            Check(NativeWindowTitle(video) == oldTitle, "A sibling page cannot rename the full-screen video.");
            var browserTitle = NativeWindowTitle(window);
            await controller.ExecuteScriptAsync("document.title = '  Sharing the presentation  '");
            for (var turn = 0; turn < 80 && NativeWindowTitle(video) != "Sharing the presentation"; turn++)
                await Task.Delay(25, token);
            Check(NativeWindowTitle(video) == "Sharing the presentation" && NativeWindowTitle(window) == browserTitle,
                "The full-screen window follows the page title while the browser shows the other tab.");
            window.FullScreenVideo!.Close();
            await Exited();
            Check(window.Active == other && page.Core == controller, "Closing the video preserves the separately selected tab.");
            window.Select(tab, focus: false);
            await Idle(window, token);
            Restored();
        }
        finally
        {
            window.CloseRequested();
            prefs.SettingsPage = savedSettingsPage;
            (prefs.FullScreenInWindow, prefs.KeepsWindow, prefs.EscapeTwice, prefs.LightsInFullScreen,
                prefs.CardsInFullScreen, prefs.PageCard, prefs.Sidebar, prefs.Layout, prefs.HideSidebarUntilHover, prefs.Narrowed) = before;
        }
    }
}
