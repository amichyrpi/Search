using System.Runtime.InteropServices;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Threading;
using TabDropPoint = System.Drawing.Point;
using Forms = System.Windows.Forms;

namespace Search.Windows;

internal sealed partial class BrowserWindow
{
    private const string GroupDragFormat = "Search.Windows.Group";
    private (TabGroup Group, string Token)? activeGroupDrag;

    private void DragGroup(Button heading, TabGroup group, Func<DependencyObject, object, DragDropEffects, DragDropEffects> drag)
    {
        if (activeGroupDrag != null || !browser.Space.Groups.Contains(group)) return;
        var token = Guid.NewGuid().ToString("N");
        activeGroupDrag = (group, token);
        try { drag(heading, new DataObject(group.PinFolder ? PinFolderFormat : GroupDragFormat, token), DragDropEffects.Move); }
        finally { activeGroupDrag = null; }
    }

    private void AttachTabListDrop(ScrollViewer list, bool horizontal, TabRunPanel run)
    {
        (string Token, Point Point, RowDestination Destination)? pending = null;
        var scrolling = new DispatcherTimer(DispatcherPriority.Input, list.Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(20)
        };
        var edgeSince = 0L;
        var edgeDirection = 0;
        scrolling.Tick += (_, _) =>
        {
            if (!list.IsVisible || (activeTabDrag == null && activeGroupDrag == null))
            {
                StopScrolling();
                return;
            }
            var cursor = Forms.Cursor.Position;
            var point = list.PointFromScreen(new Point(cursor.X, cursor.Y));
            if (!new Rect(list.RenderSize).Contains(point))
            {
                StopScrolling();
                return;
            }
            var extent = horizontal ? list.ViewportWidth : list.ViewportHeight;
            var position = horizontal ? point.X : point.Y;
            var edge = Math.Min(44, extent / 3);
            var direction = position < edge ? -1 : position > extent - edge ? 1 : 0;
            if (edge <= 0 || direction == 0)
            {
                edgeDirection = 0;
                return;
            }
            var now = Environment.TickCount64;
            if (direction != edgeDirection) { edgeSince = now; edgeDirection = direction; }
            var proximity = 1 - Math.Clamp((direction < 0 ? position : extent - position) / edge, 0, 1);
            var distance = direction * (2 + 11 * proximity * proximity) * (1 + Math.Min(now - edgeSince, 800) / 800.0);
            var offset = horizontal ? list.HorizontalOffset : list.VerticalOffset;
            var next = Math.Clamp(offset + distance, 0, horizontal ? list.ScrollableWidth : list.ScrollableHeight);
            if (next == offset) return;
            pending = null;
            if (horizontal) list.ScrollToHorizontalOffset(next);
            else list.ScrollToVerticalOffset(next);
        };
        list.AllowDrop = true;
        list.PreviewDragOver += (_, args) =>
        {
            if (DraggedTab(args) != null || DraggedFolder(args) != null ||
                activeGroupDrag is { } group && args.Data.GetDataPresent(GroupDragFormat, false) &&
                args.Data.GetData(GroupDragFormat, false) as string == group.Token)
                scrolling.Start();
            Receive(args, commit: false);
        };
        list.PreviewDrop += (_, args) => { StopScrolling(); Receive(args, commit: true); };
        list.Unloaded += (_, _) => StopScrolling();

        void StopScrolling()
        {
            scrolling.Stop();
            edgeDirection = 0;
        }

        void Receive(DragEventArgs args, bool commit)
        {
            // Only the source window can authorize a cross-window transfer.
            // WPF otherwise advertises Move even for a pin that cannot leave.
            if (activeTabDrag == null && args.Data.GetDataPresent(TabDragFormat, false))
            {
                args.Effects = DragDropEffects.None;
                args.Handled = true;
                return;
            }
            if (args.Data.GetDataPresent(GroupDragFormat, false))
            {
                args.Handled = true;
                args.Effects = DragDropEffects.None;
                if (activeGroupDrag is not { } drag || drag.Group.PinFolder ||
                    args.Data.GetData(GroupDragFormat, false) as string != drag.Token ||
                    !browser.Space.Groups.Contains(drag.Group) || !args.AllowedEffects.HasFlag(DragDropEffects.Move)) return;
                args.Effects = DragDropEffects.Move;
                if (!commit) return;
                var slot = 0;
                foreach (var group in browser.Space.Groups)
                {
                    if (group.PinFolder || !shortcutRows.TryGetValue(group.Id, out var row) || !row.IsVisible) continue;
                    var point = args.GetPosition(row);
                    if (new Rect(row.RenderSize).Contains(point))
                    {
                        slot = browser.Space.Groups.Where(item => !item.PinFolder).TakeWhile(item => item != group).Count();
                        break;
                    }
                    if (group != drag.Group && (horizontal ? point.X >= row.ActualWidth / 2 : point.Y >= row.ActualHeight / 2))
                        slot++;
                }
                if (browser.MoveTabGroup(drag.Group, slot))
                {
                    DrawChrome();
                    app.Dirty();
                }
                return;
            }

            var previous = pending;
            pending = null;
            if (args.OriginalSource == run && DraggedTab(args) is { } moving && activeTabDrag is { } carry)
            {
                var point = args.GetPosition(run);
                var destination = commit && previous is { } shown && shown.Token == carry.Token && shown.Point == point
                    ? shown.Destination : GroupGapAt(run, point, moving)?.Destination;
                if (destination == null) return;
                args.Handled = true;
                args.Effects = args.AllowedEffects & DragDropEffects.Move;
                if (!commit) pending = (carry.Token, point, destination.Value);
                else if (args.Effects != DragDropEffects.None)
                {
                    if (!browser.PlaceTab(moving, destination.Value))
                        args.Effects = DragDropEffects.None;
                    else { DrawChrome(); app.Dirty(); }
                }
                return;
            }

            // Do not turn internal row moves into searches. Defer text retrieval
            // until release, and leave editable fields to WPF.
            if (args.Data.GetDataPresent(TabDragFormat, false) || args.Data.GetDataPresent(PinFolderFormat, false) ||
                args.Data.GetDataPresent(DataFormats.FileDrop) || args.OriginalSource is TextBox) return;
            var link = args.Data.GetDataPresent(AddressFieldMenu.InternetShortcut, false);
            if (!link && !args.Data.GetDataPresent(DataFormats.UnicodeText)) return;
            args.Handled = true;
            args.Effects = args.AllowedEffects.HasFlag(DragDropEffects.Copy) ? DragDropEffects.Copy :
                args.AllowedEffects & DragDropEffects.Link;
            if (!commit || args.Effects == DragDropEffects.None) return;
            var text = AddressFieldMenu.Read(() => args.Data, preferLink: true);
            var target = link ? Address.Pasted(text) : Address.DroppedText(text, Prefs.Engine);
            if (target is not { Scheme: "https" or "http" }) { args.Effects = DragDropEffects.None; return; }
            OpenTab(target.AbsoluteUri, isPrivate: PrivateWindow || Active?.Private == true);
        }
    }

