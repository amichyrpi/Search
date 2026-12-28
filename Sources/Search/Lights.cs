using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Windows.Interop;
using System.Windows.Documents;
using System.Windows.Media.Animation;
using System.Windows.Shell;

namespace Search.Windows;

internal sealed partial class BrowserWindow
{
    private CaptionButton? pressedCaption;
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
    private const int ClientMouseMove = 0x0200;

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
        group.Add(fullScreen || restore ? CaptionAction.Restore : CaptionAction.Maximize,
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
        // DWM fixes its own caption group in the top corner. Return the native
        // non-client roles at Search's actual positions, including a vertical rail.
        if (message is CancelMode or CaptureChanged)
        {
            pressedCaption?.SetNativeState(false);
            pressedCaption = null;
        }
        if (pressedCaption is { } pressed && message is ClientMouseMove or LeftButtonUp or NcLeftButtonUp)
        {
            var point = CaptionPoint(coordinates);
            if (message is ClientMouseMove or LeftButtonUp && GetClientScreenOrigin(window, out var origin))
                point.Offset(origin.X, origin.Y);
            var inside = !fullScreen && pressed.Parent == lights && CaptionContains(pressed, point);
            if (message == ClientMouseMove)
            {
                pressed.SetNativeState(inside, inside);
                return 0;
            }
            pressedCaption = null;
            if (GetCapture() == window) _ = ReleaseCapture();
            pressed.SetNativeState(false);
            handled = true;
            if (inside) pressed.InvokeCaption();
            return 0;
        }
        if (message == NcHitTest && IsPageCaption(CaptionPoint(coordinates)))
        {
            handled = true;
            return 2; // HTCAPTION gives Windows the drag, snap and double click.
        }
        if (fullScreen || lights is not { IsLoaded: true, IsVisible: true } group) return 0;
        if (message == NcHitTest)
        {
            var point = CaptionPoint(coordinates);
            if (!new Rect(group.RenderSize).Contains(group.PointFromScreen(point))) return 0;
            foreach (CaptionButton button in group.Children)
            {
                if (!CaptionContains(button, point)) continue;
                handled = true;
                return button.NativeHit;
            }
        }
        else if (message is NcLeftButtonDown or NcLeftButtonDoubleClick)
        {
            foreach (CaptionButton button in group.Children)
            {
                if (button.NativeHit != value || !CaptionContains(button, CaptionPoint(coordinates))) continue;
                // DefWindowProc would repaint at the original title-bar coordinates.
                // Keep capture until release and dispatch the same system command as UIA.
                handled = true;
                _ = SetCapture(window);
                pressedCaption = button;
                button.SetNativeState(true, true);
                return 0;
            }
        }
        else if (message is NcMouseMove or NcMouseLeave && pressedCaption == null)
        {
            foreach (CaptionButton button in group.Children)
            {
                var over = message == NcMouseMove && button.NativeHit == value;
                if (button.SetNativeState(over) && over)
                {
                    var track = new CaptionTrack { Size = Marshal.SizeOf<CaptionTrack>(), Flags = 0x12, Window = window };
                    _ = TrackMouseEvent(ref track); // TME_LEAVE | TME_NONCLIENT
                }
            }
        }
        return 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CaptionTrack
    {
        internal int Size, Flags;
        internal nint Window;
        internal uint HoverTime;
    }

    [DllImport("user32.dll")] private static extern bool TrackMouseEvent(ref CaptionTrack track);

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
    internal const double StandardWidth = 46;
    internal const double StandardHeight = 32;
    internal const double MinimumWidth = 30;
    internal const double VerticalBand = 112;

    // Retain full Windows spacing whenever possible. A titled column
    // shares one band with navigation and can shrink during a live drag.
    internal double Fit(double room)
    {
        if (Orientation == Orientation.Vertical) return 0;
        var width = Math.Clamp(Math.Floor(room / 3), MinimumWidth, StandardWidth);
        foreach (CaptionButton button in Children) button.Width = width;
        return width * Children.Count;
    }

    internal CaptionButtons(bool vertical)
    {
        Orientation = vertical ? Orientation.Vertical : Orientation.Horizontal;
        VerticalAlignment = VerticalAlignment.Center;
        HorizontalAlignment = vertical ? HorizontalAlignment.Center : HorizontalAlignment.Left;
    }

    internal CaptionButton Add(CaptionAction action, string title, Action run)
    {
        var button = new CaptionButton(action) { ToolTip = title };
        if (Orientation == Orientation.Vertical) button.Width = StandardHeight;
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
            if (!active) button.SetNativeState(false);
        }
    }

