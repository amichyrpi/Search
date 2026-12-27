using System.Windows.Automation;
using System.Windows.Interop;
using System.Windows.Shell;
using System.Windows.Media.Imaging;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseGlass(App app, string origin, CancellationToken token)
    {
        var checkPixels = Environment.GetEnvironmentVariable("SEARCH_CHECK_GLASS_PIXELS") == "1";
        var p = app.Prefs;
        var before = (p.Look, p.Glass, p.GlassPages, p.GlassClear, p.GlassGrain, p.GlassStyle, p.Layout, p.Sidebar,
            p.HideSidebarUntilHover, p.SidebarOnRight, p.InstantMotion, p.PageCard, p.DarkenPages, p.DuskSites, p.CardsInFullScreen);
        p.Glass = p.GlassPages = p.DarkenPages = p.HideSidebarUntilHover = p.SidebarOnRight = false;
        p.Look = Look.Dark;
        p.Layout = TabLayout.Sidebar;
        p.Sidebar = SidebarState.Full;
        p.InstantMotion = p.PageCard = true;
        p.GlassStyle = GlassStyle.Frosted;
        p.GlassClear = .5;
        p.GlassGrain = .2;
        var window = app.OpenWindow(new WindowSession { Width = 960, Height = 620 }, show: false);
        window.ShowActivated = window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -30000;
        try
        {
            window.Show();
            var page = window.GetPage(window.OpenTab(origin + "/dusk-light"));
            await WaitFor(page, "/dusk-light", token);
            await page.Execute("window.keptDocument = true");
            var view = page.FindView;
            var content = (Grid)window.Content;
            var card = VisualChildren(window).OfType<CardEdge>().Single(item => AutomationProperties.GetAutomationId(item) == "PageCard");
            bool Rule() => VisualChildren(window).OfType<Border>().Any(item => AutomationProperties.GetAutomationId(item) == "ColumnHairline");
            async Task Apply()
            {
                window.RefreshPreferences();
                await Idle(window, token);
                window.UpdateLayout();
            }
            byte[] Sidebar()
            {
                window.UpdateLayout();
                var image = new RenderTargetBitmap(100, (int)content.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                image.Render(content);
                var pixel = new byte[4];
                image.CopyPixels(new Int32Rect(43, (int)(content.ActualHeight * .65), 1, 1), pixel, 4, 0);
                return pixel;
            }

            await Apply();
            if (SystemParameters.HighContrast)
            {
                p.Glass = p.GlassPages = true;
                await Apply();
                Check(!window.GlassActive && !window.PagesOnGlass, "High contrast keeps the window opaque.");
                Check(!checkPixels, "The on-screen glass test needs desktop transparency enabled.");
                return;
            }
            Check(!Rule() && card.HasCard && Sidebar() is [16, 16, 16, 255], "The card rests on the dark frame.");
            p.PageCard = false;
            await Apply();
            Check(Rule() && !card.HasCard && Sidebar() is [25, 25, 25, 255],
                "Edge to edge switches to the page ground and draws one sidebar seam.");
            p.Glass = true;
            await Apply();
            if (!window.GlassActive)
            {
                Check(Rule() && Sidebar() is [25, 25, 25, 255], "Without desktop effects the solid layout is preserved.");
                Check(!checkPixels && Environment.GetEnvironmentVariable("SEARCH_REQUIRE_GLASS") != "1", "Required desktop blur is available.");
                return;
            }

            var source = (HwndSource)PresentationSource.FromVisual(window);
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621) &&
                DwmGetWindowAttribute(source.Handle, 38, out var material, sizeof(int)) == 0)
                Check(material == 3 &&
                    WindowChrome.GetWindowChrome(window)?.GlassFrameThickness == WindowChrome.GlassFrameCompleteThickness,
                    "One acrylic provider paints the extended frame.");
            Check(!Rule() && !window.PagesOnGlass && Sidebar()[3] is > 0 and < 90 &&
                source.CompositionTarget?.BackgroundColor == Colors.Transparent &&
                view.DefaultBackgroundColor.A == 255, "Frosted glass clears the frame but leaves the site opaque.");
            p.Look = Look.Light;
            await Apply();
            Check(window.GlassActive && view.DefaultBackgroundColor.A == 255,
                "Changing the theme keeps acrylic and the opaque WebView canvas.");
            p.Look = Look.Dark;
            await Apply();
            p.GlassClear = 1;
            p.GlassGrain = 0;
            window.RefreshGlassAppearance();
            Check(Sidebar()[3] == 0, "Full transparency and zero grain leave only the system blur.");
            p.GlassClear = 0;
            window.RefreshGlassAppearance();
            Check(Sidebar()[3] is >= 78 and <= 80, "Full tint paints the space at 31 percent.");
            p.GlassGrain = 1;
            window.RefreshGlassAppearance();
            var grain = VisualChildren(window).OfType<Border>().Select(element => element.Background)
                .OfType<ImageBrush>().Single(brush => brush.TileMode == TileMode.Tile && brush.Viewport.Width == 64);
            Check(grain.Opacity == .113 && Sidebar()[3] > 80, "Grain is a separate layer over the tint.");
            p.PageCard = p.GlassPages = true;
            p.GlassStyle = GlassStyle.Liquid;
            await Apply();
            Check(window.PagesOnGlass && card.HasCard && card.Child?.Clip != null && view.DefaultBackgroundColor.A == 0,
                "Pages on glass clips the transparent WebView to the rounded card.");
            if (checkPixels)
                await CheckCompositedGlass(window, content, page, token);
            p.DarkenPages = true;
            p.DuskSites = new() { [new Uri(origin).Host] = true };
            await page.Execute("document.body.style.backgroundColor = 'white'");
            await Apply();
            async Task Paper(string value)
            {
                var limit = DateTime.UtcNow.AddSeconds(6);
                while (await page.Execute("getComputedStyle(document.documentElement).getPropertyValue('--office-dusk-paper').trim()") != "\"" + value + "\"")
                {
                    Check(DateTime.UtcNow < limit, "Dusk follows the glass preference on the same document. Expected " + value);
                    await Task.Delay(50, token);
                }
            }
            await Paper("0");
            p.GlassPages = false;
            await Apply();
            await Paper("1");
            Check(!window.PagesOnGlass && view.DefaultBackgroundColor.A == 255, "Turning off Pages restores the canvas.");
            p.GlassPages = true;
            p.Layout = TabLayout.AcrossTop;
            await Apply();
            Check(window.PagesOnGlass && !card.HasCard && !Rule(), "The tab strip shares the same glass.");
            window.ExecuteCommand("fullscreen");
            await Idle(window, token);
            Check(!window.GlassActive && !window.PagesOnGlass && view.DefaultBackgroundColor.A == 255,
                "Full screen suspends the glass.");
            window.ExecuteCommand("fullscreen");
            await Idle(window, token);
            Check(window.GlassActive && window.PagesOnGlass && view.DefaultBackgroundColor.A == 0,
                "Leaving full screen restores the glass.");
            p.Layout = TabLayout.Sidebar;
            p.CardsInFullScreen = false;
            await Apply();
            window.ExecuteCommand("split");
            await Idle(window, token);
            CardEdge[] SplitCards() => VisualChildren(window).OfType<CardEdge>().Where(item => item.Tag is Guid).ToArray();
            var pair = SplitCards();
            Check(pair.Length == 2 && pair.All(item => item.HasCard && item.GlassPage), "The two split panes have glass cards.");
            p.GlassPages = false;
            await Apply();
            Check(card.Background is SolidColorBrush { Color.A: 0 } && SplitCards().All(item => item.HasCard && !item.GlassPage) &&
                view.DefaultBackgroundColor.A == 255, "Opaque split pages leave the gutter open to window glass.");
            var divider = VisualChildren(window).OfType<GridSplitter>().Single(item =>
                AutomationProperties.GetName(item) == "Resize split pages");
            var point = divider.TranslatePoint(new Point(divider.ActualWidth / 2, 20), content);
            var gutter = new RenderTargetBitmap((int)content.ActualWidth, (int)content.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            gutter.Render(content);
            var pixel = new byte[4];
            gutter.CopyPixels(new Int32Rect((int)point.X, (int)point.Y, 1, 1), pixel, 4, 0);
            Check(pixel[3] < 180, "The split gutter renders translucent beside opaque pages.");
            p.GlassPages = true;
            await Apply();
            pair = SplitCards();
            window.ExecuteCommand("fullscreen");
            await Idle(window, token);
            Check(pair.All(item => !item.HasCard && !item.GlassPage && item.Child?.Clip == null),
                "Full screen squares and darkens both live panes.");
            window.ExecuteCommand("fullscreen");
            await Idle(window, token);
            Check(pair.All(item => item.HasCard && item.GlassPage && item.Child?.Clip != null),
                "Exiting full screen restores both pane clips without replacing the controls.");
            p.Glass = false;
            await Apply();
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621) &&
                DwmGetWindowAttribute(source.Handle, 38, out var restored, sizeof(int)) == 0)
                Check(restored is 0 or 1, "Turning Glass off removes the native backdrop.");
            Check(!window.GlassActive && !window.PagesOnGlass && view.DefaultBackgroundColor.A == 255 &&
                await page.Execute("window.keptDocument") == "true", "No change of material reloads the document.");
        }
        finally
        {
            window.CloseRequested();
            (p.Look, p.Glass, p.GlassPages, p.GlassClear, p.GlassGrain, p.GlassStyle, p.Layout, p.Sidebar,
                p.HideSidebarUntilHover, p.SidebarOnRight, p.InstantMotion, p.PageCard, p.DarkenPages, p.DuskSites, p.CardsInFullScreen) = before;
        }
    }

    // Opt in on an interactive desktop. RenderTargetBitmap only sees the WPF
    // tree, even when a separate composition target hides the entire client.
    private static async Task CheckCompositedGlass(BrowserWindow window, Grid root, TabPage page, CancellationToken token)
    {
        var marker = new Border
        {
            Width = 36, Height = 36, Margin = new Thickness(38, 0, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center,
            Background = Brushes.Lime, IsHitTestVisible = false
        };
        Panel.SetZIndex(marker, int.MaxValue);
        root.Children.Add(marker);
        try
        {
            window.Left = window.Top = 30;
            window.Topmost = true;
            await Idle(window, token);
            await page.Execute("""
                (() => {
                    const marker = document.createElement('div');
                    marker.id = 'glass-probe';
                    marker.style.cssText = 'position:fixed;inset:30%;z-index:2147483647;background:#f0f';
                    document.body.appendChild(marker);
                })()
                """);
            using var pixel = new System.Drawing.Bitmap(1, 1);
            using var graphics = System.Drawing.Graphics.FromImage(pixel);
            System.Drawing.Color Sample(FrameworkElement element)
            {
                var point = element.PointToScreen(new Point(element.ActualWidth / 2, element.ActualHeight / 2));
                graphics.CopyFromScreen((int)point.X, (int)point.Y, 0, 0, pixel.Size);
                return pixel.GetPixel(0, 0);
            }
            for (var attempt = 0; attempt < 50; attempt++)
            {
                await Task.Delay(80, token);
                if (Sample(marker) is not { R: < 65, G: > 190, B: < 65 } ||
                    Sample(page.View) is not { R: > 190, G: < 65, B: > 190 }) continue;
                if (window.WindowState == WindowState.Maximized)
                {
                    Check(window.GlassActive, "Maximized glass retains the compositor backdrop.");
                    return;
                }
                window.WindowState = WindowState.Maximized;
                await Idle(window, token);
            }
            throw new InvalidOperationException("The glass window did not show both the sidebar and web content on screen.");
        }
        finally
        {
            root.Children.Remove(marker);
            window.WindowState = WindowState.Normal;
            window.Topmost = false;
            window.Left = window.Top = -30000;
            await page.Execute("document.getElementById('glass-probe')?.remove()");
        }
    }
}
