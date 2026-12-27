using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Windows.Interop;
using System.Windows.Documents;
using System.Windows.Data;
using GlyphPath = System.Windows.Shapes.Path;
using System.Windows.Media.Animation;
using System.Windows.Shell;

namespace Search.Windows;

internal sealed partial class BrowserWindow
{
    private CaptionButton? maximizeButton;
    private CaptionButton? pressedMaximizeButton;
    private CaptionButtons? lights;
    private const int CancelMode = 0x001F;
    private const int NcHitTest = 0x0084;
    private const int NcMouseMove = 0x00A0;
    private const int NcLeftButtonDown = 0x00A1;
    private const int NcLeftButtonUp = 0x00A2;
    private const int NcLeftButtonDoubleClick = 0x00A3;
    private const int LeftButtonUp = 0x0202;
    private const int NcMouseLeave = 0x02A2;
    private const int CaptureChanged = 0x0215;
    private const int HitMaximize = 9;

    protected override void OnSourceInitialized(EventArgs args)
    {
        base.OnSourceInitialized(args);
        UpdateFoldCorners();
        if (PresentationSource.FromVisual(this) is HwndSource source)
        {
            source.AddHook(CaptionMessages);
            source.AddHook(SpaceMessages);
        }
        Activated += (_, _) => lights?.SetActive(true);
        Deactivated += (_, _) => lights?.SetActive(false);
    }

    private StackPanel MakeWindowControls(bool vertical)
    {
        if (fullScreen && !Prefs.LightsInFullScreen)
        {
            lights = null;
            return new StackPanel();
        }
        var previous = lights;
        var group = new CaptionButtons(vertical);
        lights = group;
        var minimize = group.Add(CaptionAction.Minimize, "Minimize", () => SystemCommands.MinimizeWindow(this));
        minimize.IsEnabled = !fullScreen;
        var restore = WindowState == WindowState.Maximized;
        maximizeButton = group.Add(fullScreen || restore ? CaptionAction.Restore : CaptionAction.Maximize,
            fullScreen ? "Exit full screen" : restore ? "Restore" : "Maximize", ToggleMaximize);
        group.Add(CaptionAction.Close, "Close", () => SystemCommands.CloseWindow(this));
        group.SetActive(IsActive);
        if (previous != null && previous.Orientation != group.Orientation &&
            !Prefs.InstantMotion && SystemParameters.ClientAreaAnimation && !top && !fullScreen)
            group.Turn(vertical);
        return group;
    }

    private void ToggleMaximize()
    {
        if (fullScreen) { ToggleFullScreen(); return; }
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }

    private IntPtr CaptionMessages(IntPtr window, int message, IntPtr value, IntPtr coordinates, ref bool handled)
    {
        if (message is CancelMode or CaptureChanged) pressedMaximizeButton = null;
        if (pressedMaximizeButton is { } pressed && message is LeftButtonUp or NcLeftButtonUp)
        {
            pressedMaximizeButton = null;
            if (GetCapture() == window) _ = ReleaseCapture();
            handled = true;
            var point = CaptionPoint(coordinates);
            if (message == LeftButtonUp)
            {
                if (!GetClientScreenOrigin(window, out var origin)) return IntPtr.Zero;
                point.Offset(origin.X, origin.Y);
            }
            if (!fullScreen && pressed == maximizeButton && CaptionContains(pressed, point)) ToggleMaximize();
            return IntPtr.Zero;
        }
        if (maximizeButton is not { IsLoaded: true, IsVisible: true, IsEnabled: true } button || fullScreen ||
            !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            return IntPtr.Zero;
        if (value == HitMaximize && message is NcLeftButtonDown or NcLeftButtonDoubleClick)
        {
            // Snap needs a native hit result. Track the click ourselves so Windows
            // never tries to press or draw a system caption button for this hit.
            pressedMaximizeButton = button;
            _ = SetCapture(window);
            handled = true;
            return IntPtr.Zero;
        }
        if (message == NcHitTest && CaptionContains(button, CaptionPoint(coordinates)))
        {
            handled = true;
            return new IntPtr(HitMaximize);
        }
        // The native Snap hit bypasses WPF mouse tracking.
        if (message is NcMouseMove or NcMouseLeave)
            button.SetSnapHover(message == NcMouseMove && value.ToInt64() == HitMaximize);
        return IntPtr.Zero;
    }

    private static bool CaptionContains(CaptionButton button, Point screen)
    {
        if (!button.IsLoaded || !button.IsVisible || !button.IsEnabled) return false;
        var point = button.PointFromScreen(screen);
        return new Rect(button.RenderSize).Contains(point);
    }

    private static Point CaptionPoint(nint coordinates) =>
        new((short)coordinates.ToInt64(), (short)(coordinates.ToInt64() >> 16));

    [DllImport("user32.dll")] private static extern nint SetCapture(nint window);
    [DllImport("user32.dll")] private static extern nint GetCapture();
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ReleaseCapture();
}

internal enum CaptionAction { Minimize, Maximize, Restore, Close }

internal sealed class CaptionButtons : StackPanel
{
    internal const double Spacing = 23;