    private const string TabDragFormat = "Search.Windows.Tab";
    private (Tab Tab, string Token)? activeTabDrag;
    internal Tab? LiftedTab { get; private set; }

    // Selecting rebuilds the strip, replacing the pressed button. Keep this
    // gesture on the window until release so it cannot click the new button.
    private void SelectOnPress(Tab tab, Point origin)
    {
        var previous = Active;
        Select(tab);
        if (closed || Active != tab || !CaptureMouse()) return;
        PreviewMouseMove += Move;
        PreviewMouseUp += Release;
        LostMouseCapture += Lost;
        Deactivated += End;

        void Move(object sender, MouseEventArgs args)
        {
            if (args.LeftButton != MouseButtonState.Pressed || Active != tab) { End(); return; }
            var delta = args.GetPosition(this) - origin;
            if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            args.Handled = true;
            End();
            // A carried tab can split with the page visible before the press.
            if (!tab.IsPin && previous != null && browser.Space.Tabs.Contains(previous))
                Select(previous, focus: false);
            UpdateLayout();
            if (VisibleTabButton(tab) is { } button) DragTab(button, tab);
        }
        void Release(object sender, MouseButtonEventArgs args)
        {
            if (args.ChangedButton != MouseButton.Left) return;
            args.Handled = true;
            End();
        }
        void Lost(object sender, MouseEventArgs args)
        {
            if (args.OriginalSource == this) End();
        }
        void End(object? sender = null, EventArgs? args = null)
        {
            PreviewMouseMove -= Move;
            PreviewMouseUp -= Release;
            LostMouseCapture -= Lost;
            Deactivated -= End;
            if (IsMouseCaptured) ReleaseMouseCapture();
        }
    }

