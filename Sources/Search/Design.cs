using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace Search.Windows;

// Give dynamic panels a named boundary in the automation tree. Inserting a
// panel reports one group change, and clients can still query all its children.
internal sealed class PanelGroupPeer(FrameworkElement panel) : FrameworkElementAutomationPeer(panel)
{
    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Group;
    protected override string GetClassNameCore() => Owner.GetType().Name;
}

// Match SwiftUI's Capsule even when the content, font or display scale changes.
// A fixed large WPF radius gets clamped independently on each axis, forming an oval.
internal class CapsuleBorder : Border
{
    protected override void OnRender(DrawingContext drawing)
    {
        // Compute the arc at paint time. Changing Border.CornerRadius during
        // arrange invalidates measure and can leave the previous size on screen.
        var bounds = new Rect(RenderSize);
        var stroke = BorderThickness.Left;
        Pen? pen = null;
        if (stroke > 0 && BorderBrush != null)
        {
            pen = new Pen(BorderBrush, stroke);
            bounds.Inflate(-stroke / 2, -stroke / 2);
        }
        if (bounds.IsEmpty) return;
        var radius = Math.Min(bounds.Width, bounds.Height) / 2;
        drawing.DrawRoundedRectangle(Background, pen, bounds, radius, radius);
    }
}

internal static class Design
{
    internal static readonly double IconColumn = Metrics.iconColumn;
    internal const double CardGap = 8;
    internal const double CardRadius = 9.5;
    internal const double WindowRadius = CardRadius + CardGap;
    internal static readonly FontFamily SmallText = ChromeFonts.Text;
    internal static readonly FontFamily DisplayText = ChromeFonts.Display;
    internal static readonly FontFamily Symbols = new("Segoe MDL2 Assets");
    internal static readonly Lazy<ControlTemplate> NavigationButton = new(() => ButtonTemplate(false, dimDisabled: false));
    private static readonly Lazy<ControlTemplate> StandardButton = new(() => ButtonTemplate(false));
    private static readonly Lazy<ControlTemplate> CloseButton = new(() => ButtonTemplate(true));