    internal void Turn(bool vertical)
    {
        var sign = vertical ? 1 : -1;
        for (var index = 0; index < Children.Count; index++)
        {
            var transform = new TranslateTransform();
            Children[index].RenderTransform = transform;
            Slide(TranslateTransform.XProperty, sign * index * ((CaptionButton)Children[index]).Width);
            Slide(TranslateTransform.YProperty, sign * (4 - index * StandardHeight));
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
    internal const double GlyphSize = 10;
    private static readonly FontFamily Symbols = new("Segoe Fluent Icons, Segoe MDL2 Assets");
    private static readonly DependencyProperty NativeHover = DependencyProperty.Register(
        "NativeHover", typeof(bool), typeof(CaptionButton), new PropertyMetadata(false));
    private static readonly DependencyProperty NativePressed = DependencyProperty.Register(
        "NativePressed", typeof(bool), typeof(CaptionButton), new PropertyMetadata(false));
    internal int NativeHit => Action switch
    {
        CaptionAction.Minimize => 8, // HTMINBUTTON
        CaptionAction.Close => 20,   // HTCLOSE
        _ => 9                       // HTMAXBUTTON, including Windows 11 Snap Layouts
    };
    private static readonly ControlTemplate Caption = MakeTemplate(false);
    private static readonly ControlTemplate CloseCaption = MakeTemplate(true);
    internal CaptionAction Action { get; }

    internal CaptionButton(CaptionAction action)
    {
        Action = action;
        Width = CaptionButtons.StandardWidth;
        Height = CaptionButtons.StandardHeight;
        Background = BorderBrush = Brushes.Transparent;
        Template = action == CaptionAction.Close ? CloseCaption : Caption;
        UseLayoutRounding = true;
        Content = new TextBlock
        {
            FontFamily = Symbols, FontSize = GlyphSize, FontWeight = FontWeights.Normal,
            IsHitTestVisible = false, FlowDirection = FlowDirection.LeftToRight,
            Text = action switch
            {
                CaptionAction.Minimize => "\uE921",
                CaptionAction.Maximize => "\uE922",
                CaptionAction.Restore => "\uE923",
                _ => "\uE8BB"
            }
        };
    }

    internal void InvokeCaption() => OnClick();

    internal bool SetNativeState(bool hover, bool pressed = false)
    {
        var changed = (bool)GetValue(NativeHover) != hover;
        if (changed) SetValue(NativeHover, hover);
        if ((bool)GetValue(NativePressed) != pressed) SetValue(NativePressed, pressed);
        return changed;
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
        foreach (var property in new[] { IsMouseOverProperty, NativeHover, IsPressedProperty, NativePressed })
        {
            var state = new Trigger { Property = property, Value = true };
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
            if (property == IsPressedProperty || property == NativePressed)
                state.Setters.Add(new Setter(OpacityProperty, .75, "Surface"));
            template.Triggers.Add(state);
        }
        var disabled = new Trigger { Property = IsEnabledProperty, Value = false };
        disabled.Setters.Add(new Setter(OpacityProperty, .36, "Surface"));
        template.Triggers.Add(disabled);
        return template;
    }
}