    private void DragTab(Button button, Tab tab) => DragTab(button, tab, () => Forms.Cursor.Position,
        (source, data) => DragDrop.DoDragDrop(source, data, DragDropEffects.Move), WindowAtTabDrop);

    private void DragTab(Button button, Tab tab, Func<TabDropPoint> pointer,
        Func<Button, DataObject, DragDropEffects> drag, Func<TabDropPoint, BrowserWindow?> windowAt)
    {
        var space = browser.Space;
        if (activeTabDrag != null || !space.Tabs.Contains(tab)) return;
        HideHoverCards();
        var canLeave = !tab.IsPin && !Transient && !little && !PrivateWindow;
        var cancelled = false;
        var liftedAtRelease = false;
        TabDropPoint? release = null;
        DragDropEffects effect;
        var initialPair = space.Splits.Find(split => split.Contains(tab.Id))?.ToArray();
        var rowCenter = button.PointToScreen(new Point(button.ActualWidth / 2, button.ActualHeight / 2));
        bool StillHere()
        {
            if (closed || browser.Space != space || !space.Tabs.Contains(tab)) return false;
            var pair = space.Splits.Find(split => split.Contains(tab.Id));
            return initialPair == null ? pair == null : pair?.SequenceEqual(initialPair) == true;
        }

        bool Lifted(TabDropPoint at)
        {
            var point = PointFromScreen(new Point(at.X, at.Y));
            const double slack = 8;
            if (top) return point.X < 0 || point.X >= ActualWidth || point.Y < 0 ||
                point.Y > PointFromScreen(rowCenter).Y + button.ActualHeight / 2 + slack;
            if (!sidebar.IsVisible || point.Y < 0 || point.Y >= ActualHeight) return true;
            var local = TranslatePoint(point, sidebar);
            return local.X < -sidebar.Margin.Left - slack ||
                local.X > sidebar.ActualWidth + sidebar.Margin.Right + slack;
        }

        using (var preview = new TabDragPreview(this, tab, pointer()))
        {
            var sourceOpacity = button.Opacity;
            void ShowAt(TabDropPoint at)
            {
                var lifted = Lifted(at);
                LiftedTab = lifted && canLeave ? tab : null;
                if (lifted && !canLeave) preview.Hide();
                else preview.Move(at, lifted);
            }
            void Continue(object sender, QueryContinueDragEventArgs args)
            {
                cancelled |= args.EscapePressed || args.Action == DragAction.Cancel || !StillHere();
                if (cancelled)
                {
                    LiftedTab = null;
                    preview.Hide();
                    args.Action = DragAction.Cancel;
                    args.Handled = true;
                }
                else if (!args.KeyStates.HasFlag(DragDropKeyStates.LeftMouseButton))
                {
                    release = pointer();
                    liftedAtRelease = Lifted(release.Value);
                }
            }

            void Follow(object sender, GiveFeedbackEventArgs args)
            {
                if (!StillHere())
                {
                    cancelled = true;
                    LiftedTab = null;
                    preview.Hide();
                    return;
                }
                var at = pointer();
                var target = windowAt(at);
                var transfers = canLeave && target != null && target != this &&
                    AcceptsWindowMove(browser.WindowDragTabs(tab), target);
                var insertion = target == this || transfers ? target?.TabInsertionAt(tab, at, transfers) : null;
                ShowAt(at);
                preview.ShowInsertion(insertion);
                var accepts = insertion != null || transfers || LiftedTab != null && CanTearOffAt(tab, at, target);
                if (!accepts) return;
                Mouse.SetCursor(Cursors.Arrow);
                args.UseDefaultCursors = false;
                args.Handled = true;
            }

            button.QueryContinueDrag += Continue;
            button.GiveFeedback += Follow;
            try
            {
                var token = Guid.NewGuid().ToString("N");
                activeTabDrag = (tab, token);
                button.SetCurrentValue(OpacityProperty, sourceOpacity * .45);
                ShowAt(pointer());
                effect = drag(button, new DataObject(TabDragFormat, token));
            }
            finally
            {
                activeTabDrag = null;
                LiftedTab = null;
                button.QueryContinueDrag -= Continue;
                button.GiveFeedback -= Follow;
                button.SetCurrentValue(OpacityProperty, sourceOpacity);
                ClearStageDrop();
                clearSidebarDrop?.Invoke();
            }
        }

        if (!canLeave || cancelled || release is not { } drop || !StillHere()) return;
        var destination = windowAt(drop);
        if (destination != null && destination != this)
            _ = MoveToExistingWindow(browser.WindowDragTabs(tab), destination, tab, drop);
        else if (liftedAtRelease && effect == DragDropEffects.None && CanTearOffAt(tab, drop, destination))
            MoveToWindow(tab, drop);
    }

