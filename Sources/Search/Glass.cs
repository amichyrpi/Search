using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Shell;
using Microsoft.Win32;

namespace Search.Windows;

internal sealed partial class BrowserWindow
{
    // One desktop material behind the whole frame. Keep the WebView opaque
    // unless the user also opts in to showing glass through transparent sites.
    internal bool GlassActive { get; private set; }
    internal bool PagesOnGlass { get; private set; }
    private Grid? glassSurface;
    private Border? glassShade;
    private (bool requested, bool dark, GlassStyle style)? backdrop;
    private DesktopGlass? desktopGlass;
    private bool systemBackdrop;
    private bool glassRefreshPending;
    private System.Windows.Threading.DispatcherTimer? glassSettle;
    internal bool UsesDesktopGlass => desktopGlass != null;
    internal Rect? GlassHole => desktopGlass?.Hole;
#if SEARCH_SMOKE_TESTS
    internal nint GlassBackdropHandle => desktopGlass?.Handle ?? 0;
#endif

    private void UnsettleGlass()
    {
        glassSettle?.Stop();
        if (desktopGlass == null || closed) return;
        desktopGlass.Whole();
        if (PagesOnGlass || browser.Space.Panes.Count > 1 || fullScreen || ActivePage == null) return;
        if (glassSettle == null)
        {
            glassSettle = new() { Interval = TimeSpan.FromMilliseconds(300) };
            glassSettle.Tick += (_, _) =>
            {
                glassSettle.Stop();
                if (closed || desktopGlass == null || PagesOnGlass || fullScreen || foldPageClip != null ||
                    browser.Space.Panes.Count > 1 || ActivePage?.OpaqueGlassView is not { } view ||
                    !stageCard.IsAncestorOf(view) || !view.IsArrangeValid || !view.IsVisible ||
                    view.ActualWidth <= 72 || view.ActualHeight <= 72) return;
                var area = new Rect(view.PointToScreen(default), view.PointToScreen(new Point(view.ActualWidth, view.ActualHeight)));
                area.Intersect(new Rect(stageCard.PointToScreen(default),
                    stageCard.PointToScreen(new Point(stageCard.ActualWidth, stageCard.ActualHeight))));
                if (!area.IsEmpty) desktopGlass.Cut(area, VisualTreeHelper.GetDpi(this).DpiScaleX);
            };
        }
        glassSettle.Start();
    }

    private void WatchGlass()
    {
        if (PresentationSource.FromVisual(this) is not HwndSource source) return;
        source.AddHook(GlassSettingsChanged);
        stageCard.SizeChanged += (_, _) => UnsettleGlass();
        SizeChanged += (_, _) => UnsettleGlass();
        Closed += (_, _) =>
        {
            glassSettle?.Stop();
            desktopGlass?.Dispose();
            desktopGlass = null;
            if (!source.IsDisposed) source.RemoveHook(GlassSettingsChanged);
        };
    }

    private IntPtr GlassSettingsChanged(IntPtr hwnd, int message, IntPtr value, IntPtr data, ref bool handled)
    {
        if (message == 0x0047) desktopGlass?.Place(windowCorners.Square); // WM_WINDOWPOSCHANGED
        // Refresh the physical blur radius on WM_DPICHANGED too.
        if (message is 0x001A or 0x031E or 0x031A or 0x02E0 && Prefs.Glass && !glassRefreshPending && !closed)
        {
            glassRefreshPending = true;
            Dispatcher.InvokeAsync(() =>
            {
                glassRefreshPending = false;
                backdrop = null;
                if (!closed) DrawChrome();
            });
        }
        return IntPtr.Zero;
    }

