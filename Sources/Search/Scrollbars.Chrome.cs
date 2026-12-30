using System.Windows.Controls.Primitives;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace Search.Windows;

internal static class ChromeScrollbars
{
    private static readonly ComponentResourceKey TemplateKey = new(typeof(ChromeScrollbars), "OverlayScrollViewer");
    private static readonly ComponentResourceKey FadeKey = new(typeof(ChromeScrollbars), "Fade");
    private static readonly DependencyProperty FadeProperty = DependencyProperty.RegisterAttached("Fade", typeof(bool),
        typeof(ChromeScrollbars), new PropertyMetadata(false, (sender, _) => Presentation(sender)?.UpdatePreference()));
    private static readonly DependencyProperty PresentationProperty = DependencyProperty.RegisterAttached("Presentation",
        typeof(RailPresentation), typeof(ChromeScrollbars));
    private static readonly Lazy<ControlTemplate> Overlay = new(CreateTemplate);

    internal static void Install(ResourceDictionary resources, bool fade)
    {
        var type = typeof(ScrollViewer);
        var style = new Style(type, resources[type] as Style);
        style.Setters.Add(new Setter(Control.TemplateProperty, new DynamicResourceExtension(TemplateKey)));
        SetFade(resources, fade);
        UpdateTheme(resources);
        resources[type] = style;
    }

    internal static void UpdateTheme(ResourceDictionary resources)
    {
        if (SystemParameters.HighContrast) resources.Remove(TemplateKey);
        else resources[TemplateKey] = Overlay.Value;
    }

    internal static void SetFade(ResourceDictionary resources, bool fade) => resources[FadeKey] = fade;

    internal static void Use(ScrollViewer viewer)
    {
        // Explicit surfaces may sit inside a popup or use a scoped style. A
        // template supplied by the caller or its containing control takes precedence.
        var source = DependencyPropertyHelper.GetValueSource(viewer, Control.TemplateProperty).BaseValueSource;
        if (source is BaseValueSource.Default or BaseValueSource.DefaultStyle or BaseValueSource.DefaultStyleTrigger)
            viewer.SetResourceReference(Control.TemplateProperty, TemplateKey);
    }

    private static ControlTemplate CreateTemplate()
    {
        // Keep the original ScrollViewer parts and their bindings so WPF handles
        // IScrollInfo, offsets, routed commands, panning and automation.
        var template = Design.Template("Scroll");
        var rail = (Style)template.Resources["Rail"];
        rail.Setters.Add(new Setter(FadeProperty, new DynamicResourceExtension(FadeKey)));
        rail.Setters.Add(new EventSetter(FrameworkElement.LoadedEvent, new RoutedEventHandler(RailLoaded)));
        rail.Setters.Add(new EventSetter(FrameworkElement.UnloadedEvent, new RoutedEventHandler(RailUnloaded)));
        return template;
    }

    private static RailPresentation? Presentation(DependencyObject sender) =>
        (RailPresentation?)sender.GetValue(PresentationProperty);

    private static void RailLoaded(object sender, RoutedEventArgs args)
    {
        if (sender is ScrollBar { TemplatedParent: ScrollViewer viewer } bar && Presentation(bar) == null)
            bar.SetValue(PresentationProperty, new RailPresentation(viewer, bar));
    }

    private static void RailUnloaded(object sender, RoutedEventArgs args)
    {
        var bar = (ScrollBar)sender;
        Presentation(bar)?.Dispose();
        bar.ClearValue(PresentationProperty);
    }

    private sealed class RailPresentation : IDisposable
    {
        private readonly ScrollViewer viewer;
        private readonly ScrollBar bar;
        private readonly DispatcherTimer idle;
        private bool Fades => (bool)bar.GetValue(FadeProperty);
        private bool InUse => bar.IsMouseOver || bar.IsMouseCaptureWithin;
        private long hideAt;

        internal RailPresentation(ScrollViewer viewer, ScrollBar bar)
        {
            this.viewer = viewer;
            this.bar = bar;
            idle = new DispatcherTimer(DispatcherPriority.Background, bar.Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(Scrollbars.IdleMilliseconds)
            };
            idle.Tick += Idled;
            viewer.ScrollChanged += Scrolled;
            bar.MouseEnter += PointerChanged;
            bar.MouseLeave += PointerChanged;
            bar.IsMouseCaptureWithinChanged += CaptureChanged;
            UpdatePreference();
        }

        internal void UpdatePreference()
        {
            idle.Stop();
            if (Fades && !InUse) Hide(animate: false);
            else Reveal();
        }

        private void Scrolled(object sender, ScrollChangedEventArgs args)
        {
            if (!Fades || !ReferenceEquals(args.OriginalSource, viewer) || !bar.IsVisible) return;
            var change = bar.Orientation == Orientation.Vertical ? args.VerticalChange : args.HorizontalChange;
            if (change == 0) return;
            Reveal();
            ArmIdle();
        }

        private void PointerChanged(object sender, MouseEventArgs args) => ArmIdle();
        private void CaptureChanged(object sender, DependencyPropertyChangedEventArgs args) => ArmIdle();

        private void ArmIdle()
        {
            if (!Fades || InUse)
            {
                idle.Stop();
                if (Fades) Reveal();
                return;
            }
            hideAt = Environment.TickCount64 + Scrollbars.IdleMilliseconds;
            if (idle.IsEnabled) return;
            idle.Interval = TimeSpan.FromMilliseconds(Scrollbars.IdleMilliseconds);
            idle.Start();
        }

        private void Idled(object? sender, EventArgs args)
        {
            idle.Stop();
            if (!Fades || InUse) return;
            var remaining = hideAt - Environment.TickCount64;
            if (remaining <= 0) Hide(animate: Design.MotionAllowed);
            else
            {
                idle.Interval = TimeSpan.FromMilliseconds(remaining);
                idle.Start();
            }
        }

        private void Reveal()
        {
            if (bar.IsHitTestVisible && bar.Opacity == 1) return;
            bar.BeginAnimation(UIElement.OpacityProperty, null);
            bar.Opacity = 1;
            bar.IsHitTestVisible = true;
        }

        private void Hide(bool animate)
        {
            var opacity = bar.Opacity;
            bar.BeginAnimation(UIElement.OpacityProperty, null);
            bar.Opacity = 0;
            bar.IsHitTestVisible = false;
            if (animate && opacity > 0)
                bar.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(opacity, 0,
                    TimeSpan.FromMilliseconds(Scrollbars.FadeMilliseconds)) { FillBehavior = FillBehavior.Stop });
        }

        public void Dispose()
        {
            idle.Stop();
            viewer.ScrollChanged -= Scrolled;
            bar.MouseEnter -= PointerChanged;
            bar.MouseLeave -= PointerChanged;
            bar.IsMouseCaptureWithinChanged -= CaptureChanged;
        }
    }
}