    private Tab? DraggedTab(DragEventArgs args) =>
        activeTabDrag is { } drag && args.Data.GetData(TabDragFormat, autoConvert: false) as string == drag.Token &&
        browser.Space.Tabs.Contains(drag.Tab) ? drag.Tab : null;

    private bool CanTearOffAt(Tab tab, TabDropPoint drop, BrowserWindow? destination)
    {
        if (!browser.CanTearOff(browser.WindowDragTabs(tab), existingWindow: false)) return false;
        var screen = new Point(drop.X, drop.Y);
        var point = PointFromScreen(screen);
        if (!new Rect(RenderSize).Contains(point)) return destination == null;
        if (destination != this || InputHitTest(point) is not Visual hit ||
            hit != stageCard && !stageCard.IsAncestorOf(hit)) return false;

        // A tab pulled out over its own page can leave even in a maximized window.
        // Leave room for small movements along the edge nearest the tab strip.
        const double slack = 8;
        var page = stageCard.PointFromScreen(screen);
        return top ? page.Y > slack : Prefs.SidebarOnRight ? page.X < stageCard.ActualWidth - slack : page.X > slack;
    }

    private static BrowserWindow? WindowAtTabDrop(TabDropPoint at)
    {
        const uint root = 2;
        var handle = TabDropRoot(TabDropWindowAt(at), root);
        return handle == 0 ? null : HwndSource.FromHwnd(handle)?.RootVisual as BrowserWindow;
    }

    private bool CanMoveDraggedTab(Tab tab, BrowserWindow destination) => destination != this &&
        !closed && !Transient && !little && !tab.IsPin && browser.Space.Tabs.Contains(tab) &&
        !destination.closed && !destination.Transient && !destination.little && browser.CanTearOff(browser.WindowDragTabs(tab), existingWindow: true) &&
        PrivateWindow == destination.PrivateWindow && browser.Space.SharesStore(destination.browser.Space) &&
        !destination.browser.Space.Tabs.Exists(item => item.Id == tab.Id);

