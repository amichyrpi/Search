using System.Windows.Media.Animation;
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
        if (!horizontal) return;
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

    private bool CanStepSpaces => Prefs.UsesSpaces && !PrivateWindow && !little &&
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
        if (step < 0 && spaceCreation != null)
        {
            // The creation card is one stop past the last space. Return to
            // the tab behind it before stepping back to an earlier space.
            CancelSpaceCreation();
        }
        else if (AdjacentProfileSpace(step) is { } next)
        {
            if (!app.TryJoinProfileSpace(this, next, precise, step)) GoToSpace(next, precise);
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
    private void GoToSpace(Workspace space, bool precise = false) =>
        PresentSpace(space, precise, SystemParameters.ClientAreaAnimation);

    internal void PresentSpace(Workspace space, bool precise, bool animations)
    {
        var previewing = homeFade?.Arrival != null;
        RemoveHomeFade();
        if (previewing && space == browser.Space) return;
        if (animations && !Prefs.InstantMotion && !closed && IsActive && !barHidden &&
            !PrivateWindow && !WebsitePopup && !little && !Welcoming && spaceCreation == null &&
            peek == null && fullScreenPage == null && spreadSurface == null && libraryPanel == null &&
            app.GlobalField == null && !switchMode && !launching && findTerm == null &&
            (!EditingChrome || KeepsHomeKeys) && space != browser.Space && SpaceRows.Contains(space) &&
            CurrentProfile == App.ProfileName(space.Profile) && browser.Space.Panes.Count == 1 &&
            space.Panes.Count == 1 && Active is { } current && space.Active is { } next &&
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
        if (closed || !IsActive || !SpaceRows.Contains(target) || target.Active != fade.Tab) return;
        ChangeSpace(target, fade.Precise);
    }

    // Only the tab list slides. The page and caption buttons stay in place.
    private void SlideToSpace(int direction, bool precise)
    {
        if (direction == 0 || Prefs.InstantMotion || !SystemParameters.ClientAreaAnimation ||
            tabScroller?.Content is not FrameworkElement list || barHidden) return;
        var distance = direction * (top ? 120 : LiveColumnWidth);
        var glide = new DoubleAnimationUsingKeyFrames { FillBehavior = FillBehavior.Stop };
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
        var slide = new TranslateTransform();
        list.RenderTransform = slide;
        slide.BeginAnimation(TranslateTransform.XProperty, glide);
    }
}