    // Avoid a registry open per glyph, tile and hover animation. Invalidate
    // before the windows refresh their resources on a Windows theme change.
    private static bool? systemDark;
    internal static void InvalidateSystemLook() => systemDark = null;
    internal static bool IsDark(Look look) => look == Look.Dark || look == Look.System &&
        (systemDark ??= Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
            "AppsUseLightTheme", 1) is 0);

    private static readonly Lazy<ResourceDictionary> Templates = new(() =>
        (ResourceDictionary)Application.LoadComponent(new Uri("/Search;component/ChromeTemplates.xaml", UriKind.Relative)));

    internal static ControlTemplate Template(string key) => (ControlTemplate)Templates.Value[key];

    // The neutral, unthemed dark surfaces in the reference captures are sRGB
    // 25 and 16. Rounding the AppKit white components directly gave 28 and 19.
    internal const byte DarkGround = 0x19;
    internal const byte DarkFrame = 0x10;
    internal const byte DarkInk = 0xec;
    internal const byte DarkWash = 0x2c;
    internal static System.Drawing.Color WebBackground(Look look)
    {
        if (SystemParameters.HighContrast)
        {
            var color = SystemColors.WindowColor;
            return System.Drawing.Color.FromArgb(color.R, color.G, color.B);
        }
        return IsDark(look)
            ? System.Drawing.Color.FromArgb(DarkGround, DarkGround, DarkGround)
            : System.Drawing.Color.White;
    }

    internal static void Apply(FrameworkElement scope, Look look)
    {
        if (scope is Window window)
        {
            window.FontFamily = SmallText;
            TextOptions.SetTextFormattingMode(window, TextFormattingMode.Ideal);
            TextOptions.SetTextRenderingMode(window, SystemParameters.HighContrast
                ? TextRenderingMode.Auto : TextRenderingMode.Grayscale);
        }
        var dark = IsDark(look);
        Set("Ground", 0xff, DarkGround);
        Set("Frame", 0xf4, DarkFrame);
        Set("Ink", 0x17, DarkInk);
        Set("AddressHint", 0x68, 0xa2);
        Set("Muted", 0x8c, 0x94);
        Set("Faint", 0xd4, 0x52);
        Set("Hairline", 0xe8, 0x31);
        Set("FieldEdge", 0xe8, 0x2a);
        // The one-pixel stage stroke blends at 8% opacity over the page.
        // On the unthemed dark card this renders as #262626 at 1x.
        Set("PageEdgeInk", 0x17, 0xbc);
        Set("Wash", 0xef, DarkWash);
        Set("Hover", 0xf6, 0x25);
        Set("Tile", 0xee, 0x22);

        void Set(string key, byte light, byte dim)
        {
            var value = dark ? dim : light;
            var brush = new SolidColorBrush(Color.FromRgb(value, value, value));
            brush.Freeze();
            scope.Resources[key] = brush;
        }
        if (!SystemParameters.HighContrast)
            return;
        scope.Resources["Ground"] = SystemColors.WindowBrush;
        scope.Resources["Frame"] = SystemColors.WindowBrush;
        scope.Resources["Ink"] = SystemColors.WindowTextBrush;
        scope.Resources["AddressHint"] = SystemColors.WindowTextBrush;
        scope.Resources["Muted"] = SystemColors.WindowTextBrush;
        scope.Resources["Faint"] = SystemColors.WindowTextBrush;
        scope.Resources["Hairline"] = scope.Resources["FieldEdge"] = scope.Resources["PageEdgeInk"] = SystemColors.WindowTextBrush;
        scope.Resources["Wash"] = SystemColors.ControlBrush;
        scope.Resources["Hover"] = SystemColors.ControlBrush;
        scope.Resources["Tile"] = SystemColors.ControlBrush;
    }

    internal static void Use(FrameworkElement element, DependencyProperty property, string brush)
        => element.SetResourceReference(property, brush);

    internal static TextBlock Text(string text, string brush = "Ink", double size = 13)
    {
        var label = new TextBlock { Text = text, FontFamily = size >= 20 ? DisplayText : SmallText,
            FontSize = size, VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis };
        Use(label, TextBlock.ForegroundProperty, brush);
        return label;
    }

    internal static TextBlock Icon(string glyph, string brush = "Muted", double size = 12)
    {
        var text = Text(glyph, brush, size);
        text.FontFamily = Symbols;
        text.HorizontalAlignment = HorizontalAlignment.Center;
        return text;
    }

    internal static Button Button(object content, string label, Action click, string? fill = null, bool close = false)
    {
        var button = new Button
        {
            FontFamily = SmallText, Content = content, MinHeight = 28, Padding = new Thickness(8, 2, 8, 2),
            BorderThickness = new Thickness(0), Background = Brushes.Transparent, BorderBrush = Brushes.Transparent,
            HorizontalContentAlignment = HorizontalAlignment.Center, ToolTip = label,
            Template = (close ? CloseButton : StandardButton).Value, Tag = new CornerRadius(8)
        };
        AutomationProperties.SetName(button, label);
        if (fill is not null) Use(button, Control.BackgroundProperty, fill);
        Use(button, Control.ForegroundProperty, "Ink");
        // A tab can hold its own close, speaker and blocked-popup buttons.
        // WPF bubbles their clicks through the row, which must not pick the tab as well.
        button.Click += (_, args) => { if (ReferenceEquals(args.OriginalSource, button)) click(); };
        return button;
    }

    internal static readonly Lazy<ControlTemplate> SidebarRow = new(() => ButtonTemplate(false, "RowHover", sidebar: true));
    internal static readonly Lazy<ControlTemplate> SidebarPin = new(() => ButtonTemplate(false, "PinHover", sidebar: true));
    internal static readonly Lazy<ControlTemplate> SidebarSelection = new(() => ButtonTemplate(false, null, sidebar: true));

    private static readonly Lazy<ControlTemplate> ActionTemplate = new(() => ButtonTemplate(false, sidebar: true, capsule: true));
    private static readonly Lazy<ControlTemplate> PrimaryTemplate = new(() => ButtonTemplate(false, null, sidebar: true, capsule: true));
    private static readonly Lazy<ControlTemplate> QuickIconTemplate = new(() => ButtonTemplate(false, "Wash", sidebar: true, capsule: true));

    // Settings.Pill is the compact outlined action used throughout Search.
    // The larger Welcome controls have their own typography and focus treatment.
    internal static Button ActionPill(string title, string name, Action click, bool filled = false)
    {
        var button = Button(Text(title), name, click);
        StyleActionPill(button, filled);
        return button;
    }

    internal static void StyleActionPill(Button button, bool filled = false)
    {
        button.Template = (filled ? PrimaryTemplate : ActionTemplate).Value;
        button.MinHeight = 0;
        button.Padding = new Thickness(10, 5, 10, 5);
        button.FontSize = 11.5;
        Use(button, Control.BackgroundProperty, filled ? "Ink" : "Ground");
        Use(button, Control.ForegroundProperty, filled ? "Ground" : "Ink");
        if (filled) button.BorderBrush = Brushes.Transparent;
        else Use(button, Control.BorderBrushProperty, "Hairline");
        if (button.Content is TextBlock label)
        {
            label.FontSize = 11.5;
            if (filled) Use(label, TextBlock.ForegroundProperty, "Ground");
        }
    }

    // A library tab is closed by its tab. Only a separate card has a door.
    internal static void LibraryHeader(DockPanel panel, string title, Action? back = null)
    {
        var header = new DockPanel
        {
            Margin = back == null ? new Thickness(22, 44, 22, 20) : new Thickness(22, 18, 22, 14)
        };
        if (back != null)
        {
            var close = Quick(global::Search.Windows.Symbols.Draw("xmark", "Muted", 11), "Close panel", back, icon: true);
            DockPanel.SetDock(close, Dock.Right);
            header.Children.Add(close);
        }
        var label = Text(title, "Ink", back == null ? 22 : 17);
        label.FontWeight = FontWeights.SemiBold;
        header.Children.Add(label);
        DockPanel.SetDock(header, Dock.Top);
        panel.Children.Add(header);
    }

    internal static Button Quick(object content, string name, Action click, bool icon = false)
    {
        var button = Button(content, name, click, icon ? null : "Wash");
        button.Template = (icon ? QuickIconTemplate : ActionTemplate).Value;
        button.MinHeight = 0;
        button.FontSize = 11.5;
        button.Padding = icon ? new Thickness(0) : new Thickness(8, 4, 8, 4);
        if (icon) { button.Width = 24; button.Height = 22; }
        return button;
    }

    internal static Button Pill(string title, Action run, bool filled = false)
    {
        var label = Text(title, filled ? "Ground" : "Ink");
        label.FontFamily = SmallText;
        label.TextWrapping = TextWrapping.Wrap;
        label.TextTrimming = TextTrimming.None;
        label.FontWeight = FontWeights.Medium;
        var button = Button(label, title, run, filled ? "Ink" : "Wash");
        button.HorizontalAlignment = HorizontalAlignment.Left;
        button.Padding = new Thickness(16, 0, 16, 0);
        button.Height = 34;
        button.Tag = new CornerRadius(button.Height / 2);
        button.SetResourceReference(FrameworkElement.FocusVisualStyleProperty, SystemParameters.FocusVisualStyleKey);
        button.Template = (filled ? FilledPill : QuietPill).Value;
        return button;
    }

    internal static readonly Lazy<ControlTemplate> FilledPill = new(() => ButtonTemplate(false, null, sidebar: true, pill: true));
    internal static readonly Lazy<ControlTemplate> QuietPill = new(() => ButtonTemplate(false, "Hover", sidebar: true, pill: true));

    private static readonly DependencyProperty HighlightProperty = DependencyProperty.RegisterAttached(
        "Highlight", typeof(double), typeof(Design), new PropertyMetadata(0d, (sender, args) =>
        {
            var wash = (Border)sender;
            var from = wash.Opacity;
            wash.Opacity = (double)args.NewValue;
            wash.BeginAnimation(UIElement.OpacityProperty, wash.IsVisible && MotionAllowed && !SystemParameters.HighContrast
                ? AddressMotion.Tween(from, (double)args.NewValue) : null);
        }));

    internal static ControlTemplate ButtonTemplate(bool close, string? hoverKey = "Hover", bool sidebar = false,
        bool pill = false, bool capsule = false, bool dimDisabled = true, bool hoverWash = true, bool pressWash = true)
    {
        FrameworkElementFactory Shape(string name, bool lens = false)
        {
            var part = new FrameworkElementFactory(capsule ? typeof(CapsuleBorder) : lens ? typeof(LensBorder) : typeof(Border), name);
            if (!capsule)
                part.SetValue(Border.CornerRadiusProperty, new TemplateBindingExtension(FrameworkElement.TagProperty));
            return part;
        }

        var border = Shape("Surface", lens: sidebar && hoverKey == null);
        border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        // Draw the edge over the fill. A transparent WPF border otherwise takes
        // a point from every side, opening six-point seams between four-point tiles.
        var edge = sidebar ? Shape("Edge") : border;
        edge.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        edge.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Control.BorderBrushProperty));
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter), "Label");
        presenter.SetValue(FrameworkElement.MarginProperty, new TemplateBindingExtension(Control.PaddingProperty));
        presenter.SetValue(FrameworkElement.HorizontalAlignmentProperty, new TemplateBindingExtension(Control.HorizontalContentAlignmentProperty));
        presenter.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        var root = sidebar ? new FrameworkElementFactory(typeof(Grid)) : border;
        var layers = sidebar ? root : new FrameworkElementFactory(typeof(Grid));
        if (sidebar)
        {
            // The selected background moves independently of the row hit area.
            root.SetValue(Panel.BackgroundProperty, Brushes.Transparent);
            border.SetValue(UIElement.IsHitTestVisibleProperty, false);
            edge.SetValue(UIElement.IsHitTestVisibleProperty, false);
            layers.AppendChild(border);
        }
        else border.AppendChild(layers);

        var template = new ControlTemplate(typeof(Button)) { VisualTree = root };
        if (hoverWash || pressWash)
        {
            var wash = Shape("HoverFill");
            wash.SetValue(UIElement.IsHitTestVisibleProperty, false);
            wash.SetValue(UIElement.OpacityProperty, 0d);
            if (close) wash.SetValue(Border.BackgroundProperty, Brushes.IndianRed);
            else wash.SetResourceReference(Border.BackgroundProperty, hoverKey ?? "Ground");
            layers.AppendChild(wash);
        }
        if (sidebar) layers.AppendChild(edge);
        layers.AppendChild(presenter);

        // Animate a separate wash to preserve dynamic brushes (including image
        // brushes on pins), without resizing or replacing the content.
        if (hoverWash)
        {
            var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hover.Setters.Add(new Setter(HighlightProperty, hoverKey == null ? .10 : 1d, "HoverFill"));
            template.Triggers.Add(hover);
        }
        if (pressWash)
        {
            var press = new Trigger { Property = ButtonBase.IsPressedProperty, Value = true };
            press.Setters.Add(new Setter(HighlightProperty, .68, "HoverFill"));
            press.Setters.Add(new Setter(UIElement.OpacityProperty, .72, "Label"));
            template.Triggers.Add(press);
        }
        // WPF's focus adorner follows keyboard navigation. IsKeyboardFocused
        // is also true after a mouse click and leaves a rim on the last button.
        if (!dimDisabled) return template;
        var disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
        disabled.Setters.Add(capsule
            ? new Setter(UIElement.OpacityProperty, .45)
            : new Setter(UIElement.OpacityProperty, pill ? .55 : .45, "Surface"));
        template.Triggers.Add(disabled);
        return template;
    }

    // Keep WPF's text host (caret, composition, selection and scrolling) but
    // remove the square system border and its blue hover/focus overlays.
    private static readonly Lazy<ControlTemplate> Field = new(() =>
        Template("Field"));

    // WPF's text host adds a two-DIP inset. Leave room for the Windows
    // caret width even while the caret blinks off, so hints stay still.
    internal static double PlaceholderInset => 2 + SystemParameters.CaretWidth + 3;

    internal static TextBlock Placeholder(TextBox field, string text, string brush = "Muted", double? trailing = null)
    {
        var label = Text(text, brush);
        label.IsHitTestVisible = false;
        label.Margin = new Thickness(field.BorderThickness.Left + field.Padding.Left + PlaceholderInset, 0,
            trailing ?? field.BorderThickness.Right + field.Padding.Right, 0);
        label.SetBinding(TextBlock.FontSizeProperty, new Binding(nameof(Control.FontSize)) { Source = field });
        void Update() => label.Visibility = field.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        field.TextChanged += (_, _) => Update();
        Update();
        return label;
    }

    internal static TextBox Entry(string label, string value = "")
    {
        var box = new TextBox
        {
            Text = value, MinHeight = 28, Padding = new Thickness(7, 4, 7, 4),
            BorderThickness = new Thickness(1), FontSize = 13
        };
        StyleEntry(box);
        if (Application.Current is App app)
            box.SetBinding(TextBox.InputScopeProperty, app.TypingControls.Bind(nameof(Typing.FieldScope)));
        AutomationProperties.SetName(box, label);
        return box;
    }

    internal static void StyleEntry(TextBox box)
    {
        if (!SystemParameters.HighContrast) box.Template = Field.Value;
        box.FontFamily = SmallText;
        box.VerticalContentAlignment = VerticalAlignment.Center;
        Use(box, Control.ForegroundProperty, "Ink");
        Use(box, Control.BackgroundProperty, "Ground");
        Use(box, Control.BorderBrushProperty, "Hairline");
        Use(box, TextBox.CaretBrushProperty, "Ink");
    }

    // Keep an interrupted slide continuous even during rapid keyboard repeats.
    // The base value is always the destination, even if an animation is interrupted.
    internal static void Slide(TranslateTransform offset, DependencyProperty axis, double destination,
        bool glide = false, bool animate = true, int? maxDurationMs = null)
    {
        var from = (double)offset.GetValue(axis);
        offset.BeginAnimation(axis, null);
        offset.SetValue(axis, destination);
        if (animate && Settle(from, destination, glide) is { } motion)
        {
            if (maxDurationMs is int limit && motion.Duration.TimeSpan.TotalMilliseconds > limit)
                motion.Duration = TimeSpan.FromMilliseconds(limit);
            offset.BeginAnimation(axis, motion);
        }
    }

    internal static bool MotionAllowed => SystemParameters.ClientAreaAnimation &&
        Application.Current is not App { Prefs.InstantMotion: true };

    internal static DoubleAnimation? Settle(double from, double destination, bool glide = false, bool? energySaver = null, bool liquid = false)
    {
        if (Math.Abs(destination - from) < .01 || !MotionAllowed) return null;
        // An unplugged laptop can still run at full power. Read the actual
        // saver flag at the start of each transition, just as idle sleep does.
        if (Application.Current is App { Prefs.SavePower: true } && (energySaver ?? SleepResources.Saving))
        {
            return new DoubleAnimation(from, destination, TimeSpan.FromSeconds(.16))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }, FillBehavior = FillBehavior.Stop
            };
        }
        return new DoubleAnimation(from, destination, TimeSpan.FromSeconds(.5))
        {
            EasingFunction = liquid ? LensSpring : glide ? GlideSpring : SettleSpring,
            FillBehavior = FillBehavior.Stop
        };
    }

    // Evaluate the spring at the actual frame time. Sharing immutable curves
    // avoids allocating and cloning 61 WPF keyframes for every animated axis.
    private static readonly SpringEase SettleSpring = new(.30, .86);
    private static readonly SpringEase GlideSpring = new(.34, .82);
    private static readonly SpringEase LensSpring = new(Math.Tau / Math.Sqrt(320), 27 / (2 * Math.Sqrt(320)));
    internal static readonly SpringEase ClampedSpring = new(.30, .86, clamp: true);

    internal sealed class SpringEase(double response, double damping, double duration = .5, bool clamp = false) : IEasingFunction
    {
        private readonly double decay = damping * Math.Tau / response;
        private readonly double frequency = Math.Tau / response * Math.Sqrt(1 - damping * damping);

        public double Ease(double normalizedTime)
        {
            if (normalizedTime >= 1) return 1;
            var t = normalizedTime * duration;
            var (sin, cos) = Math.SinCos(frequency * t);
            var value = 1 - Math.Exp(-decay * t) * (cos + decay / frequency * sin);
            return clamp ? Math.Clamp(value, 0, 1) : value;
        }
    }

    internal static Border Segmented(string name, string first, string second, bool useSecond, Action<bool> choose) =>
        Segmented(name, [first, second], useSecond ? 1 : 0, index => choose(index == 1));

    internal static Border Segmented(string name, IReadOnlyList<string> options, int selected, Action<int> choose, int? slideFrom = null)
    {
        var offset = new TranslateTransform();
        var chosen = new Border
        {
            IsHitTestVisible = false, CornerRadius = new CornerRadius(7), HorizontalAlignment = HorizontalAlignment.Left,
            RenderTransform = offset, Width = 0, Effect = SystemParameters.HighContrast ? null :
                new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 3, ShadowDepth = 1, Direction = 270, Opacity = .08 }
        };
        Use(chosen, Border.BackgroundProperty, "Ground");
        var choices = new StackPanel { Orientation = Orientation.Horizontal };
        var body = new Grid();
        body.Children.Add(chosen);
        body.Children.Add(choices);
        var track = new Border { Child = body, CornerRadius = new CornerRadius(9), Padding = new Thickness(2) };
        AutomationProperties.SetName(track, name);
        Use(track, Border.BackgroundProperty, "Wash");
        for (var i = 0; i < options.Count; i++)
        {
            var index = i;
            var option = Option(options[i], i);
            if (i > 0) option.Margin = new Thickness(2, 0, 0, 0);
            choices.Children.Add(option);
            option.Checked += (_, _) => Select(index);
        }
        choices.SizeChanged += (_, _) => Place(false);
        return track;

        RadioButton Option(string title, int value)
        {
            var label = Text(title, value == selected ? "Ink" : "Muted", 11.5);
            label.FontFamily = SmallText;
            label.LineHeight = 14;
            label.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
            label.TextAlignment = TextAlignment.Center;
            // Reserve the selected weight so the strip stays still during the slide.
            label.FontWeight = FontWeights.Medium;
            label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            label.MinWidth = Math.Ceiling(label.DesiredSize.Width) + 2;
            label.FontWeight = value == selected ? FontWeights.Medium : FontWeights.Regular;
            var button = new RadioButton
            {
                Content = label, IsChecked = value == selected,
                Template = SegmentTemplate.Value
            };
            AutomationProperties.SetName(button, title);
            return button;
        }

        void Select(int value)
        {
            if (value == selected) return;
            selected = value;
            Place(true);
            choose(value);
        }

        void Place(bool animate)
        {
            var current = (RadioButton)choices.Children[selected];
            if (current.ActualWidth <= 0) return;
            foreach (var button in choices.Children.OfType<RadioButton>())
            {
                var label = (TextBlock)button.Content;
                Use(label, TextBlock.ForegroundProperty, button == current ? "Ink" : "Muted");
                label.FontWeight = button == current ? FontWeights.Medium : FontWeights.Regular;
            }
            var width = chosen.Width;
            if (slideFrom is int index && index != selected && (uint)index < choices.Children.Count)
            {
                var previous = (RadioButton)choices.Children[index];
                width = previous.ActualWidth;
                offset.X = previous.TranslatePoint(new Point(), choices).X;
                animate = true;
            }
            slideFrom = null;
            chosen.Width = current.ActualWidth;
            chosen.BeginAnimation(FrameworkElement.WidthProperty, animate ? Settle(width, current.ActualWidth) : null);
            Slide(offset, TranslateTransform.XProperty, current.TranslatePoint(new Point(), choices).X, animate: animate);
        }
    }

    internal static CheckBox Tick(string title, bool on, double size = 12)
    {
        var label = Text(title, "Ink", size);
        label.Margin = new Thickness(7, 0, 0, 0);
        var mark = Text("✓", "Ground", 10);
        mark.FontWeight = FontWeights.Bold;
        mark.HorizontalAlignment = HorizontalAlignment.Center;
        var face = new Border
        {
            Width = 14, Height = 14, CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1), Child = mark
        };
        var line = new StackPanel { Orientation = Orientation.Horizontal, Children = { face, label } };
        var check = new ActionCheckBox
        {
            Content = line, IsChecked = on, VerticalAlignment = VerticalAlignment.Center,
            Template = CheckTemplate.Value
        };
        AutomationProperties.SetName(check, title);
        check.Checked += (_, _) => Paint();
        check.Unchecked += (_, _) => Paint();
        check.IsEnabledChanged += (_, _) => Paint();
        Paint();
        return check;

        void Paint()
        {
            var selected = check.IsChecked == true;
            Use(face, Border.BackgroundProperty, selected ? "Ink" : "Ground");
            Use(face, Border.BorderBrushProperty, selected ? "Ink" : "Faint");
            mark.Visibility = selected ? Visibility.Visible : Visibility.Hidden;
            line.Opacity = check.IsEnabled ? 1 : .55;
        }
    }

    // WPF's Toggle provider changes IsChecked without raising Click. Route automation
    // through the same command path as Space and pointer input so the setting is saved.
    private class ActionCheckBox : CheckBox
    {
        protected override AutomationPeer OnCreateAutomationPeer() => new SwitchPeer(this);

        internal void Activate() => OnClick();

        private sealed class SwitchPeer(ActionCheckBox owner) : CheckBoxAutomationPeer(owner), IToggleProvider
        {
            void IToggleProvider.Toggle()
            {
                if (!IsEnabled()) throw new ElementNotEnabledException();
                ((ActionCheckBox)Owner).OnClick();
            }
        }
    }

    // Give the label and the empty part of the row the switch's click behavior.
    // The switch and any help button handle their own mouse input first.
    internal static void ConnectSwitchRow(Panel row, FrameworkElement control)
    {
        if (control is not ActionCheckBox toggle) return;
        row.Background ??= Brushes.Transparent;
        var pressed = false;
        row.MouseDown += (_, e) =>
        {
            if (e.ChangedButton != MouseButton.Left || !toggle.IsEnabled) return;
            pressed = true;
            e.Handled = true;
        };
        row.MouseLeave += (_, _) => pressed = false;
        row.Unloaded += (_, _) => pressed = false;
        row.MouseUp += (_, e) =>
        {
            if (e.ChangedButton != MouseButton.Left || !pressed) return;
            pressed = false;
            if (!toggle.IsEnabled) return;
            e.Handled = true;
            toggle.Focus();
            toggle.Activate();
        };
    }

    private sealed class SwitchCheckBox : ActionCheckBox
    {
        private TranslateTransform? offset;

        public override void OnApplyTemplate()
        {
            base.OnApplyTemplate();
            // The visual tree can be rebuilt while the control stays loaded.
            // Set the initial position on the new thumb before its first draw.
            offset = new TranslateTransform(IsChecked == true ? 12 : 0, 0);
            if (GetTemplateChild("Knob") is Border thumb) thumb.RenderTransform = offset;
        }

        protected override void OnChecked(RoutedEventArgs e)
        {
            Move(12);
            base.OnChecked(e);
        }

        protected override void OnUnchecked(RoutedEventArgs e)
        {
            Move(0);
            base.OnUnchecked(e);
        }

        private void Move(double x)
        {
            if (offset != null) Slide(offset, TranslateTransform.XProperty, x, animate: IsLoaded);
        }
    }

    private static readonly Lazy<ControlTemplate> SegmentTemplate = new(() =>
    {
        var surface = new FrameworkElementFactory(typeof(Border));
        surface.SetValue(Border.PaddingProperty, new Thickness(10, 5, 10, 5));
        surface.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        surface.AppendChild(new FrameworkElementFactory(typeof(ContentPresenter)));
        return new ControlTemplate(typeof(RadioButton)) { VisualTree = surface };
    });

    private static readonly Lazy<ControlTemplate> CheckTemplate = new(() =>
        new ControlTemplate(typeof(CheckBox)) { VisualTree = new FrameworkElementFactory(typeof(ContentPresenter)) });

    // Share only the template. Each SwitchCheckBox owns its thumb transform.
    private static readonly Lazy<ControlTemplate> SwitchTemplate = new(() => MakeSwitchTemplate(true));
    private static readonly Lazy<ControlTemplate> ContrastSwitchTemplate = new(() => MakeSwitchTemplate(false));

    private static ControlTemplate MakeSwitchTemplate(bool shadow)
    {
        var track = new FrameworkElementFactory(typeof(Border), "Track");
        track.SetValue(FrameworkElement.WidthProperty, 30.0);
        track.SetValue(FrameworkElement.HeightProperty, 18.0);
        track.SetValue(Border.CornerRadiusProperty, new CornerRadius(9));
        track.SetResourceReference(Border.BackgroundProperty, "Faint");
        var knob = new FrameworkElementFactory(typeof(Border), "Knob");
        knob.SetValue(FrameworkElement.WidthProperty, 14.0);
        knob.SetValue(FrameworkElement.HeightProperty, 14.0);
        knob.SetValue(FrameworkElement.MarginProperty, new Thickness(2));
        knob.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Left);
        knob.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        knob.SetValue(Border.CornerRadiusProperty, new CornerRadius(7));
        knob.SetResourceReference(Border.BackgroundProperty, "Ground");
        if (shadow)
            knob.SetValue(UIElement.EffectProperty, new System.Windows.Media.Effects.DropShadowEffect
            {
                Color = Colors.Black, Opacity = .18, Direction = 270, BlurRadius = 1.5, ShadowDepth = 1
            });
        track.AppendChild(knob);
        var template = new ControlTemplate(typeof(CheckBox)) { VisualTree = track };
        var active = new Trigger { Property = System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, Value = true };
        active.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension("Ink"), "Track"));
        template.Triggers.Add(active);
        var disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
        disabled.Setters.Add(new Setter(UIElement.OpacityProperty, .45, "Track"));
        template.Triggers.Add(disabled);
        return template;
    }

    internal static CheckBox Toggle(string label, bool isChecked)
    {
        var template = (SystemParameters.HighContrast ? ContrastSwitchTemplate : SwitchTemplate).Value;
        var toggle = new SwitchCheckBox { Template = template, IsChecked = isChecked, VerticalAlignment = VerticalAlignment.Center, ToolTip = label };
        AutomationProperties.SetName(toggle, label);
        return toggle;
    }

    internal static System.Windows.Shapes.Path LoadingRing(Preferences prefs)
    {
        var turn = new RotateTransform();
        var ring = new System.Windows.Shapes.Path
        {
            Width = 15, Height = 15,
            Data = Geometry.Parse("M7.5,1.25 A6.25,6.25 0 1 1 1.25,7.5"),
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
            StrokeThickness = 1.25, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false,
            RenderTransform = turn, RenderTransformOrigin = new Point(.5, .5)
        };
        Use(ring, System.Windows.Shapes.Shape.StrokeProperty, "Muted");
        AutomationProperties.SetName(ring, "Loading");
        if (AddressMotion.Animates(prefs))
        {
            ring.Loaded += (_, _) => turn.BeginAnimation(RotateTransform.AngleProperty,
                new DoubleAnimation(0, 360, TimeSpan.FromSeconds(.8)) { RepeatBehavior = RepeatBehavior.Forever });
            ring.Unloaded += (_, _) => turn.BeginAnimation(RotateTransform.AngleProperty, null);
        }
        return ring;
    }

    internal static Border Line()
    {
        var line = new Border { Height = 1, Margin = new Thickness(3, 5, 3, 5) };
        Use(line, Border.BackgroundProperty, "Hairline");
        return line;
    }

    internal static BitmapImage? ImageFile(string file, System.Drawing.Size desktop)
    {
        try
        {
            if (!File.Exists(file)) return null;
            var image = new BitmapImage();
            using var stream = File.OpenRead(file);
            // Read dimensions before decoding. UniformToFill must cover both
            // axes, even for a portrait picture or a window spanning screens.
            var frame = BitmapFrame.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            var width = frame.PixelWidth;
            var height = frame.PixelHeight;
            stream.Position = 0;
            image.BeginInit();
            if (desktop.Width > 0 && desktop.Height > 0 && width > desktop.Width && height > desktop.Height)
                image.DecodePixelWidth = Math.Max(desktop.Width, (int)Math.Ceiling((double)width * desktop.Height / height));
            image.StreamSource = stream;
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception error) when (error is IOException or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }

    internal static ContextMenu Menu(IEnumerable<(string Name, Action? Run)> items)
    {
        var menu = SearchMenu.Create();
        foreach (var (name, run) in items)
        {
            if (run is null)
            {
                menu.Items.Add(new Separator());
                continue;
            }
            var item = new MenuItem { Header = name };
            item.Click += (_, _) =>
            {
                // UI Automation can invoke an item without mouse capture. Close
                // before an action replaces the placement target (e.g. Spaces).
                if (!item.StaysOpenOnClick) menu.IsOpen = false;
                run();
            };
            menu.Items.Add(item);
        }
        return menu;
    }

    internal static void ShowMenu(FrameworkElement anchor, ContextMenu menu, PlacementMode placement = PlacementMode.Bottom)
    {
        menu.PlacementTarget = anchor;
        menu.Placement = placement;
        SearchMenu.Apply(menu, anchor);
        menu.IsOpen = true;
    }
}
