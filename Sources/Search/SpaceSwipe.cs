using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Search.Windows;

internal sealed partial class BrowserWindow
{
    private WheelSteps wheel = new();
    private ScrollViewer? SpaceScroller => spaceCreationScroller ?? tabScroller;
    private const int MouseHorizontalWheel = 0x020E;

    private void AttachOwnPageButtons(Tab tab, Border pane)
    {
        pane.Background = Brushes.Transparent;
        pane.PreviewMouseDown += (_, args) =>
        {
            if (args.ChangedButton is not (MouseButton.XButton1 or MouseButton.XButton2) ||
                closed || peek != null || Active != tab || browser.Space.Panes.Count != 1) return;
            var back = args.ChangedButton == MouseButton.XButton1;
            if (!CanStep(back)) return;
            args.Handled = true;
            _ = StepPage(back, null);
        };
    }

    private void AttachTabGestures(ScrollViewer scroller, bool horizontal)
    {
        scroller.PreviewMouseDown += (_, args) =>
        {
            if (args.ChangedButton is not (MouseButton.XButton1 or MouseButton.XButton2)) return;
            args.Handled = MoveBySpace(args.ChangedButton == MouseButton.XButton1 ? -1 : 1);
        };
        if (!horizontal)
        {
            _ = new ScrollGlide(scroller, () => Prefs.WheelGlides && !Prefs.InstantMotion && activeTabDrag == null);
            return;
        }
        scroller.PreviewMouseWheel += (_, args) =>
        {
            if (Keyboard.Modifiers != ModifierKeys.None) return;
            args.Handled = ScrollTabs(scroller, 0, args.Delta, args.StylusDevice?.TabletDevice.Type == TabletDeviceType.Stylus);
        };
    }

    private IntPtr SpaceMessages(IntPtr handle, int message, IntPtr value, IntPtr coordinates, ref bool handled)
    {
        if (message != MouseHorizontalWheel || SpaceScroller is not { IsLoaded: true, IsVisible: true } tabs ||
            Keyboard.Modifiers != ModifierKeys.None) return IntPtr.Zero;
        var packed = coordinates.ToInt64();
        var point = tabs.PointFromScreen(new Point((short)packed, (short)(packed >> 16)));
        if (point.X < 0 || point.Y < 0 || point.X >= tabs.ActualWidth || point.Y >= tabs.ActualHeight) return IntPtr.Zero;
        handled = ScrollTabs(tabs, (short)(value.ToInt64() >> 16), 0, false);
        return IntPtr.Zero;
    }

    internal bool ScrollTabs(ScrollViewer scroller, int dx, int dy, bool pen)
    {
        if (scroller != SpaceScroller || dx == 0 && dy == 0) return false;
        var sidebar = Prefs.Layout == TabLayout.Sidebar;
        var delta = dx != 0 ? dx : dy;
        var precise = delta % Mouse.MouseWheelDeltaForOneLine != 0;
        var divisor = precise ? 4.0 : Mouse.MouseWheelDeltaForOneLine;
        var x = dx / divisor;
        var y = dy / divisor;
        if (!sidebar && scroller.ScrollableWidth > 0 &&
            (dx != 0 || WheelSteps.sideways(x, y, precise, false, false, false, true, true)))
        {
            var shift = WheelSteps.runShift(dx == 0 ? y : -x, precise);
            scroller.ScrollToHorizontalOffset(WheelSteps.runOrigin(scroller.HorizontalOffset, shift,
                scroller.ExtentWidth, scroller.ViewportWidth));
            return true;
        }

        if (!CanStepSpaces) return false;
        var along = WheelSteps.along(x, y, sidebar, pen);
        if (along == 0) return false;
        var step = wheel.feed(along, !precise, pen, Environment.TickCount64 / 1000.0);
        if (step != 0) MoveBySpace((int)step, precise);
        else if (precise && homeFade is { Arrival: not null } fade)
        {
            // WM_MOUSEHWHEEL has neither gesture phases nor a finger-up
            // message. Hold a completed preview until this stroke goes quiet
            // for the same interval WheelSteps uses to separate strokes.
            fade.Rest.Stop();
            fade.Rest.Start();
        }
        return true;
    }

    private bool CanStepSpaces => Prefs.UsesSpaces && !PrivateWindow && !little && !IsTucked &&
        SpaceScroller is { IsVisible: true } && !closed;