    internal bool MoveDraggedTab(Tab tab, BrowserWindow destination, TabDropPoint drop)
    {
        if (!CanMoveDraggedTab(tab, destination)) return false;
        var space = destination.browser.Space;
        var moving = browser.WindowDragTabs(tab);
        if (!moving.All(CanTransferTab) || !CanMoveDraggedTab(tab, destination) || destination.browser.Space != space ||
            !moving.SequenceEqual(browser.WindowDragTabs(tab))) return false;
        var (slot, group) = destination.TabDropSlot(tab, drop);
        if (!TransferTabPages(moving, destination)) return false;
        DetachMovedTabs(moving, leaveBlank: true);
        destination.AcceptMovedTabs(moving, tab, slot, group, fromDrag: true);
        destination.Activate();
        return true;
    }

    private (int Slot, Guid? Group) TabDropSlot(Tab arriving, TabDropPoint drop)
    {
        var space = browser.Space;
        var screen = new Point(drop.X, drop.Y);
        if (IsLoaded && InputHitTest(PointFromScreen(screen)) is Visual hit &&
            TabRowAt(hit, screen, looseOnly: true) is { } location)
        {
            var (target, _, after) = location;
            var group = target.GroupId;
            var split = space.Splits.Find(ids => ids.Contains(target.Id));
            // A drop beside a split keeps the target's members together.
            // Private tabs stay outside groups, including the group under the pointer.
            bool InRun(Tab item) => group != null && arriving.Private ? item.GroupId == group :
                split?.Contains(item.Id) ?? item == target;
            var index = after ? space.Tabs.FindLastIndex(InRun) + 1 : space.Tabs.FindIndex(InRun);
            return (index, arriving.Private ? null : group);
        }
        return (space.Tabs.Count, null);
    }

    private (Tab Tab, FrameworkElement Row, bool After)? TabRowAt(Visual hit, Point screen, bool looseOnly = false)
    {
        foreach (var tab in browser.Space.Tabs)
        {
            if (looseOnly && tab.IsPin) continue;
            if (!shortcutRows.TryGetValue(tab.Id, out var row) || hit != row && !row.IsAncestorOf(hit)) continue;
            var position = row.PointFromScreen(screen);
            return (tab, row, TabRowPlacement(tab, row, position).After);
        }
        return null;
    }

    // The pair is one reorder target even though each half has its own
    // button. Compare against its rendered middle for both marker and drop.
    private (Tab Edge, bool After) TabRowPlacement(Tab tab, FrameworkElement row, Point point)
    {
        var bounds = new Rect(row.RenderSize);
        var members = tab.IsPin ? null : SplitRowMembers(tab);
        if (members != null)
            foreach (var member in members)
            {
                if (shortcutRows.GetValueOrDefault(member.Id) is not { IsVisible: true } part) continue;
                bounds.Union(new Rect(part.TranslatePoint(new Point(), row), part.RenderSize));
            }
        var after = top ? point.X > bounds.X + bounds.Width / 2 : point.Y > bounds.Y + bounds.Height / 2;
        return (members == null ? tab : after ? members[^1] : members[0], after);
    }

    // Resolve only the exposed spaces between rows. A direct hit on a
    // button retains the usual reorder, split and pin behavior.
    private (RowDestination Destination, TabInsertion Line)? GroupGapAt(TabRunPanel run, Point point, Tab moving)
    {
        if (run.Bands.Count == 0 || moving.IsPin || !new Rect(run.RenderSize).Contains(point)) return null;
        var axis = top ? point.X : point.Y;
        var first = run.BandBounds(run.Bands[0]);
        if (axis < (top ? first.Left : first.Top)) return null;
        var frames = new List<RowFrame>();
        foreach (var band in run.Bands)
        {
            var bounds = run.BandBounds(band);
            var title = band.Heading;
            frames.Add(new(band.Group.Id, band.Group.Id, new(bounds.Left, bounds.Top,
                top ? title.ActualWidth : bounds.Width, top ? bounds.Height : title.ActualHeight), band.Group.Collapsed));
        }
        foreach (var tab in browser.Space.Tabs)
        {
            if (tab.IsPin || !shortcutRows.TryGetValue(tab.Id, out var row) || !run.IsAncestorOf(row)) continue;
            var start = row.TranslatePoint(new Point(), run);
            frames.Add(new(tab.Id, tab.GroupId, new(start.X, start.Y, row.ActualWidth, row.ActualHeight)));
        }
        var resolved = RowPlacement.Resolve(frames, moving.Id, point.X, point.Y, !top, icons ? 0 : 14);
        if (resolved is not { } place || moving.Private && place.Destination.Group != null ||
            !shortcutRows.TryGetValue(place.Line, out var line)) return null;
        return (place.Destination, new(line, place.After, top));
    }