    private static bool AllowsBackdrop()
    {
        if (SystemParameters.HighContrast || !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763)) return false;
        try
        {
            return Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "EnableTransparency", 1) is not 0;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            return false;
        }
    }

    private void SetWindowMaterial(string ground)
    {
        glassSurface = null;
        glassShade = null;
        var requested = Prefs.Glass && WindowState != WindowState.Minimized && !fullScreen &&
            !Welcoming && !SystemParameters.HighContrast;
        var dark = requested && Design.IsDark(Prefs.Look);
        var style = Prefs.GlassStyle;
        if (backdrop != (requested, dark, style) && PresentationSource.FromVisual(this) is HwndSource source)
        {
            ApplyBackdrop(source, requested && AllowsBackdrop(), dark, style);
            backdrop = (requested, dark, style);
        }
        if (GlassActive)
        {
            desktopGlass?.UpdateCorners(windowCorners.Square);
            Background = root.Background = chrome.Background = Brushes.Transparent;
        }
        else
        {
            SetGlassFrame(new Thickness(1));
            Design.Use(this, BackgroundProperty, ground);
            Design.Use(root, Panel.BackgroundProperty, ground);
            Design.Use(chrome, Panel.BackgroundProperty, ground);
        }

        if (PagesOnGlass != (GlassActive && Prefs.GlassPages))
        {
            PagesOnGlass = GlassActive && Prefs.GlassPages;
            foreach (var tab in web.Values) tab.RefreshGlassCanvas();
            foreach (var tab in peekStacks.Values.SelectMany(stack => stack)) tab.RefreshGlassCanvas();
            peek?.RefreshGlassCanvas();
        }
        UnsettleGlass();
    }

    private void ApplyBackdrop(HwndSource source, bool enabled, bool dark, GlassStyle style)
    {
        const int ImmersiveDarkMode = 20;
        const int SystemBackdropType = 38;
        const int NoBackdrop = 1;
        const int DwmDesktopAcrylic = 3;
        var modern = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621);
        var wasCustom = GlassActive && !systemBackdrop;
        // Keep the live backdrop surface when changing radius or theme. A new
        // target can briefly sample an older frame while the previous one retires.
        if (enabled && desktopGlass?.TrySetStyle(style) == true)
        {
            if (modern) Set(ImmersiveDarkMode, dark ? 1 : 0);
            return;
        }

        desktopGlass?.Dispose();
        desktopGlass = null;
        if (systemBackdrop) Set(SystemBackdropType, NoBackdrop);
        else if (GlassActive && !enabled) SetBlur(source.Handle, false, dark, style);
        systemBackdrop = GlassActive = false;
        if (enabled)
        {
            if (modern) Set(ImmersiveDarkMode, dark ? 1 : 0);
            SetGlassFrame(new Thickness(1));
            SetNativeGlassMargins(source.Handle, 0, 0);
            desktopGlass = DesktopGlass.Create(source.Handle, style, windowCorners.Square);
            if (desktopGlass != null && !SetBlur(source.Handle, true, dark, style, composed: true))
            {
                desktopGlass.Dispose();
                desktopGlass = null;
            }
            GlassActive = desktopGlass != null || SetBlur(source.Handle, true, dark, style);
            if (!GlassActive && modern)
            {
                SetGlassFrame(WindowChrome.GlassFrameCompleteThickness);
                systemBackdrop = GlassActive = Set(SystemBackdropType, DwmDesktopAcrylic);
            }
        }
        if (GlassActive && source.CompositionTarget is { } target) target.BackgroundColor = Colors.Transparent;
        if (!GlassActive && (enabled || wasCustom) && WindowChrome.GetWindowChrome(this) != null)
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            SetNativeGlassMargins(source.Handle, (int)Math.Ceiling(dpi.DpiScaleX),
                (int)Math.Ceiling(dpi.DpiScaleY));
        }

        bool Set(int attribute, int option) =>
            SetBackdropAttribute(source.Handle, attribute, ref option, sizeof(int)) >= 0;
    }

    private void SetGlassFrame(Thickness margins)
    {
        if (WindowChrome.GetWindowChrome(this) is { } frame && frame.GlassFrameThickness != margins)
            frame.GlassFrameThickness = margins;
    }

    private void PaintStageGround()
    {
        PaintPageGround(stageCard);
        // Individual pane cards own their opaque backing. The gutters expose
        // the same frame material and space wash as the rest of the chrome.
        if (browser.Space.Panes.Count > 1) stageCard.Background = Brushes.Transparent;
    }

    private void PaintPageGround(CardEdge card)
    {
        card.GlassPage = PagesOnGlass;
        if (PagesOnGlass) card.Background = Brushes.Transparent;
        else Design.Use(card, Border.BackgroundProperty, "Ground");
    }

    // Frosted diffuses the edge evenly along the top. Liquid catches
    // directional light near opposite corners and clears towards the centre.
    private static readonly Brush FrostedEdge = GlassLight(new Point(0, 1), 46, 14, 25);
    private static readonly Brush LiquidEdge = GlassLight(new Point(.55, 1), 93, 16, 105);
    private static readonly Brush LiquidLight = GlassLight(new Point(.12, 1), 21, 0, 12);

    internal bool LoginOfferGlass => GlassActive && !fullScreen && !little && !Transient && !SystemParameters.HighContrast;
    internal Brush LoginOfferEdge => Prefs.GlassStyle == GlassStyle.Liquid ? LiquidEdge : FrostedEdge;

    private static Brush GlassLight(Point end, byte top, byte middle, byte bottom)
    {
        static Color White(byte alpha) => Color.FromArgb(alpha, 255, 255, 255);
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0), EndPoint = end,
            GradientStops =
            {
                new(White(top), 0), new(White(middle), .16),
                new(White(middle), .86), new(White(bottom), 1)
            }
        };
        brush.Freeze();
        return brush;
    }

    internal void RefreshGlassAppearance()
    {
        if (!GlassActive || glassSurface is not { Background: { } tint } surface) return;
        if (glassShade != null) glassShade.Opacity = Prefs.GlassDark;
        tint.Opacity = (1 - Prefs.GlassClear) * .31;
        // Slider changes update only the brushes. In particular don't churn
        // the grain bitmap or rebuild a full-window visual on every tick.
        if (surface.Children.Count == 0)
        {
            surface.Children.Add(new Border
            {
                Background = new ImageBrush(Grain.Value)
                {
                    TileMode = TileMode.Tile, ViewportUnits = BrushMappingMode.Absolute,
                    Viewport = new Rect(0, 0, 64, 64)
                }
            });
            var liquid = Prefs.GlassStyle == GlassStyle.Liquid;
            surface.Children.Add(new Border
            {
                Background = liquid ? LiquidLight : null,
                BorderBrush = liquid ? LiquidEdge : FrostedEdge,
                BorderThickness = new Thickness(1 / VisualTreeHelper.GetDpi(this).DpiScaleX)
            });
        }
        var grain = (Border)surface.Children[0];
        grain.Background.Opacity = Prefs.GlassGrain * .113;
        grain.Visibility = Prefs.GlassGrain > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // Window accent uses an ABGR base tint.
    [StructLayout(LayoutKind.Sequential)]
    private struct AccentPolicy
    {
        public int State, Flags;
        public uint Color;
        public int Animation;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeData
    {
        public int Attribute;
        public IntPtr Data;
        public nuint Size;
    }

    [DllImport("user32.dll", EntryPoint = "SetWindowCompositionAttribute")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetAccent(IntPtr handle, ref AttributeData attribute);

    private static bool SetBlur(IntPtr handle, bool on, bool dark, GlassStyle style, bool composed = false)
    {
        const int TransparentGradient = 2, AcrylicBlurBehind = 4, UseGradientColor = 2;
        // The compositor supplies the blur. Keep the client clear with a
        // nonzero alpha and explicitly request our gradient, or DWM can
        // substitute an opaque system accent on maximize and restore.
        var alpha = composed ? 0x01000000u : style == GlassStyle.Liquid ? 0x06000000u : 0x33000000u;
        var accent = new AccentPolicy
        {
            State = !on ? 0 : composed ? TransparentGradient : AcrylicBlurBehind,
            Flags = composed ? UseGradientColor : 0,
            Color = alpha | (dark ? 0x101010u : 0xFFFFFFu)
        };
        var size = Marshal.SizeOf<AccentPolicy>();
        var memory = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(accent, memory, false);
            var data = new AttributeData { Attribute = 19, Data = memory, Size = (nuint)size };
            return SetAccent(handle, ref data);
        }
        catch (EntryPointNotFoundException) { return false; }
        finally { Marshal.FreeHGlobal(memory); }
    }

    [DllImport("dwmapi.dll", EntryPoint = "DwmSetWindowAttribute")]
    private static extern int SetBackdropAttribute(IntPtr handle, int attribute, ref int value, int size);

    [StructLayout(LayoutKind.Sequential)]
    private struct GlassMargins(int horizontal, int vertical)
    {
        public int Left = horizontal, Right = horizontal, Top = vertical, Bottom = vertical;
    }

    private static void SetNativeGlassMargins(IntPtr handle, int horizontal, int vertical)
    {
        var margins = new GlassMargins(horizontal, vertical);
        _ = DwmExtendFrameIntoClientArea(handle, ref margins);
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr handle, ref GlassMargins margins);
}

internal sealed partial class TabPage
{
    internal FrameworkElement? OpaqueGlassView =>
        !disposed && control.DefaultBackgroundColor.A == 255 && Source is { Scheme: "http" or "https" } ? control : null;

    internal void RefreshGlassCanvas()
    {
        if (disposed || Core == null) return;
        UpdateWebCanvas();
        RefreshDusk();
    }
}
