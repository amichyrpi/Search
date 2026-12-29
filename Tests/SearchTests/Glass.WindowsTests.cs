using System.Runtime.InteropServices;
using DrawingPoint = System.Drawing.Point;
using System.Windows.Automation;
using System.Windows.Interop;
using System.Windows.Shell;
using System.Windows.Media.Imaging;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task CheckGlassRefraction()
    {
        var source = new Grid { Background = Brushes.Blue };
        var swatch = new Border { Background = Brushes.Red, Width = 96, HorizontalAlignment = HorizontalAlignment.Left };
        source.Children.Add(swatch);
        source.Measure(new Size(192, 112));
        source.Arrange(new Rect(0, 0, 192, 112));
        var material = new PanelMaterial();
        var sample = new Border { Background = material.Brush, Width = 128, Height = 64,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        var fixture = new Window
        {
            ShowInTaskbar = false, ShowActivated = false, WindowStyle = WindowStyle.None,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -30000, Top = -30000,
            Width = 192, Height = 112, Content = new Grid { Children = { source, sample } }
        };
        fixture.Show();
        fixture.UpdateLayout();
        async Task<byte[]> Sample(GlassStyle style)
        {
            material.Update(source, new Rect(32, 24, 128, 64), 12, style, Brushes.Black);
            fixture.UpdateLayout();
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            var shot = new RenderTargetBitmap(128, 64, 96, 96, PixelFormats.Pbgra32);
            shot.Render(sample);
            var bytes = new byte[128 * 4];
            shot.CopyPixels(new Int32Rect(0, 32, 128, 1), bytes, bytes.Length, 0);
            return bytes;
        }
        var frosted = await Sample(GlassStyle.Frosted);
        var liquid = await Sample(GlassStyle.Liquid);
        Check(frosted[82] > 24 && frosted[400] > 24 && liquid[82] > frosted[82] + 10 &&
            liquid[400] > frosted[400] + 10 && frosted[64 * 4] > 0 && frosted[64 * 4 + 2] > 0,
            $"Glass samples and diffuses the two colours behind the panel. Frosted {frosted[82]}/{frosted[400]}, " +
            $"Liquid {liquid[82]}/{liquid[400]}, seam {frosted[256]}/{frosted[258]}. " +
            $"Source {source.RenderSize}, sample {sample.RenderSize}, swatch {swatch.RenderSize} " +
            string.Join(" ", Enumerable.Range(0, 16).Select(i => $"{liquid[i * 32 + 2]}/{liquid[i * 32]}/{liquid[i * 32 + 3]}")));
        swatch.Background = Brushes.Lime;
        var changed = await Sample(GlassStyle.Liquid);
        Check(changed[81] > 45 && changed[82] == 0, "Glass follows the content behind it.");
        material.Disconnect();
        fixture.Close();
        foreach (var horizontal in new[] { false, true })
        {
            var bars = new Grid { Background = Brushes.Black };
            for (var i = 0; i < 96; i += 8)
                bars.Children.Add(new Border
                {
                    Background = Brushes.White, Width = horizontal ? 4 : 96, Height = horizontal ? 96 : 4,
                    HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(horizontal ? i : 0, horizontal ? 0 : i, 0, 0)
                });
            var host = new Border { Child = bars };
            host.Measure(new Size(96, 96));
            host.Arrange(new Rect(0, 0, 96, 96));
            byte[] Pixels()
            {
                var image = new RenderTargetBitmap(96, 96, 96, 96, PixelFormats.Pbgra32);
                image.Render(host);
                var pixels = new byte[96 * 96 * 4];
                image.CopyPixels(pixels, 96 * 4, 0);
                return Enumerable.Range(0, 96).Select(i => pixels[4 * (horizontal ? 48 * 96 + i : i * 96 + 48)]).ToArray();
            }
            var plain = Pixels();
            var effect = new RefractingLabel(horizontal ? new Point(1, 0) : new Point(0, 1), 96);
            bars.Effect = effect;
            effect.SetValue(RefractingLabel.LensProperty, new Point(-.5, 1));
            var passing = Pixels();
            Check(plain.Take(44).Zip(passing).Count(pair => Math.Abs(pair.First - pair.Second) > 40) > 6 &&
                plain.Skip(54).SequenceEqual(passing.Skip(54)), "Only pixels under the travelling glass bend.");
            effect.SetValue(RefractingLabel.LensProperty, new Point(0, 0));
            Check(plain.SequenceEqual(Pixels()), "Glass leaves the resting label sharp.");
        }
    }

    private static async Task ExerciseGlass(App app, string origin, CancellationToken token)
    {
        await CheckGlassRefraction();
        Check(!BrowserWindow.ShowColumnSeam(false, true, false) &&
            !BrowserWindow.ShowColumnSeam(true, true, false) &&
            BrowserWindow.ShowColumnSeam(false, false, false), "Glass merges with the page but a folded overlay keeps its seam.");
        var checkPixels = Environment.GetEnvironmentVariable("SEARCH_CHECK_GLASS_PIXELS") == "1" ||
            Environment.GetEnvironmentVariable("SEARCH_CHECK_GLASS_RESIZE") == "1";
        var p = app.Prefs;
        var before = (p.LiquidTabs, p.LiquidPins, p.PinColours, p.Look, p.Glass, p.GlassPages, p.GlassDark, p.GlassClear, p.GlassGrain, p.GlassStyle, p.Layout, p.Sidebar,
            p.HideSidebarUntilHover, p.SidebarOnRight, p.InstantMotion, p.PageCard, p.DarkenPages, p.DuskSites, p.CardsInFullScreen);
        p.Glass = p.GlassPages = p.DarkenPages = p.HideSidebarUntilHover = p.SidebarOnRight = false;
        p.Look = Look.Dark;
        p.Layout = TabLayout.Sidebar;
        p.Sidebar = SidebarState.Full;
        p.InstantMotion = p.PageCard = true;
        p.GlassStyle = GlassStyle.Frosted;
        p.GlassDark = 0;
        p.GlassClear = .5;
        p.GlassGrain = .2;
        var session = new WindowSession { Width = 960, Height = 620 };
        var window = app.OpenWindow(session, show: false);
        window.ShowActivated = window.ShowInTaskbar = false;
        // Establish the native window's band before WPF creates its HWND.
        // Later topmost requests can be ignored for a background process.
        window.Topmost = checkPixels;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -30000;
        try
        {
            window.Show();
            var active = window.OpenTab(origin + "/dusk-light");
            var page = window.GetPage(active);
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
            bool HasLens()
            {
                static bool Lens(Border? item) => item is { BorderBrush: LinearGradientBrush, Background: LinearGradientBrush };
                if (p.Layout == TabLayout.AcrossTop)
                    return VisualChildren(window).OfType<Border>().Any(item =>
                        AutomationProperties.GetAutomationId(item) == "StripActivePill" && Lens(item));
                return VisualChildren(window).OfType<Button>().Any(button =>
                    button.IsVisible && Lens(button.Template?.FindName("Surface", button) as Border));
            }
            p.LiquidTabs = true;
            await Apply();
            Check(HasLens(), "The active sidebar row gets a lens with desktop glass off and motion reduced.");
            var lens = VisualChildren(window).OfType<LensBorder>().Single(item => item.Background is LinearGradientBrush && item.IsVisible);
            CheckLensProfile(lens);
            p.Sidebar = SidebarState.Icons;
            await Apply();
            Check(HasLens(), "The icons-only rail gives the active tab the same liquid selection.");
            var iconLens = VisualChildren(window).OfType<LensBorder>().Single(item => item.IsVisible && item.Background is LinearGradientBrush);
            Check(iconLens.ActualWidth > 0 && iconLens.ActualWidth <= Metrics.iconColumn &&
                iconLens.ActualHeight > 0, "The lens fits the visible icon tile.");
            p.LiquidPins = false;
            await Apply();
            Check(HasLens(), "Turning off liquid pins does not turn off ordinary icon tabs.");
            active.Pinned = true;
            await Apply();
            Check(!HasLens(), "The pin switch applies to pinned icons.");
            p.LiquidPins = true;
            await Apply();
            Check(HasLens(), "The selected pinned icon receives a lens.");
            active.Pinned = false;
            p.LiquidTabs = false;
            await Apply();
            Check(!HasLens(), "The icon rail removes the lens when disabled.");
            p.LiquidTabs = true;
            p.Sidebar = SidebarState.Full;
            p.Layout = TabLayout.AcrossTop;
            await Apply();
            Check(HasLens(), "The active top tab uses the lens.");
            p.Layout = TabLayout.Sidebar;
            p.LiquidPins = true;
            p.PinColours = false;
            active.Pinned = true;
            await Apply();
            Check(HasLens(), "A plain pinned square gets a lens.");
            var space = session.Spaces.Single(item => item.Id == session.SpaceId);
            var siblings = Enumerable.Range(1, 5).Select(i => new Tab { Pinned = true, Url = origin + "/pin-" + i }).ToArray();
            space.Tabs.AddRange(siblings);
            await Apply();
            var pinGrid = VisualChildren(window).OfType<Canvas>().Single(item =>
                AutomationProperties.GetAutomationId(item) == "PinGrid");
            var selected = window.VisibleTabButton(active)!;
            Rect PinLens()
            {
                var highlight = VisualChildren(pinGrid).OfType<LensBorder>().Single(item =>
                    item.IsVisible && item.Background is LinearGradientBrush);
                Rect Bounds(FrameworkElement element) =>
                    element.TransformToAncestor(pinGrid).TransformBounds(new Rect(element.RenderSize));
                var painted = Bounds(highlight);
                var button = Bounds(selected);
                Check(selected.IsAncestorOf(highlight) && painted.Width > 0 && painted.Height > 0 &&
                    Math.Abs(painted.Left + painted.Width / 2 - button.Left - button.Width / 2) <= 1 &&
                    Math.Abs(painted.Top + painted.Height / 2 - button.Top - button.Height / 2) <= 1,
                    "The only glass highlight stays centred on the selected pin.");
                return painted;
            }
            var resting = PinLens();
            window.ProbeTabDrag(pinGrid, siblings[^1], new Point(5, 5), DragDrop.PreviewDragOverEvent);
            await Idle(window, token);
            Check(PinLens().Location != resting.Location, "Opening a drop slot moves the lens with its pin.");
            window.ProbeTabDrag(pinGrid, siblings[^1], new Point(-10, -10), DragDrop.PreviewDragLeaveEvent);
            await Idle(window, token);
            Check(PinLens() == resting, "Leaving the grid restores the highlighted pin to its original bounds.");
            foreach (var sibling in siblings) space.Tabs.Remove(sibling);
            p.LiquidPins = false;
            await Apply();
            Check(!HasLens(), "Pinned squares can opt out independently.");
            p.LiquidPins = p.PinColours = true;
            await Apply();
            Check(!HasLens(), "Coloured pins keep their own material.");
            active.Pinned = p.LiquidTabs = false;
            p.PageCard = false;
            await Apply();
            Check(!HasLens(), "Disabling the lens restores the ordinary selection.");
            Check(Rule() && !card.HasCard && Sidebar() is [25, 25, 25, 255],
                "Edge to edge switches to the page ground and draws one sidebar seam.");
            p.Glass = true;
            await Apply();
            if (!window.GlassActive)
            {
                Check(Rule() && Sidebar() is [25, 25, 25, 255], "Without desktop effects the solid layout is preserved.");
                Check(!checkPixels && Environment.GetEnvironmentVariable("SEARCH_REQUIRE_GLASS_PANES") != "1" && Environment.GetEnvironmentVariable("SEARCH_REQUIRE_GLASS") != "1", "Required desktop blur is available.");
                return;
            }

            async Task CheckPanel()
            {
                window.FocusAddress(true);
                await Idle(window, token);
                var field = VisualChildren(window).OfType<Border>().Single(item =>
                    AutomationProperties.GetAutomationId(item) == "FloatingAddressField");
                Check(field.Background is VisualBrush && field.Effect == null && AddressEditor(window).Effect == null,
                    "Glass paints the floating field behind its native-resolution text.");
                Check(window.RunShortcut(Key.Escape, ModifierKeys.None), "Dismiss the glass field.");
                await Idle(window, token);
                Check(field.Background is not VisualBrush, "Removing the field disconnects the live brush.");
            }
            await CheckPanel();
            if (Environment.GetEnvironmentVariable("SEARCH_REQUIRE_GLASS_PANES") == "1")
                Check(window.UsesDesktopGlass && SystemParameters.ClientAreaAnimation, "The desktop compositor and motion are required for live pane verification.");
            var source = (HwndSource)PresentationSource.FromVisual(window);
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621) &&
                DwmGetWindowAttribute(source.Handle, 38, out var material, sizeof(int)) == 0)
            {
                var margins = WindowChrome.GetWindowChrome(window)?.GlassFrameThickness;
                Check(material is 0 or 1 && margins == new Thickness(1) ||
                    material == 3 && margins == WindowChrome.GlassFrameCompleteThickness,
                    "Only the desktop acrylic fallback extends the glass frame.");
            }
            Check(!Rule() && !window.PagesOnGlass && Sidebar()[3] is > 0 and < 90 &&
                source.CompositionTarget?.BackgroundColor == Colors.Transparent &&
                view.DefaultBackgroundColor.A == 255, "Frosted glass clears the frame but leaves the site opaque.");
            if (SystemParameters.ClientAreaAnimation)
            {
                var slides = p.SlidesColumn;
                try
                {
                    p.SlidesColumn = true;
                    p.InstantMotion = false;
                    foreach (var right in new[] { false, true })
                    {
                        p.SidebarOnRight = right;
                        await Apply();
                        if (window.UsesDesktopGlass)
                        {
                            await Poll(() => window.GlassHole is { Width: > 100, Height: > 100 } ? window : null,
                                token, "Desktop blur is cut away inside the settled opaque WebView.");
                        }
                        p.Sidebar = SidebarState.Hidden;
                        window.RefreshPreferences();
                        var moving = VisualChildren(window).OfType<Border>().Single(item =>
                            AutomationProperties.GetAutomationId(item) == "FoldedColumn");
                        var host = (DockPanel)card.Parent;
                        Check(window.GlassHole == null && moving.Background == Brushes.Transparent && host.Clip is RectangleGeometry,
                            "The leaving column still sees desktop glass while the page is uncovered.");
                        await Task.Delay(350, token);
                        await Idle(window, token);
                        Check(moving.Parent == null && host.Clip == null, "Folding leaves no mask over the live page.");
                        if (window.UsesDesktopGlass)
                            await Poll(() => window.GlassHole != null ? window : null, token, "Folding settles on the larger page.");
                        window.ShowEdgeColumn(true);
                        Check(window.GlassHole == null && moving.Background != Brushes.Transparent, "The overlay opens on its own ground over the page.");
                        p.Sidebar = SidebarState.Full;
                        await Apply();
                        Check(host.Clip == null && window.GlassActive, "Unfolding restores the full glass and page.");
                    }
                }
                finally
                {
                    p.SlidesColumn = slides;
                    p.SidebarOnRight = false;
                    p.InstantMotion = true;
                    p.Sidebar = SidebarState.Full;
                }
            }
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
            p.GlassDark = .5;
            window.RefreshGlassAppearance();
            Check(Sidebar()[3] is >= 126 and <= 129, "The dark layer shades clear glass without changing space tint.");
            p.GlassDark = 0;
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
            await CheckPanel();
            await Task.Delay(390, token);
            Check(window.GlassHole == null && window.PagesOnGlass && card.HasCard && card.Child?.Clip != null && view.DefaultBackgroundColor.A == 0,
                "Pages on glass clips the transparent WebView to the rounded card.");
            if (checkPixels)
            {
                p.GlassClear = .5;
                p.GlassGrain = .2;
                window.RefreshGlassAppearance();
                await CheckCompositedGlass(window, content, page, token);
                p.GlassStyle = GlassStyle.Liquid;
                await Apply();
            }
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
            (p.LiquidTabs, p.LiquidPins, p.PinColours, p.Look, p.Glass, p.GlassPages, p.GlassDark, p.GlassClear, p.GlassGrain, p.GlassStyle, p.Layout, p.Sidebar,
                p.HideSidebarUntilHover, p.SidebarOnRight, p.InstantMotion, p.PageCard, p.DarkenPages, p.DuskSites, p.CardsInFullScreen) = before;
        }
    }

    // Opt in on an interactive desktop. RenderTargetBitmap only sees the WPF
    // tree, even when a separate composition target hides the entire client.
    private static void CheckLensProfile(LensBorder lens)
    {
        // Sample only the material so that the tab title and icon cannot
        // masquerade as an edge. Keep two pixels for its outside shadow.
        var width = (int)lens.ActualWidth;
        var height = (int)lens.ActualHeight;
        var offset = VisualTreeHelper.GetOffset(lens);
        var dpi = VisualTreeHelper.GetDpi(lens);
        var padX = 2 / dpi.DpiScaleX;
        var padY = 2 / dpi.DpiScaleY;
        var bounds = new Rect(offset.X - padX, offset.Y - padY, width + 2 * padX, height + 2 * padY);
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
            dc.DrawRectangle(new VisualBrush(lens) { ViewboxUnits = BrushMappingMode.Absolute, Viewbox = bounds },
                null, new Rect(bounds.Size));
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(bounds.Width * dpi.DpiScaleX),
            (int)Math.Ceiling(bounds.Height * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        byte[] Sample(int x, int y)
        {
            var pixel = new byte[4];
            bitmap.CopyPixels(new Int32Rect(x, y, 1, 1), pixel, 4, 0);
            return pixel;
        }
        var x = bitmap.PixelWidth / 2;
        var y = bitmap.PixelHeight / 2;
        var bottom = bitmap.PixelHeight - 2;
        Check(Sample(x, y)[3] is >= 26 and <= 50 &&
            Sample(x, 2)[0] > 85 && Math.Max(Sample(x, bottom - 1)[0], Sample(x, bottom - 2)[0]) > 75 &&
            Sample(2, y)[0] < Sample(x, 2)[0] &&
            Sample(x, bottom) is [< 10, _, _, > 85],
            "The lens has a translucent centre, long highlights, softer sides and a dark contact shadow.");
    }

    [DllImport("user32.dll", EntryPoint = "GetWindow")]
    private static extern nint GlassWindowNeighbor(nint hwnd, uint command);

    [DllImport("user32.dll", EntryPoint = "SetWindowPos")]
    private static extern bool ArrangeGlassProbe(nint hwnd, nint after, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll", EntryPoint = "WindowFromPoint")]
    private static extern nint GlassWindowAt(DrawingPoint point);

    [DllImport("user32.dll", EntryPoint = "GetAncestor")]
    private static extern nint GlassWindowRoot(nint hwnd, uint flags);

    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();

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
        var behind = new Window
        {
            ShowInTaskbar = false, ShowActivated = false, WindowStyle = WindowStyle.None,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = 0, Top = 0, AllowsTransparency = true,
            Width = 320, Height = SystemParameters.PrimaryScreenHeight, Background = Brushes.Blue
        };
        try
        {
            // Put the backdrop in place before bringing Search on screen.
            behind.Show();
            await Idle(window, token);
            window.Left = window.Top = 30;
            await Idle(window, token);
            BringFixtureBehindGlass();
            Marshal.ThrowExceptionForHR(DwmFlush());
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
            System.Drawing.Color ReadPixel(Point screen)
            {
                graphics.CopyFromScreen((int)screen.X, (int)screen.Y, 0, 0, pixel.Size);
                return pixel.GetPixel(0, 0);
            }
            System.Drawing.Color Sample(FrameworkElement element) =>
                ReadPixel(element.PointToScreen(new Point(element.ActualWidth / 2, element.ActualHeight / 2)));
            bool LiveViewport()
            {
                var web = page.FindView;
                var scale = VisualTreeHelper.GetDpi(web);
                return Sample(page.View) is { R: > 190, G: < 65, B: > 190 } &&
                    VisualChildren(web).OfType<Image>().Any(image => image.Source is D3DImage frame &&
                        Math.Abs(frame.PixelWidth - web.ActualWidth * scale.DpiScaleX) <= 2 &&
                        Math.Abs(frame.PixelHeight - web.ActualHeight * scale.DpiScaleY) <= 2);
            }
            void BringFixtureBehindGlass()
            {
                var browserHandle = new WindowInteropHelper(window).Handle;
                var layer = window.GlassBackdropHandle;
                var after = layer == 0 ? browserHandle : layer;
                var fixtureHandle = new WindowInteropHelper(behind).Handle;
                const uint noSize = 1, noMove = 2, noActivate = 0x10;
                // Keep the synthetic wall on the same side of all unrelated
                // windows while allowing Search to maintain its own backdrop.
                if (GlassWindowNeighbor(after, 2) != fixtureHandle)
                    Check(ArrangeGlassProbe(fixtureHandle, after, 0, 0, 0, 0, noSize | noMove | noActivate),
                        "Could not position the test backdrop.");
            }
            string BackdropOrder()
            {
                const uint nextWindow = 2;
                const int extendedStyle = -20, topmost = 8;
                var browserHandle = new WindowInteropHelper(window).Handle;
                var backdropHandle = window.GlassBackdropHandle;
                var fixtureHandle = new WindowInteropHelper(behind).Handle;
                if (backdropHandle == 0) return "built-in backdrop";

                var browserTopmost = (GetFrameStyle(browserHandle, extendedStyle) & topmost) != 0;
                var backdropTopmost = (GetFrameStyle(backdropHandle, extendedStyle) & topmost) != 0;
                var entersBackdrop = GlassWindowNeighbor(browserHandle, nextWindow) == backdropHandle;
                var entersFixture = GlassWindowNeighbor(backdropHandle, nextWindow) == fixtureHandle;
                return $"browser topmost {browserTopmost}, glass topmost {backdropTopmost}, adjacent {entersBackdrop}, fixture adjacent {entersFixture}";
            }

            // The marker proves WPF and WebView2 survived the switch. Change
            // the colour behind the sidebar to catch an opaque fallback too.
            async Task WaitForBackdropInput(Func<System.Drawing.Color, bool> matches, double offset = 0)
            {
                // In the restored position the first eight pixels of the
                // fixture are outside Search, so its paint can be checked
                // independently of the compositor effect.
                var point = root.PointToScreen(new Point(0, root.ActualHeight * .74 + offset));
                var control = new Point(8, point.Y);
                var sample = ReadPixel(control);
                for (var attempt = 0; attempt < 40 && !matches(sample); attempt++)
                {
                    await Task.Delay(50, token);
                    sample = ReadPixel(control);
                }
                Check(matches(sample), $"The glass color source must finish painting ({sample}, {BackdropOrder()}).");
            }
            async Task<int> RedMinusBlue()
            {
                // The fixture and compositor submit independently. Require two
                // consecutive frames of the requested colour before measuring tint.
                var red = behind.Background == Brushes.Red;
                var consecutive = 0;
                var value = 0;
                for (var attempt = 0; attempt < 20; attempt++)
                {
                    if (attempt % 5 == 0) BringFixtureBehindGlass();
                    await Task.Delay(50, token);
                    Marshal.ThrowExceptionForHR(DwmFlush());
                    var sample = ReadPixel(root.PointToScreen(new Point(76, root.ActualHeight * .74)));
                    value = sample.R - sample.B;
                    consecutive = (red ? value > 0 : value < 0) ? consecutive + 1 : 0;
                    if (consecutive >= 2) return value;
                }
                var location = root.PointToScreen(new Point(76, root.ActualHeight * .74));
                throw new InvalidOperationException($"The desktop did not reach {(red ? "red" : "blue")} through {window.Prefs.GlassStyle} in {window.WindowState} (difference {value}, sample {ReadPixel(location)} at {location}, marker {Sample(marker)}, view {Sample(page.View)}, hole {window.GlassHole}, {BackdropOrder()}).");
            }
            // Keep the same page and target visible across style changes.
            // Switching material should not reset the web surface.
            var cycles = Environment.GetEnvironmentVariable("SEARCH_CHECK_GLASS_RESIZE") == "1" ? 3 : 1;
            foreach (var style in Enumerable.Range(0, cycles).SelectMany(_ => new[] { GlassStyle.Liquid, GlassStyle.Frosted }))
            {
                if (window.Prefs.GlassStyle != style)
                {
                    var backdropHandle = window.GlassBackdropHandle;
                    window.Prefs.GlassStyle = style;
                    window.RefreshPreferences();
                    await Idle(window, token);
                    Check(backdropHandle == 0 || backdropHandle == window.GlassBackdropHandle,
                        "Changing the blur style preserves the live compositor target.");
                }
                await CheckStyle(style);
            }

            async Task CheckSidebarEdges(GlassStyle style, bool right)
            {
                behind.Left = right ? window.Left + window.ActualWidth + 30 - behind.Width : 0;
                window.Prefs.SidebarOnRight = right;
                window.Prefs.GlassPages = false;
                window.RefreshPreferences();
                await Idle(window, token);
                await Poll(() => window.GlassHole != null ? window : null, token,
                    "An opaque page stops sampling behind the WebView.");
                var hole = window.GlassHole!.Value;
                var x = right ? root.ActualWidth - 14 : 14;
                var origin = root.PointToScreen(new Point(x, 0));
                var joinX = root.PointToScreen(default).X + (right ? hole.Right : hole.Left);
                // Keep one stationary pattern behind both render paths. Place
                // horizontal edges across the sidebar and a vertical edge under
                // the toolbar, right at the bounds of the opaque page mask.
                var top = behind.PointFromScreen(new Point(origin.X, origin.Y + hole.Top)).Y;
                var bottom = behind.PointFromScreen(new Point(origin.X, origin.Y + hole.Bottom)).Y;
                var join = behind.PointFromScreen(new Point(joinX, origin.Y)).X;
                var bounds = new Rect(behind.RenderSize);
                var pattern = new DrawingGroup();
                using (var draw = pattern.Open())
                {
                    draw.DrawRectangle(Brushes.Black, null, bounds);
                    draw.DrawRectangle(Brushes.White, null, new Rect(0, top, bounds.Width, bottom - top));
                    draw.DrawRectangle(Brushes.Black, null, new Rect(join - 64, 0, 64, bounds.Height));
                    draw.DrawRectangle(Brushes.White, null, new Rect(join, 0, 64, bounds.Height));
                }
                behind.Background = new DrawingBrush(pattern) { ViewboxUnits = BrushMappingMode.Absolute, Viewbox = bounds };
                async Task<int[]> Samples()
                {
                    await Task.Delay(380, token);
                    Marshal.ThrowExceptionForHR(DwmFlush());
                    int Level(double x, double y) => ReadPixel(new Point(x, origin.Y + y)).R;
                    return [Level(origin.X, hole.Top - 3), Level(origin.X, hole.Top + 3),
                        Level(origin.X, hole.Bottom - 3), Level(origin.X, hole.Bottom + 3),
                        Level(joinX - 3, 4), Level(joinX + 3, 4)];
                }
                var settled = await Samples();
                window.Prefs.GlassPages = true;
                window.RefreshPreferences();
                await Idle(window, token);
                var whole = await Samples();
                Check(window.GlassHole == null && whole[1] > whole[0] && whole[2] > whole[3] && whole[5] > whole[4] &&
                    settled.Zip(whole).All(pair => Math.Abs(pair.First - pair.Second) <= 10),
                    $"{style} changed at the {(right ? "right" : "left")} sidebar edges on an opaque tab " +
                    $"({string.Join(", ", whole)} to {string.Join(", ", settled)}).");
            }

            async Task CheckStyle(GlassStyle style)
            {
                BringFixtureBehindGlass();
                await WaitForBackdropInput(sample => sample is { R: < 15, G: < 15, B: > 220 });
                var blue = await RedMinusBlue();
                var blueOrder = BackdropOrder();
                behind.Background = Brushes.Red;
                await WaitForBackdropInput(sample => sample is { R: > 220, G: < 15, B: < 15 });
                var red = await RedMinusBlue();
                // Red minus blue spans 510 steps for an unfiltered background.
                // Check the default transmission, not just an almost opaque blur.
                var minimum = style == GlassStyle.Liquid ? 330 : 245;
                Check(red - blue > minimum && red - blue < 508, $"{style} must transmit and tint the desktop (blue {blue}, red {red}, marker {Sample(marker)}, view {Sample(page.View)}, at {root.PointToScreen(default)}). Blue order: {blueOrder}. Red order: {BackdropOrder()}.");
                if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
                {
                    // A step between two flat colours tests blur independently of tint.
                    // Keep the sample over the synthetic backdrop during the move.
                    var y = root.ActualHeight * .74;
                    var boundary = behind.PointFromScreen(root.PointToScreen(new Point(120, y))).Y / behind.ActualHeight;
                    behind.Background = new LinearGradientBrush
                    {
                        StartPoint = new Point(0, 0), EndPoint = new Point(0, 1),
                        GradientStops = { new(Colors.Black, boundary), new(Colors.White, boundary) }
                    };
                    int Level(double offset) => ReadPixel(root.PointToScreen(new Point(120, y + offset))).R;
                    async Task<int> EdgeContrast()
                    {
                        await Task.Delay(380, token);
                        return Level(10) - Level(-10);
                    }
                    await WaitForBackdropInput(sample => sample is { R: < 15, G: < 15, B: < 15 }, -10);
                    await WaitForBackdropInput(sample => sample is { R: > 220, G: > 220, B: > 220 }, 10);
                    var normal = await EdgeContrast();
                    var order = BackdropOrder();
                    var controlY = root.PointToScreen(new Point(0, y)).Y;
                    var controlDark = ReadPixel(new Point(8, controlY - 10));
                    var controlLight = ReadPixel(new Point(8, controlY + 10));
                    window.Left = -45;
                    var partial = await EdgeContrast();
                    window.Left = 30;
                    var returned = await EdgeContrast();
                    Check(style == GlassStyle.Liquid ? normal is > 125 and < 200 : normal is > 58 and < 120,
                        $"{style} must diffuse the edge at its own radius (contrast {normal}, control {controlDark} to {controlLight}, {order}).");
                    Check(Math.Abs(partial - normal) <= 10 && Math.Abs(returned - normal) <= 10,
                        $"{style} blur changed at the screen edge ({normal}, {partial}, {returned}).");
                    if (window.UsesDesktopGlass)
                    {
                        await CheckSidebarEdges(style, true);
                        await CheckSidebarEdges(style, false);
                    }
                    behind.Background = Brushes.Red;
                    await Task.Delay(380, token);
                }
                for (var attempt = 0; attempt < 50; attempt++)
                {
                    await Task.Delay(80, token);
                    if (Sample(marker) is not { R: < 65, G: > 190, B: < 65 } || !LiveViewport()) continue;
                    if (window.WindowState == WindowState.Maximized)
                    {
                        Check(window.GlassActive, "Maximized glass retains the compositor backdrop.");
                        var maximizedRed = await RedMinusBlue();
                        behind.Background = Brushes.Blue;
                        var maximizedBlue = await RedMinusBlue();
                        Check(maximizedRed - maximizedBlue > minimum && maximizedRed - maximizedBlue < 508,
                            $"{style} must transmit and tint the desktop when maximized (blue {maximizedBlue}, red {maximizedRed}).");
                        Check(LiveViewport(),
                            $"{style} retains the live page after the maximized backdrop settles.");
                        window.WindowState = WindowState.Normal;
                        await Idle(window, token);
                        var restoredBlue = await RedMinusBlue();
                        behind.Background = Brushes.Red;
                        var restoredRed = await RedMinusBlue();
                        Check(Math.Abs((restoredRed - restoredBlue) - (red - blue)) <= 10,
                            $"{style} must retain its tint after restoring (blue {restoredBlue}, red {restoredRed}).");
                        for (var i = 0; i < 20 && !LiveViewport(); i++) await Task.Delay(50, token);
                        Check(LiveViewport(), $"{style} restored the live page at the restored viewport size.");
                        if (cycles > 1)
                        {
                            await page.Execute("document.getElementById('glass-probe').style.background = '#0ff'");
                            await Task.Delay(350, token);
                            Check(Sample(page.View) is { R: < 65, G: > 190, B: > 190 },
                                $"{style} continues to paint new frames after restoration.");
                            await page.Execute("document.getElementById('glass-probe').style.background = '#f0f'");
                            await Poll(() => LiveViewport() ? page : null, token,
                                $"{style} paints the restored page before the desktop changes.");
                        }
                        behind.Background = Brushes.Blue;
                        if (cycles > 1)
                        {
                            // Separate the desktop colour change from the next
                            // material switch. Verify both transitions.
                            await WaitForBackdropInput(sample => sample is { R: < 15, G: < 15, B: > 220 });
                            var finalBlue = await RedMinusBlue();
                            Check(Math.Abs(finalBlue - blue) <= 10,
                                $"{style} follows a change behind the restored window ({blue} to {finalBlue}).");
                            Check(LiveViewport(),
                                $"{style} displays the next page frame before switching material.");
                        }
                        return;
                    }
                    window.WindowState = WindowState.Maximized;
                    await Idle(window, token);
                }
                var details = await page.Execute("""
                    (() => {
                        const probe = document.getElementById('glass-probe');
                        return [document.visibilityState, window.keptDocument, innerWidth, innerHeight,
                            probe?.getBoundingClientRect()?.toJSON(), probe && getComputedStyle(probe).backgroundColor,
                            document.elementFromPoint(innerWidth / 2, innerHeight / 2)?.id];
                    })()
                    """);
                var point = page.View.PointToScreen(new Point(page.View.ActualWidth / 2, page.View.ActualHeight / 2));
                var pixelHit = GlassWindowAt(new DrawingPoint((int)point.X, (int)point.Y));
                var atBrowser = GlassWindowRoot(pixelHit, 2) == new WindowInteropHelper(window).Handle;
                var web = page.FindView;
                var hit = root.InputHitTest(root.PointFromScreen(point));
                var surfaces = string.Join(", ", VisualChildren(web).OfType<Image>()
                    .Select(image => $"{image.Source?.GetType().Name} {image.Source?.Width}x{image.Source?.Height} at {image.RenderSize}"));
                throw new InvalidOperationException(
                    $"{style} {window.WindowState} lost sidebar {Sample(marker)} or web content {Sample(page.View)} " +
                    $"(web visible {web.IsVisible}, bounds {web.RenderSize}, hit {hit?.GetType().Name}, surfaces {surfaces}) " +
                    $"(blue {blue}, red {red}, page {details}, sample belongs to Search {atBrowser}, {BackdropOrder()}).");
            }
        }
        finally
        {
            behind.Close();
            root.Children.Remove(marker);
            window.WindowState = WindowState.Normal;
            await Idle(window, token);
            window.Topmost = false;
            window.Left = window.Top = -30000;
            await page.Execute("document.getElementById('glass-probe')?.remove()");
        }
    }
}