    private readonly record struct TabInsertion(FrameworkElement Row, bool After, bool Across);

    private TabInsertion? TabInsertionAt(Tab moving, TabDropPoint at, bool transfers)
    {
        var screen = new Point(at.X, at.Y);
        if (!IsLoaded || InputHitTest(PointFromScreen(screen)) is not Visual hit) return null;
        if (!transfers && hit is TabRunPanel run) return GroupGapAt(run, run.PointFromScreen(screen), moving)?.Line;
        if (TabRowAt(hit, screen) is { } location)
        {
            var (target, row, after) = location;
            if (target == moving || target.IsPin || moving.SharedPinUrl != null) return null;
            var movesSplit = !transfers && !moving.IsPin && browser.Space.Splits.Exists(ids => ids.Contains(moving.Id));
            if (movesSplit && !browser.CanMoveSplitRow(moving, target) && !browser.CanDropOnTab(moving, target)) return null;
            // A settled column split replaces the row content with a two-pane preview.
            if (row is Button { Content: System.Windows.Controls.Primitives.UniformGrid { IsHitTestVisible: false } }) return null;
            if (!target.IsPin && SplitRowMembers(target) is { } split)
            {
                var edge = after ? split[^1].Id : split[0].Id;
                if (shortcutRows.GetValueOrDefault(edge) is { IsVisible: true } outerRow) row = outerRow;
            }
            return new TabInsertion(row, after, top);
        }

        // The New Tab button and the empty tail also accept loose tabs at the end of the run.
        if (tabScroller == null || !tabScroller.IsAncestorOf(hit) || moving.SharedPinUrl != null) return null;
        for (var item = hit; item != null && item != tabScroller; item = VisualTreeHelper.GetParent(item) as Visual)
        {
            if (item is FrameworkElement element && element.ReadLocalValue(AllowDropProperty) is true)
                return shortcutRows.ContainsValue(element) ? null : new TabInsertion(element, false, top);
        }
        return null;
    }

    private bool CanTransferTab(Tab tab)
    {
        if (closed || !browser.Space.Tabs.Contains(tab)) return false;
        if (web.GetValueOrDefault(tab.Id) is { } current && PageFillsScreen(current))
        {
            Status("Exit full screen before moving this page.");
            return false;
        }
        var space = browser.Space;
        return CanCloseDocument(tab) && !closed && browser.Space == space && space.Tabs.Contains(tab);
    }

    private bool TransferTabPages(Tab[] tabs, BrowserWindow destination)
    {
        if (tabs.Length == 0 || tabs.Any(tab => destination.web.ContainsKey(tab.Id) ||
            destination.privateSites.ContainsKey(tab.Id) || destination.browser.Space.Tabs.Exists(t => t.Id == tab.Id)))
            return false;

        // Move every native controller before changing either tab list. If one
        // can't be reparented, the original windows still own the whole selection.
        var moved = new List<TabPage>();
        foreach (var tab in tabs)
        {
            if (web.GetValueOrDefault(tab.Id) is not { Core: not null } page) continue;
            if (!page.ReparentWebView(destination))
            {
                foreach (var previous in moved) previous.ReparentWebView(this);
                Status("The page couldn't be moved to another window.");
                return false;
            }
            moved.Add(page);
        }
        foreach (var tab in tabs) TransferTabPage(tab, destination);
        return true;
    }