    private Workspace? AdjacentProfileSpace(int step)
    {
        if (!Prefs.ProfilesInOneWindow && homeFade?.Arrival == null)
            return browser.AdjacentSpace(step, spaceCreation != null);
        var spaces = Prefs.ProfilesInOneWindow ? app.OneWindowSpaces(this) : SpaceRows;
        var current = spaces.ToList().IndexOf(homeFade?.Arrival ?? browser.Space);
        if (current < 0 || spaces.Count < 2) return null;
        var next = current + step;
        if (Prefs.WrapSpaces && spaceCreation == null) next = (next % spaces.Count + spaces.Count) % spaces.Count;
        return spaces.ElementAtOrDefault(next);
    }

    private bool MoveBySpace(int step, bool precise = false)
    {
        if (!CanStepSpaces) return false;
        if (columnSwitchPending) return true;
        if (step < 0 && spaceCreation != null)
        {
            // The creation card is one stop past the last space. Return to
            // the tab behind it before stepping back to an earlier space.
            CancelSpaceCreation();
        }
        else if (AdjacentProfileSpace(step) is { } next)
        {
            GoToSpace(next, precise, step);
        }
        else if (step > 0 && precise && spaceCreation == null && !WebsitePopup &&
                 (Prefs.ProfilesInOneWindow ? app.OneWindowSpaces(this).LastOrDefault() : SpaceRows.LastOrDefault()) ==
                 (homeFade?.Arrival ?? browser.Space))
        {
            // A deliberate swipe past the last space reaches the creation card.
            // Thumb buttons and ordinary wheel notches only navigate existing spaces.
            LandHomePreview();
            CreateSpace(false);
        }
        else if (tabScroller?.Content is FrameworkElement list && !Prefs.InstantMotion && SystemParameters.ClientAreaAnimation)
        {
            var travel = SpaceSwipe.blockedGive(-step * Math.Min(list.ActualWidth, 120), Prefs.Layout == TabLayout.Sidebar);
            if (travel == 0) return true;
            var slide = new TranslateTransform();
            list.RenderTransform = slide;
            slide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(travel, 0, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }, FillBehavior = FillBehavior.Stop
            });
        }
        return true;
    }

    private sealed class HomeFade(FrameworkElement wall, Workspace? arrival, Tab tab, bool precise)
    {
        internal readonly FrameworkElement Wall = wall;
        internal readonly Workspace? Arrival = arrival;
        internal readonly Tab Tab = tab;
        internal readonly bool Precise = precise;
        internal readonly DispatcherTimer Rest = new(DispatcherPriority.Input) { Interval = TimeSpan.FromSeconds(WheelSteps.turn) };
        internal readonly DoubleAnimation Animation = new(arrival == null ? 1 : 0, arrival == null ? 0 : 1,
            TimeSpan.FromMilliseconds(150)) { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } };
        internal bool Finished;
    }

    private HomeFade? homeFade;

    // Interactive switches can preview a single Home pane. Data operations
    // such as moving a tab or removing a profile still use ChangeSpace directly.
    private void GoToSpace(Workspace space, bool precise = false, int? step = null)
    {
        if (columnSwitchPending) return;
        if (Prefs.ProfilesInOneWindow && CurrentProfile != App.ProfileName(space.Profile))
        {
            var spaces = app.OneWindowSpaces(this).ToList();
            var destination = spaces.IndexOf(space);
            if (destination < 0) return;
            step ??= Math.Sign(destination - spaces.IndexOf(browser.Space));
            if (fullScreen && CarryColumn(space, step.Value, precise, SystemParameters.ClientAreaAnimation)) return;
        }
        if (step is { } move && app.TryJoinProfileSpace(this, space, precise, move)) return;
        PresentSpace(space, precise, SystemParameters.ClientAreaAnimation);
    }

    private bool columnSwitchPending;
    internal Border? CarriedColumn { get; private set; }

    // Keep the toolbars, footer and inner separator stationary. Only snapshot
    // the sidebar visual, never the adjacent document or a separate panel.
    internal bool CarryColumn(Workspace to, int step, bool precise, bool animations)
    {
        if (columnSwitchPending) return true;
        if (!animations || Prefs.InstantMotion || !fullScreen || top || barHidden || OverPage || icons ||
            closed || !IsVisible || IsTucked || PrivateWindow || Active?.Private == true || fullScreenPage != null ||
            sidebar.Parent != scene || !sidebar.IsVisible || step == 0) return false;
        var index = Grid.GetColumn(sidebar);
        var width = scene.ColumnDefinitions[index].ActualWidth;
        var right = Prefs.SidebarOnRight;
        var origin = scene.TranslatePoint(new Point(right ? scene.ActualWidth - width + 1 : 0, 0), root);
        if (width <= 1 || scene.ActualHeight <= 0) return false;
        var band = new Rect(origin, new Size(width - 1, scene.ActualHeight));
        FrameworkElement rows = sidebar;
        if (tabScroller is { IsVisible: true, ActualHeight: > 0 } list && sidebar.IsAncestorOf(list))
        {
            var seen = Rect.Intersect(band, new Rect(list.TranslatePoint(new Point(), root), list.RenderSize));
            if (!seen.IsEmpty && seen.Height > 0)
            {
                band = new Rect(origin.X, seen.Y, width - 1, seen.Height);
                rows = list;
            }
        }
        var bitmap = SnapshotRows(band);
        if (bitmap == null) return false;
        var slide = new TranslateTransform();
        var clip = new Border
        {
            Width = band.Width, Height = band.Height, Margin = new Thickness(band.X, band.Y, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            ClipToBounds = true, IsHitTestVisible = false,
            Child = new Image { Source = bitmap, Stretch = Stretch.Fill, RenderTransform = slide }
        };
        var animation = new DoubleAnimationUsingKeyFrames();
        var distance = step * width;
        // The release's critically damped spring (mass 1, stiffness 1156,
        // damping 68). A wheel packet has no finger velocity.
        for (var frame = 0; frame <= 48; frame++)
        {
            var seconds = frame / 120d;
            var x = SwipeGlide.offset(seconds, distance, 0, false) - distance;
            animation.KeyFrames.Add(new LinearDoubleKeyFrame(x, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(seconds))));
        }
        BrowserWindow host = this;
        animation.Completed += (_, _) => host.RemoveCarriedColumn(clip);
        AttachCarriedColumn(clip);
        slide.BeginAnimation(TranslateTransform.XProperty, animation);
        var opacity = rows.Opacity;
        rows.SetCurrentValue(OpacityProperty, 0d);
        var before = browser.Space;
        columnSwitchPending = true;
        // Give the compositor one turn to submit the outgoing rows before
        // switching HWNDs. Recheck both spaces after that turn.
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            columnSwitchPending = false;
            try
            {
                if (closed || !IsVisible || !fullScreen || IsTucked || browser.Space != before ||
                    !Prefs.ProfilesInOneWindow || !app.OneWindowSpaces(this).Contains(to)) return;
                if (app.TryJoinProfileSpace(this, to, out var next, precise, step) && next is { WindowFillsScreen: true } &&
                    next != this && slide.HasAnimatedProperties && Math.Abs(slide.X) < width - 1)
                {
                    RemoveCarriedColumn(clip);
                    host = next;
                    next.AttachCarriedColumn(clip);
                }
            }
            finally
            {
                RemoveCarriedColumn(clip);
                rows.SetCurrentValue(OpacityProperty, opacity);
            }
        });
        return true;
    }

    private BitmapSource? SnapshotRows(Rect band)
    {
        var dpi = VisualTreeHelper.GetDpi(root);
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
            context.DrawRectangle(new VisualBrush(sidebar)
            {
                ViewboxUnits = BrushMappingMode.Absolute,
                Viewbox = new Rect(root.TranslatePoint(band.TopLeft, sidebar), band.Size)
            }, null, new Rect(band.Size));
        try
        {
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(band.Width * dpi.DpiScaleX),
                (int)Math.Ceiling(band.Height * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or
            System.Runtime.InteropServices.COMException) { return null; }
    }

    private void AttachCarriedColumn(Border clip)
    {
        if (CarriedColumn is { } old) RemoveCarriedColumn(old);
        CarriedColumn = clip;
        root.Children.Add(clip);
        IsVisibleChanged += EndColumnCarry;
        SizeChanged += EndColumnCarryOnResize;
    }

    private void EndColumnCarry(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (!IsVisible && CarriedColumn is { } clip) RemoveCarriedColumn(clip);
    }

    private void EndColumnCarryOnResize(object sender, SizeChangedEventArgs args)
    {
        if (!fullScreen && CarriedColumn is { } clip) RemoveCarriedColumn(clip);
    }

    private void RemoveCarriedColumn(Border clip)
    {
        if (CarriedColumn != clip) return;
        CarriedColumn = null;
        root.Children.Remove(clip);
        IsVisibleChanged -= EndColumnCarry;
        SizeChanged -= EndColumnCarryOnResize;
    }

    internal void PresentSpace(Workspace space, bool precise, bool animations)
    {
        if (homeFade is { Arrival: { } pending } same && pending == space &&
            same.Tab == browser.ArrivingTab(space) && animations && !Prefs.InstantMotion) return;
        var previewing = homeFade?.Arrival != null;
        RemoveHomeFade();
        if (previewing && space == browser.Space) return;
        if (animations && !Prefs.InstantMotion && !closed && IsActive && !barHidden &&
            !PrivateWindow && !WebsitePopup && !little && !Welcoming && spaceCreation == null &&
            peek == null && fullScreenPage == null && spreadSurface == null && libraryPanel == null &&
            app.GlobalField == null && !switchMode && !launching && findTerm == null &&
            (!EditingChrome || KeepsHomeKeys) && space != browser.Space && SpaceRows.Contains(space) &&
            CurrentProfile == App.ProfileName(space.Profile) && browser.Space.Panes.Count == 1 &&
            (space.Panes.Count == 1 || space.Tabs.Count == 0) && Active is { } current && browser.ArrivingTab(space) is { } next &&
            current.Private == next.Private)
        {
            if (!previewing && ActivePage != null && next.Url == Address.Blank && !HasLivePage(next))
            {
                // Render just the resting wall. The destination's editor must
                // not exist until the space is actually selected.
                FadeHome(next, space, precise);
                return;
            }
            if (current.Url == Address.Blank && ActivePage == null && (HasLivePage(next) ||
                next.Url != Address.Blank && Uri.TryCreate(next.Url, UriKind.Absolute, out var url) && Address.IsWebContent(url)))
            {
                ChangeSpace(space, precise);
                if (Active == next && ActivePage != null) FadeHome(current, null, precise);
                return;
            }
        }
        ChangeSpace(space, precise);
    }

    private void FadeHome(Tab tab, Workspace? arrival, bool precise)
    {
        var wall = new Border { Child = MakeHome(tab), IsHitTestVisible = false };
        Design.Use(wall, Border.BackgroundProperty, "Ground");
        KeyboardNavigation.SetTabNavigation(wall, KeyboardNavigationMode.None);
        var fade = homeFade = new HomeFade(wall, arrival, tab, precise);
        fade.Rest.Tick += (_, _) => EndHomeStroke(fade);
        fade.Animation.Completed += (_, _) =>
        {
            if (homeFade != fade) return;
            fade.Finished = true;
            if (fade.Arrival == null) RemoveHomeFade();
            else if (!fade.Rest.IsEnabled) LandHomePreview();
        };
        stageSurface.Children.Add(wall);
        wall.BeginAnimation(OpacityProperty, fade.Animation);
    }

    private void EndHomeStroke(HomeFade fade)
    {
        fade.Rest.Stop();
        if (homeFade == fade && fade.Finished) LandHomePreview();
    }

    private bool TakeHomePreviewKey(Key key, ModifierKeys mods)
    {
        if (homeFade is not { Arrival: not null } fade) return false;
        if (key == Key.Escape && mods == ModifierKeys.None)
        {
            // Escape cancels the stroke in progress. A second short stroke
            // leaves the first stroke's destination in place.
            if (fade.Rest.IsEnabled) EndHomeStroke(fade);
            else RemoveHomeFade();
            return true;
        }
        LandHomePreview();
        address?.Focus();
        return false;
    }

    private void RemoveHomeFade()
    {
        if (homeFade is not { } fade) return;
        homeFade = null;
        fade.Rest.Stop();
        fade.Wall.BeginAnimation(OpacityProperty, null);
        stageSurface.Children.Remove(fade.Wall);
    }

    private void LandHomePreview()
    {
        if (homeFade is not { Arrival: { } target } fade) return;
        RemoveHomeFade();
        if (closed || !IsActive || !SpaceRows.Contains(target) || browser.ArrivingTab(target) != fade.Tab) return;
        ChangeSpace(target, fade.Precise);
    }

    // Only the tab list slides. The page and caption buttons stay in place.
    // Only the colour/gradient or Home brush travels with the rows. Leave the
    // desktop material, grain, text and live document out of the transition.
    private FrameworkElement? spacePaint;
    private static Brush? WashBrush(FrameworkElement? layer) => layer switch
    {
        Grid grid => grid.Background,
        Border wallpaper => wallpaper.Background,
        _ => null
    };

    private void MixSpaceWash(FrameworkElement? leaving, DoubleAnimationUsingKeyFrames glide, double distance)
    {
        if (SystemParameters.HighContrast || ReferenceEquals(leaving, spacePaint)) return;
        var source = WashBrush(leaving);
        var target = WashBrush(spacePaint);
        if (source == null && target == null || source is SolidColorBrush a && target is SolidColorBrush b &&
            a.Color == b.Color && a.Opacity == b.Opacity) return;

        DoubleAnimationUsingKeyFrames Fade(bool outgoing, double opacity)
        {
            var fade = new DoubleAnimationUsingKeyFrames { FillBehavior = FillBehavior.Stop };
            foreach (LinearDoubleKeyFrame frame in glide.KeyFrames)
            {
                var oldShare = Math.Clamp(frame.Value / distance, 0, 1);
                fade.KeyFrames.Add(new LinearDoubleKeyFrame(opacity * (outgoing ? oldShare : 1 - oldShare), frame.KeyTime));
            }
            return fade;
        }

        if (source != null)
        {
            var prior = new Border
            {
                Background = source.CloneCurrentValue(), IsHitTestVisible = false, Opacity = 0
            };
            System.Windows.Automation.AutomationProperties.SetAutomationId(prior, "LeavingSpaceWash");
            Panel.SetZIndex(prior, -11);
            Grid.SetRowSpan(prior, 2);
            chrome.Children.Insert(0, prior);
            var exit = Fade(true, 1);
            exit.Completed += (_, _) => chrome.Children.Remove(prior);
            prior.BeginAnimation(OpacityProperty, exit);
        }
        if (target != null)
        {
            // Animated opacity belongs to this layer alone, never a shared
            // wallpaper resource. Stop restores its original strength.
            var brush = target.CloneCurrentValue();
            if (spacePaint is Grid grid) grid.Background = brush;
            else if (spacePaint is Border wallpaper) wallpaper.Background = brush;
            brush.BeginAnimation(Brush.OpacityProperty, Fade(false, brush.Opacity));
        }
    }

    private void SlideToSpace(int direction, bool precise, bool profile = false, FrameworkElement? leaving = null)
    {
        if (direction == 0 || Prefs.InstantMotion || !SystemParameters.ClientAreaAnimation ||
            tabScroller?.Content is not FrameworkElement list || barHidden) return;
        var distance = direction * (profile ? .4 * (top ? Math.Max(30, tabScroller.ActualHeight) : LiveColumnWidth)
            : top ? 120 : LiveColumnWidth);
        var glide = new DoubleAnimationUsingKeyFrames();
        // A wheel packet has no finger velocity. Keep the default release
        // curve for those switches, irrespective of the click/key preference.
        var snappy = Prefs.SnappySpaces && !precise;
        for (var frame = 0; frame < 60; frame++)
        {
            double seconds = frame / 120.0;
            var x = SwipeGlide.offset(seconds, distance, null, snappy);
            var settled = Math.Abs(x) < .1;
            glide.KeyFrames.Add(new LinearDoubleKeyFrame(settled ? 0 : x, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(seconds))));
            if (settled) break;
        }
        // WPF's clock first ticks on the next render pass. Position the
        // arriving rows before that pass so they cannot flash at rest.
        var slide = new TranslateTransform(distance, 0);
        glide.Completed += (_, _) =>
        {
            slide.X = 0;
            slide.BeginAnimation(TranslateTransform.XProperty, null);
        };
        list.RenderTransform = slide;
        if (!profile) MixSpaceWash(leaving, glide, distance);
        slide.BeginAnimation(TranslateTransform.XProperty, glide);
    }
}
