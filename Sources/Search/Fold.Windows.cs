using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shell;
using System.Windows.Threading;
using FoldGesture = Search.Core.Fold;

namespace Search.Windows;

internal sealed partial class BrowserWindow
{
    private readonly Border edgeColumn = new();
    private WeakReference<TabPage>? hoverUnderColumn;
    private readonly DispatcherTimer edgeTimer = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(25) };
    private bool DockedOverride
    {
        get => browser.Session.SidebarDocked;
        set => browser.Session.SidebarDocked = value;
    }
    private bool keyboardReveal;
    private bool CanFloatSidebar => !top && RestingFolded;
    private void ToggleFloatingSidebar()
    {
        if (!CanFloatSidebar) return;
        // A shortcut during an edge peek holds that peek until Escape or
        // the next toggle. Never change the stored fold or auto-hide choice.
        keyboardReveal = !keyboardReveal;
        hiddenRevealed = keyboardReveal;
        ResetFoldPointer();
        DrawChrome();
    }
    // A click can leave the pointer directly over the newly folded icon rail.
    // Keep that choice until the next toggle without changing the saved hover preference.
    private SidebarState? ButtonFold
    {
        get => browser.Session.SidebarFoldedByButton;
        set => browser.Session.SidebarFoldedByButton = value;
    }
    private Point? edgeCandidate;
    private long edgeSince;
    private bool edgeAsked;
    private bool crossedEdge;
    private bool pointerWasInside;
    private long? leaveAt;
    private int motionTicket;
    private bool? wasColumnVisible;
    private bool foldingAway;
    private double dockedGlassWidth;
    private double dockedColumnWidth;
    private double departingGlassWidth;
    private RectangleGeometry? foldPageClip;

    private void EndGlassFold()
    {
        if (foldPageClip != null && page.Clip == foldPageClip) page.Clip = null;
        foldPageClip = null;
        departingGlassWidth = 0;
    }
    // Ctrl+S is a deliberate fold. Only a rail chosen as the permanent layout
    // can peek titles on hover. The fold marker survives redraws and restarts.
    private bool IconsAtEdge => !top && !ShowsInlineSpaceCreation && Prefs.Sidebar == SidebarState.Icons &&
        Prefs.FoldToIcons && !Prefs.IconsTurnedByFold && !Prefs.HideSidebarUntilHover;
    private bool RestingFolded => !little && !WebsitePopup && !DockedOverride && !ShowsInlineSpaceCreation &&
        (Prefs.Sidebar == SidebarState.Hidden || !top && Prefs.HideSidebarUntilHover);
    private bool WantsEdgeColumn => (RestingFolded || IconsAtEdge) && !little && !WebsitePopup;
    private bool OpeningIcons => IconsAtEdge && hiddenRevealed;
    private bool OverPage => WantsEdgeColumn && hiddenRevealed;
    // A column that rests hidden on hover leaves the page's full card in place.
    private bool PageIsCard => Prefs.DrawPageCard(top, little || barHidden && !Prefs.HideSidebarUntilHover, fullScreen);
    private bool WatchEdge => ButtonFold == null && WantsEdgeColumn && !hiddenRevealed && WatchFoldEdge;
    internal bool IsFloatingColumn => edgeColumn.Parent == scene && !foldingAway;
    internal bool HasSquareCorners => windowCorners.Square;

    private void SetupEdgeColumn()
    {
        AutomationProperties.SetAutomationId(edgeColumn, "FoldedColumn");
        // The floating column overlaps the stage, so leaving its drop target
        // does not necessarily mean leaving its bounds.
        edgeColumn.PreviewDragEnter += (_, _) => ClearStageDrop();
        edgeColumn.MouseLeave += (_, args) => _ = LeavingColumn(args.GetPosition(this));
        edgeTimer.Tick += PollFoldPointer;
        IsVisibleChanged += (_, _) => RefreshEdgeTracking();
        Closed += (_, _) => edgeTimer.Stop();
    }

    // Composition WebViews receive moves over their own surface. A WPF
    // overlay can take the pointer without the cursor leaving the HWND.
    // Keep a site's expanded rail under the floating column, but clear
    // hover if a different overlay takes the same part of the window.
    internal Task LeavingPage(TabPage page, Point point)
    {
        hoverUnderColumn = null;
        if (closed || !page.View.IsVisible || Window.GetWindow(page.View) != this) return Task.CompletedTask;
        for (var hit = InputHitTest(point) as DependencyObject; hit != null; hit = MenuParent(hit))
        {
            if (hit == page.View) return Task.CompletedTask;
            if (hit == edgeColumn && OverPage)
            {
                hoverUnderColumn = new(page);
                return Task.CompletedTask;
            }
        }
        return page.ClearPageHover();
    }

    internal Task LeavingColumn(Point point) =>
        hoverUnderColumn?.TryGetTarget(out var page) == true ? LeavingPage(page, point) : Task.CompletedTask;

    private void RefreshEdgeTracking()
    {
        if (!closed && IsVisible && WindowState != WindowState.Minimized && (WatchEdge || OverPage))
        {
            // The test profile supplies pointer samples directly. A chrome
            // refresh while awaiting a page hit test must not discard them.
            if (!app.IsTest) edgeTimer.Start();
        }
        else
        {
            edgeTimer.Stop();
            ResetFoldPointer();
        }
    }

    private void ResetFoldPointer()
    {
        edgeCandidate = null;
        edgeAsked = crossedEdge = pointerWasInside = false;
        leaveAt = null;
    }

    private void LeaveColumn(int delay) => leaveAt = Environment.TickCount64 + delay;

    private async void PollFoldPointer(object? sender, EventArgs args)
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == 0 || !GetFoldCursor(out var cursor)) return;
        var hit = FoldWindowRoot(FoldWindowAtPoint(cursor), 2); // GA_ROOT includes native child content.
        var point = PointFromScreen(new Point(cursor.X, cursor.Y));
        var bounds = new Rect(0, 0, ActualWidth, ActualHeight);
        var monitor = System.Windows.Forms.Screen.FromHandle(handle);
        if (WindowState == WindowState.Maximized)
        {
            // A maximized HWND extends its resize frame beyond the visible monitor.
            var area = fullScreen ? monitor.Bounds : monitor.WorkingArea;
            bounds.Intersect(new Rect(PointFromScreen(new Point(area.Left, area.Top)),
                PointFromScreen(new Point(area.Right, area.Bottom))));
        }
        if (bounds.IsEmpty) return;
        var distance = top ? point.Y - bounds.Top :
            Prefs.SidebarOnRight ? bounds.Right - point.X : point.X - bounds.Left;
        var along = top ? point.X >= bounds.Left && point.X < bounds.Right :
            point.Y >= bounds.Top && point.Y < bounds.Bottom;
        var width = IconsAtEdge ? Metrics.iconColumn : FoldGesture.Edge;
        if (!top && Prefs.HideSidebarUntilHover && along && distance is >= 0 and < FoldGesture.HiddenEdge)
            width = EdgeWidth(bounds, monitor, cursor.Y);
        var beside = hit != handle && IsActive && distance is < 0 and > -FoldGesture.Overshoot &&
            System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(cursor.X, cursor.Y)).WorkingArea.Contains(cursor.X, cursor.Y);
        await UpdateFoldPointer(point, along ? distance : double.PositiveInfinity, width, hit == handle, beside,
            FoldButtonDown(), Environment.TickCount64, FoldButtonDown);
    }

    internal async Task UpdateFoldPointer(Point point, double distance, double width, bool onWindow,
        bool beside, bool pressed, long now, Func<bool>? stillPressed = null)
    {
        if (closed) return;
        // An OLE drag can leave the column for longer than the hover grace period.
        // Keep its source and insertion markers alive until release or cancellation.
        if (keyboardReveal || SearchMenu.IsOpen || activeTabDrag != null || activeGroupDrag != null)
        {
            leaveAt = null;
            edgeCandidate = null;
            return;
        }
        if (OverPage)
        {
            var reach = top ? edgeColumn.ActualHeight : edgeColumn.Width + edgeColumn.Margin.Left + edgeColumn.Margin.Right;
            if (onWindow && distance >= 0 && distance < reach || edgeColumn.IsMouseCaptureWithin ||
                HasFloatingDownloads || nameEditor?.IsKeyboardFocusWithin == true ||
                overlay.Visibility == Visibility.Visible || folderPopup != null)
                leaveAt = null;
            else if (now >= (leaveAt ??= now + FoldGesture.GraceMilliseconds))
                ShowEdgeColumn(false, pointerFold: true);
            return;
        }

        crossedEdge = !pressed && !top && !IconsAtEdge && beside && distance is < 0 and > -FoldGesture.Overshoot &&
            (pointerWasInside || crossedEdge);
        pointerWasInside = !pressed && onWindow && distance >= 0 && double.IsFinite(distance);
        if (!WatchEdge || pressed || !(pointerWasInside && distance < width || crossedEdge))
        {
            edgeCandidate = null;
            return;
        }

        var dwell = top || Prefs.HideSidebarUntilHover || IconsAtEdge;
        // Staying in the band keeps the dwell running, even if the pointer moves along the edge.
        if (edgeCandidate is not { } previous || edgeAsked && (point - previous).Length > 3)
        {
            edgeCandidate = point;
            edgeSince = now;
            edgeAsked = false;
        }
        if (dwell && now - edgeSince < FoldGesture.DwellMilliseconds) return;

        if (!top && Prefs.HideSidebarUntilHover && distance >= FoldGesture.TrueEdge)
        {
            if (edgeAsked) return;
            edgeAsked = true;
            edgeCandidate = point;
            var since = edgeSince;
            var target = await PageHasEdgeTarget(point);
            if (closed || SearchMenu.IsOpen || !WatchEdge || edgeCandidate != point || edgeSince != since) return;
            if (target == null || stillPressed?.Invoke() == true)
            {
                // A busy renderer or a click during the async hit test should
                // not disable this edge until the cursor leaves the window.
                edgeCandidate = null;
                return;
            }
            if (FoldGesture.EdgeComes(distance, target) != true) return;
        }
        ShowEdgeColumn(true, pointerFold: true);
        leaveAt = now + 450; // Give the pointer time to follow the entering column.
    }

    private double EdgeWidth(Rect bounds, System.Windows.Forms.Screen screen, int y)
    {
        static FoldGesture.Display Bounds(System.Windows.Forms.Screen monitor)
        {
            var rect = monitor.Bounds;
            return new(rect.Left, rect.Top, rect.Right, rect.Bottom);
        }
        var first = PointToScreen(bounds.TopLeft);
        var last = PointToScreen(bounds.BottomRight);
        var window = new FoldGesture.Display(first.X, first.Y, last.X, last.Y);
        return FoldGesture.HiddenZone(window, Bounds(screen), System.Windows.Forms.Screen.AllScreens.Select(Bounds),
            Prefs.SidebarOnRight, y);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FoldScreenPoint { public int X, Y; }

    [DllImport("user32.dll", EntryPoint = "GetCursorPos")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFoldCursor(out FoldScreenPoint point);

    [DllImport("user32.dll", EntryPoint = "WindowFromPoint")]
    private static extern nint FoldWindowAtPoint(FoldScreenPoint point);

    [DllImport("user32.dll", EntryPoint = "GetAncestor")]
    private static extern nint FoldWindowRoot(nint window, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetAsyncKeyState")]
    private static extern short FoldKeyState(int key);

    private static bool FoldButtonDown() => FoldKeyState(1) < 0 || FoldKeyState(2) < 0 ||
        FoldKeyState(4) < 0 || FoldKeyState(5) < 0 || FoldKeyState(6) < 0;

    private const double PageDragHeight = 12;
    private int dragProbe;
    private (WeakReference<TabPage> Page, Point Point, long Document, long Time)? blankTop;

    private bool OverPageTop(TabPage page, Point point)
    {
        if (closed || fullScreen || fullScreenPage != null || little || WebsitePopup || top && !barHidden ||
            point.Y is < 0 or >= PageDragHeight || page.IsDisposed || page.Loading || !page.View.IsVisible ||
            Window.GetWindow(page.View) != this) return false;
        if (WindowState == WindowState.Normal && WindowChrome.GetWindowChrome(this) is { } chrome)
        {
            var border = chrome.ResizeBorderThickness;
            if (point.Y < border.Top || point.X < border.Left || point.X >= ActualWidth - border.Right) return false;
        }
        return InputHitTest(point) is Visual hit && (hit == page.View || page.View.IsAncestorOf(hit));
    }

    // WM_NCHITTEST is synchronous. Only grant Windows the exact blank
    // point confirmed by the current document. Until it answers, or if
    // another surface covers the page, the normal client hit wins.
    internal async Task CheckPageTop(TabPage page, Point point)
    {
        var probe = ++dragProbe;
        blankTop = null;
        if (!OverPageTop(page, point)) return;
        var document = page.StoreLocationRevision;
        await Dispatcher.Yield(DispatcherPriority.Background);
        if (probe != dragProbe || !OverPageTop(page, point)) return;
        if (await PageHasEdgeTarget(point, page) == false && probe == dragProbe &&
            page.StoreLocationRevision == document && OverPageTop(page, point))
            blankTop = (new(page), point, document, Environment.TickCount64);
    }

    private bool IsPageCaption(Point screen)
    {
        if (blankTop is not { } last || Environment.TickCount64 - last.Time > 1000 ||
            !last.Page.TryGetTarget(out var page) || page.StoreLocationRevision != last.Document) return false;
        var point = PointFromScreen(screen);
        return (point - last.Point).LengthSquared < 0.25 && OverPageTop(page, point);
    }

    internal async Task<bool?> PageHasEdgeTarget(Point point, TabPage? captionPage = null)
    {
        // Ask the pane under the pointer. If the renderer is busy, leave
        // the wider band to the page and keep only the true edge active.
        foreach (var target in web.Values.Concat(peek == null ? [] : new[] { peek }).Reverse())
        {
            if (captionPage != null && target != captionPage) continue;
            var view = target.View;
            if (!view.IsVisible || view.ActualHeight <= 0 || view.ActualWidth <= 0 ||
                Window.GetWindow(view) != this) continue;
            var local = TranslatePoint(point, view);
            if (local.X < 0 || local.Y < 0 || local.X >= view.ActualWidth || local.Y >= view.ActualHeight) continue;
            var script = FormattableString.Invariant($$"""
                (() => {
                    const x = {{local.X / view.ActualWidth}} * innerWidth, y = {{local.Y / view.ActualHeight}} * innerHeight;
                    let node = document.elementFromPoint(x, y);
                    for (let depth = 0; depth < 32 && node?.shadowRoot; depth++) {
                        const next = node.shadowRoot.elementFromPoint(x, y);
                        if (!next || next === node) break;
                        node = next;
                    }
                    if (!node) return null;
                    if (node.closest('a,button,input,textarea,select,iframe,video,[contenteditable],[role=button],[role=link],[tabindex],[onclick]') ||
                        ['pointer','grab','text','ew-resize','col-resize'].includes(getComputedStyle(node).cursor)) return true;
                    if ({{(captionPage == null ? "true" : "false")}}) return false;
                    if (node.closest('label,summary,embed,object,audio,canvas,[role],[draggable=true]')) return true;
                    const cursor = getComputedStyle(node).cursor;
                    if (cursor && cursor !== 'auto' && cursor !== 'default') return true;
                    const caret = document.caretRangeFromPoint?.(x, y);
                    const text = caret?.startContainer;
                    if (text?.nodeType !== 3 || !text.parentElement ||
                        getComputedStyle(text.parentElement).userSelect === 'none') return false;
                    const offset = caret.startOffset;
                    for (const index of [offset - 1, offset]) {
                        if (index < 0 || index >= text.length || !/\S/.test(text.data[index])) continue;
                        caret.setStart(text, index);
                        caret.setEnd(text, index + 1);
                        const r = caret.getBoundingClientRect();
                        if (x >= r.left - 1 && x <= r.right + 1 && y >= r.top - 1 && y <= r.bottom + 1) return true;
                    }
                    return false;
                })()
                """);
            try
            {
                var result = await target.Execute(script).WaitAsync(TimeSpan.FromSeconds(FoldGesture.AskWait));
                return result switch { "true" => true, "false" => false, _ => null };
            }
            catch (TimeoutException) { return null; }
        }
        return captionPage == null ? false : null;
    }

    internal void ShowEdgeColumn(bool open, bool pointerFold = false)
    {
        if (closed || open == hiddenRevealed || open && !WatchEdge) return;
        if (!open) keyboardReveal = false;
        hiddenRevealed = open;
        ResetFoldPointer();
        DrawChrome(pointerFold);
    }

    // The WPF overlay sits above the composition surface. The page keeps its
    // exact bounds while the pointer visits the folded column or top strip.
    private void PresentFold(bool wasVisible, bool pointerFold)
    {
        var visible = !top && !little && !WebsitePopup && (!barHidden || OverPage);
        var changed = wasColumnVisible.HasValue && wasVisible != visible;
        wasColumnVisible = visible;
        var leavingGlass = dockedGlassWidth;
        var oldColumnWidth = dockedColumnWidth;
        dockedColumnWidth = visible && !OverPage ? icons ? Design.IconColumn : LiveColumnWidth : 0;
        dockedGlassWidth = visible && !OverPage && GlassActive
            ? icons ? Design.IconColumn : LiveColumnWidth : 0;
        var fades = !SystemParameters.ClientAreaAnimation;
        var duration = FoldGesture.Duration(visible, Prefs.SlidesColumn, Prefs.InstantMotion, fades);
        var oldElement = foldingAway || edgeColumn.RenderTransform is TranslateTransform ||
            edgeColumn.HasAnimatedProperties ? (FrameworkElement)edgeColumn : sidebar;
        var wasMoving = fades ? oldElement.HasAnimatedProperties : oldElement.RenderTransform is TranslateTransform;
        var before = fades ? oldElement.Opacity : (oldElement.RenderTransform as TranslateTransform)?.X ?? 0;
        if (duration == TimeSpan.Zero && !Prefs.InstantMotion && !fades && (pointerFold || wasMoving))
            duration = TimeSpan.FromMilliseconds(visible ? 180 : 145);
        var animate = !top && !little && !WebsitePopup && !fullScreen && duration != TimeSpan.Zero;
        if (!animate || visible && !OverPage && foldingAway)
        {
            motionTicket++;
            foldingAway = false;
            sidebar.BeginAnimation(OpacityProperty, null);
            sidebar.RenderTransform = Transform.Identity;
            edgeColumn.BeginAnimation(OpacityProperty, null);
            edgeColumn.RenderTransform = Transform.Identity;
            stageCard.BeginAnimation(MarginProperty, null);
        }
        if (animate && changed)
        {
            motionTicket++;
            foldingAway = !visible && barHidden;
        }
        if (changed || !animate || !GlassActive) EndGlassFold();
        if (animate && changed && foldingAway && GlassActive && !fades)
            departingGlassWidth = leavingGlass;
        var glassSlide = departingGlassWidth > 0;
        if (OverPage || foldingAway)
        {
            var card = !glassSlide && FoldGesture.Floats(true, fullScreen, Prefs.PageCard, !top, Prefs.FloatingColumn);
            var gap = card ? Design.CardGap : 0;
            edgeColumn.Margin = new Thickness(gap);
            edgeColumn.CornerRadius = new CornerRadius(card ? Design.CardRadius : 0);
            // This surface overlays the page, so its opaque inner edge needs a
            // separator even when the underlying window uses desktop glass.
            var seam = !top && ShowColumnSeam(Prefs.PageCard, glassSlide, false);
            edgeColumn.BorderThickness = card ? new Thickness(1) : !seam ? new Thickness(0) :
                Prefs.SidebarOnRight ? new Thickness(1, 0, 0, 0) : new Thickness(0, 0, 1, 0);
            edgeColumn.Effect = card ? new DropShadowEffect { BlurRadius = 16, ShadowDepth = 3, Opacity = .16 } : null;
            edgeColumn.HorizontalAlignment = top ? HorizontalAlignment.Stretch :
                Prefs.SidebarOnRight ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            edgeColumn.VerticalAlignment = top ? VerticalAlignment.Top : VerticalAlignment.Stretch;
            edgeColumn.Width = top ? double.NaN : glassSlide ? departingGlassWidth : Math.Clamp(Prefs.SidebarWidth, Metrics.sideMin, Metrics.sideMax);
            edgeColumn.IsHitTestVisible = !foldingAway;
            if (glassSlide) edgeColumn.Background = Brushes.Transparent;
            else Design.Use(edgeColumn, Border.BackgroundProperty, Prefs.PageCard ? "Frame" : "Ground");
            Design.Use(edgeColumn, Border.BorderBrushProperty, "Hairline");
            if (top) edgeColumn.Child = MakeTopStrip();
            else
            {
                MakeSidebar();
                edgeColumn.Child = sidebar;
            }
            Grid.SetColumnSpan(edgeColumn, Math.Max(1, scene.ColumnDefinitions.Count));
            Panel.SetZIndex(edgeColumn, 3);
            scene.Children.Add(edgeColumn);
        }
        if (!changed || !animate) return;
        FrameworkElement element = OverPage || foldingAway ? edgeColumn : sidebar;
        var ticket = motionTicket;
        var travel = (Prefs.SidebarOnRight ? 1 : -1) * (glassSlide ? departingGlassWidth : Prefs.SidebarWidth + Design.CardGap * 2);
        var start = fades ? 0 : travel;
        var end = fades ? 1 : 0;
        var movement = new DoubleAnimation(wasMoving && element == oldElement ? before : visible ? start : end,
            visible ? end : start, duration)
        {
            EasingFunction = new QuadraticEase { EasingMode = visible ? EasingMode.EaseOut : EasingMode.EaseIn },
            FillBehavior = FillBehavior.HoldEnd
        };
        var beforeMargin = stageCard.Margin;
        stageCard.BeginAnimation(MarginProperty, null);
        var afterMargin = stageCard.Margin;
        if (Prefs.LiveColumnReflow && Prefs.SlidesColumn && !fades && oldColumnWidth != dockedColumnWidth)
        {
            var delta = oldColumnWidth - dockedColumnWidth;
            var fromMargin = wasMoving ? beforeMargin : Prefs.SidebarOnRight
                ? new Thickness(afterMargin.Left, afterMargin.Top, afterMargin.Right + delta, afterMargin.Bottom)
                : new Thickness(afterMargin.Left + delta, afterMargin.Top, afterMargin.Right, afterMargin.Bottom);
            stageCard.BeginAnimation(MarginProperty, new ThicknessAnimation(fromMargin, afterMargin, duration)
                { EasingFunction = movement.EasingFunction, FillBehavior = FillBehavior.Stop });
        }
        movement.Completed += (_, _) =>
        {
            if (closed || ticket != motionTicket) return;
            EndGlassFold();
            if (foldingAway)
            {
                foldingAway = false;
                edgeColumn.Child = null;
                scene.Children.Remove(edgeColumn);
            }
            element.RenderTransform = Transform.Identity;
            element.BeginAnimation(OpacityProperty, null);
        };
        element.BeginAnimation(OpacityProperty, null);
        element.RenderTransform = Transform.Identity;
        if (fades) element.BeginAnimation(OpacityProperty, movement);
        else
        {
            var slide = new TranslateTransform();
            element.RenderTransform = slide;
            if (glassSlide)
            {
                // Expose the same desktop material as the docked column. Move
                // only the page clip, leaving WebView2 at its final size.
                var reveal = new TranslateTransform();
                foldPageClip = new RectangleGeometry(new Rect(0, 0, scene.ActualWidth, scene.ActualHeight))
                    { Transform = reveal };
                page.Clip = foldPageClip;
                reveal.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(-travel, 0, duration)
                    { EasingFunction = movement.EasingFunction, FillBehavior = FillBehavior.Stop });
            }
            slide.BeginAnimation(TranslateTransform.XProperty, movement);
        }
    }

    private void UpdateFoldCorners()
    {
        var square = Prefs.SquareFolded && Prefs.Layout == TabLayout.Sidebar && RestingFolded && !fullScreen;
        windowCorners.Update(square, fullScreen);
    }
}

internal sealed partial class TabPage
{
    internal async Task ClearPageHover()
    {
        if (disposed || !visible || control.IsMouseCaptureWithin || Mouse.LeftButton == MouseButtonState.Pressed ||
            Mouse.RightButton == MouseButtonState.Pressed || Mouse.MiddleButton == MouseButtonState.Pressed) return;
        try
        {
            if (Core is { IsSuspended: false } core)
                await core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent",
                    """{"type":"mouseMoved","x":-1,"y":-1}""");
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or OperationCanceledException) { }
    }
}