    private void TransferTabPage(Tab tab, BrowserWindow destination)
    {
        if (web.GetValueOrDefault(tab.Id) is { } page)
        {
            var live = page.Core != null;
            web.Remove(tab.Id);
            ForgetFloatingVideo(page);
            page.CancelSwipe();
            if (page.View.Parent is Border host) host.Child = null;
            if (live)
            {
                page.TransferTo(destination);
                destination.EnsureSwipeInput();
                destination.web.Add(tab.Id, page);
            }
            else page.Dispose();
        }
        if (privateSites.Remove(tab.Id, out var local)) destination.privateSites.Add(tab.Id, local);
    }

    private void DetachMovedTabs(Tab[] tabs, bool leaveBlank)
    {
        DismissOverlay();
        ReleaseFind();
        CancelPageCapture();
        // Remove the front page last so neighbours being moved never wake.
        foreach (var item in tabs.OrderBy(item => item == Active))
        {
            CloseStack(item.Id);
            TidyTitleClosed(item);
            RemoveDocument(item);
            ForgetSwitcherPreview(item.Id);
            browser.CloseOne(item, remember: false);
        }
        if (Active == null)
        {
            if (!leaveBlank && (PrivateWindow || Transient || !browser.KeepsEmptyTab && tabs.All(item => item.Url == Address.Blank)))
            {
                CloseRequested();
                return;
            }
            browser.Open();
        }
        Draw();
    }

    private void AcceptMovedTabs(Tab[] tabs, Tab carried, int slot, Guid? group, bool fromDrag, bool replaceBlank = false)
    {
        DismissOverlay();
        ReleaseFind();
        ClosePeek();
        foreach (var tab in tabs)
        {
            tab.GroupId = group;
            tab.OpenedFrom = tab.LinkOpener = null;
            // Each arriving mirrored page is a new member of this window.
            if (fromDrag && MirrorsTabs) tab.TwinId = null;
        }
        var blanks = replaceBlank ? browser.Space.Tabs.Where(tab => !tab.IsPin).ToArray() : [];
        browser.Space.Tabs.InsertRange(slot, tabs);
        browser.Select(carried);
        if (blanks.Length > 0 && blanks.All(tab => tab.Url == Address.Blank && tab.Draft.Length == 0 && tab.Name == null &&
            tab.GroupId == null && !web.ContainsKey(tab.Id) && !browser.Space.Splits.Any(split => split.Contains(tab.Id))))
            foreach (var blank in blanks) browser.CloseOne(blank, remember: false);
        Draw();
        app.Dirty();
    }

    [DllImport("user32.dll", EntryPoint = "WindowFromPoint")]
    private static extern nint TabDropWindowAt(TabDropPoint point);

    [DllImport("user32.dll", EntryPoint = "GetAncestor")]
    private static extern nint TabDropRoot(nint window, uint flags);

    private sealed class TabInsertionAdorner : Adorner
    {
        internal TabInsertion Placement { get; }
        private readonly Brush fill;

        internal TabInsertionAdorner(TabInsertion placement) : base(placement.Row)
        {
            Placement = placement;
            IsHitTestVisible = false;
            fill = ((Brush)placement.Row.FindResource("Ink")).CloneCurrentValue();
            if (!SystemParameters.HighContrast) fill.Opacity *= .35;
            fill.Freeze();
        }

        protected override void OnRender(DrawingContext drawing)
        {
            var size = AdornedElement.RenderSize;
            const double thickness = 3, inset = 5;
            var slot = Placement.Across
                ? new Rect(Placement.After ? Math.Max(0, size.Width - thickness) : 0, inset,
                    thickness, Math.Max(0, size.Height - 2 * inset))
                : new Rect(inset, Placement.After ? Math.Max(0, size.Height - thickness) : 0,
                    Math.Max(0, size.Width - 2 * inset), thickness);
            drawing.DrawRoundedRectangle(fill, null, slot, 1.5, 1.5);
        }
    }