    internal CaptionButtons(bool vertical)
    {
        Orientation = vertical ? Orientation.Vertical : Orientation.Horizontal;
        VerticalAlignment = VerticalAlignment.Center;
        HorizontalAlignment = vertical ? HorizontalAlignment.Center : HorizontalAlignment.Left;
    }

    internal CaptionButton Add(CaptionAction action, string title, Action run)
    {
        var button = new CaptionButton(action) { ToolTip = title };
        button.Click += (_, _) => run();
        WindowChrome.SetIsHitTestVisibleInChrome(button, true);
        AutomationProperties.SetName(button, title);
        Children.Add(button);
        return button;
    }

    internal void SetActive(bool active)
    {
        foreach (CaptionButton button in Children)
        {
            Design.Use(button, Control.ForegroundProperty, active ? "Muted" : "Faint");
            if (!active) button.SetSnapHover(false);
        }
    }

    internal void Turn(bool vertical)
    {
        var sign = vertical ? 1 : -1;
        for (var index = 0; index < Children.Count; index++)
        {
            var transform = new TranslateTransform();
            Children[index].RenderTransform = transform;
            Slide(TranslateTransform.XProperty, sign * index * Spacing);
            Slide(TranslateTransform.YProperty, sign * (4 - index * Spacing));
            void Slide(DependencyProperty property, double from) =>
                transform.BeginAnimation(property, new DoubleAnimation(from, 0,
                    TimeSpan.FromMilliseconds(vertical ? 220 : 260))
                    {
                        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                        FillBehavior = FillBehavior.Stop
                    });
        }
    }
}

internal sealed class CaptionButton : Button
{
    internal const double GlyphSize = 11;
    private static readonly Geometry MinimizeMark = Geometry.Parse("M .5,5.5 H 10.5");
    private static readonly Geometry MaximizeMark = Geometry.Parse("M 1.5,1.5 H 9.5 V 9.5 H 1.5 Z");
    private static readonly Geometry RestoreMark = Geometry.Parse("M 1.5,3.5 H 7.5 V 9.5 H 1.5 Z M 3.5,2.5 V 1.5 H 9.5 V 7.5 H 8.5");
    private static readonly Geometry CloseMark = Geometry.Parse("M 1,1 L 10,10 M 10,1 L 1,10");
    private static readonly ControlTemplate Caption = MakeTemplate(false);
    private static readonly ControlTemplate CloseCaption = MakeTemplate(true);
    private bool snapHovered;
    internal CaptionAction Action { get; }

    internal CaptionButton(CaptionAction action)
    {
        Action = action;
        Width = Height = CaptionButtons.Spacing;
        Background = BorderBrush = Brushes.Transparent;
        Template = action == CaptionAction.Close ? CloseCaption : Caption;
        UseLayoutRounding = true;
        var glyph = new GlyphPath
        {
            Width = GlyphSize, Height = GlyphSize, StrokeThickness = 1, Stretch = Stretch.None,
            SnapsToDevicePixels = true, IsHitTestVisible = false,
            Data = action switch
            {
                CaptionAction.Minimize => MinimizeMark,
                CaptionAction.Maximize => MaximizeMark,
                CaptionAction.Restore => RestoreMark,
                _ => CloseMark
            }
        };
        // Inherit the caption paint, including the close button's white hover glyph.
        glyph.SetBinding(GlyphPath.StrokeProperty, new Binding
        {
            RelativeSource = RelativeSource.Self,
            Path = new PropertyPath("(0)", TextElement.ForegroundProperty)
        });
        Content = glyph;
    }

    internal void SetSnapHover(bool hovered)
    {
        if (snapHovered == hovered) return;
        snapHovered = hovered;
        if (hovered) Design.Use(this, BackgroundProperty, "Hover");
        else Background = Brushes.Transparent;
    }

    private static ControlTemplate MakeTemplate(bool close)
    {
        var surface = new FrameworkElementFactory(typeof(Border), "Surface");
        surface.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(BackgroundProperty));
        var glyph = new FrameworkElementFactory(typeof(ContentPresenter));
        glyph.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        glyph.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        surface.AppendChild(glyph);
        var template = new ControlTemplate(typeof(CaptionButton)) { VisualTree = surface };
        var hover = new Trigger { Property = IsMouseOverProperty, Value = true };
        var press = new Trigger { Property = IsPressedProperty, Value = true };
        foreach (var state in new[] { hover, press })
        {
            if (close && !SystemParameters.HighContrast)
            {
                state.Setters.Add(new Setter(Border.BackgroundProperty,
                    new SolidColorBrush(Color.FromRgb(196, 43, 28)), "Surface"));
                state.Setters.Add(new Setter(TextElement.ForegroundProperty, Brushes.White, "Surface"));
            }
            else
            {
                state.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension("Hover"), "Surface"));
                state.Setters.Add(new Setter(TextElement.ForegroundProperty, new DynamicResourceExtension("Ink"), "Surface"));
            }
        }
        press.Setters.Add(new Setter(OpacityProperty, .75, "Surface"));
        var disabled = new Trigger { Property = IsEnabledProperty, Value = false };
        disabled.Setters.Add(new Setter(OpacityProperty, .36, "Surface"));
        template.Triggers.Add(hover);
        template.Triggers.Add(press);
        template.Triggers.Add(disabled);
        return template;
    }
}