    private sealed class TabDragPreview : IDisposable
    {
        private readonly HwndSource source;
        private readonly Size size;
        private string? monitor;
        private DpiScale scale;
        private Int32Rect bounds;
        private AdornerLayer? insertionLayer;
        private TabInsertionAdorner? insertion;

        internal TabDragPreview(BrowserWindow owner, Tab tab, TabDropPoint start)
        {
            var title = Design.Text(TidyTitles.OwnTitle(tab), "Ink", 12);
            title.TextTrimming = TextTrimming.CharacterEllipsis;
            title.VerticalAlignment = VerticalAlignment.Center;
            var row = new DockPanel();
            var mark = owner.MakeTabBadge(tab);
            mark.Margin = new Thickness(0, 0, 7, 0);
            DockPanel.SetDock(mark, Dock.Left);
            row.Children.Add(mark);
            row.Children.Add(title);
            var card = new Border
            {
                Child = row, CornerRadius = new CornerRadius(9), Padding = new Thickness(8, 0, 8, 0),
                Width = 180, Height = 30, BorderThickness = new Thickness(1),
                Background = (Brush)owner.FindResource("Ground"), BorderBrush = (Brush)owner.FindResource("Hairline"),
                IsHitTestVisible = false, UseLayoutRounding = true
            };
            row.Resources["Ink"] = owner.FindResource("Ink");
            row.Resources["Muted"] = owner.FindResource("Muted");
            card.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            size = card.DesiredSize;

            const int noActivate = 0x08000000, toolWindow = 0x00000080, transparent = 0x00000020;
            source = new HwndSource(new HwndSourceParameters("Search tab drag preview")
            {
                WindowStyle = unchecked((int)0x80000000), // WS_POPUP.
                ExtendedWindowStyle = noActivate | toolWindow | transparent,
                UsesPerPixelOpacity = true, PositionX = start.X, PositionY = start.Y, Width = 1, Height = 1
            });
            source.AddHook(HitTest);
            source.RootVisual = card;
        }

        private static nint HitTest(nint window, int message, nint wParam, nint lParam, ref bool handled)
        {
            if (message != 0x0084) return 0; // WM_NCHITTEST.
            handled = true;
            return -1; // HTTRANSPARENT.
        }

        internal void Hide()
        {
            ShowInsertion(null);
            if (bounds.IsEmpty) return;
            bounds = Int32Rect.Empty;
            ShowHoverHwnd(source.Handle, 0, 0, 0, 0, 0, 0x0080 | 0x0010 | 0x0007); // SWP_HIDEWINDOW
        }

        internal void Move(TabDropPoint at, bool lifted)
        {
            if (source.RootVisual is Border card) card.Opacity = lifted ? 1 : .85;
            var screen = Forms.Screen.FromPoint(at);
            if (monitor != screen.DeviceName)
            {
                // Before SetWindowPos the preview HWND still reports the
                // previous display's scale. Use the pointer's display now.
                scale = DropScale(screen);
                monitor = screen.DeviceName;
            }
            var frame = TabDropBounds(screen.Bounds, at, size, scale, new Point(30, size.Height / 2));
            var next = new Int32Rect(frame.X, frame.Y, frame.Width, frame.Height);
            if (next == bounds) return;
            bounds = next;
            const uint show = 0x0040, noActivate = 0x0010;
            ShowHoverHwnd(source.Handle, -1, frame.X, frame.Y, frame.Width, frame.Height, show | noActivate);
        }

        internal void ShowInsertion(TabInsertion? placement)
        {
            if (placement == insertion?.Placement) return;
            if (insertion != null) insertionLayer?.Remove(insertion);
            insertion = null;
            insertionLayer = null;
            if (placement is not { } slot || AdornerLayer.GetAdornerLayer(slot.Row) is not { } layer) return;
            insertionLayer = layer;
            insertion = new TabInsertionAdorner(slot);
            layer.Add(insertion);
        }

        public void Dispose()
        {
            ShowInsertion(null);
            source.Dispose();
        }
    }
}
