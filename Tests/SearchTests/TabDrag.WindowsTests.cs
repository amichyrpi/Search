using System.Reflection;
using System.Windows.Automation;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Threading;
using ScreenPoint = System.Drawing.Point;
using Forms = System.Windows.Forms;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseRoutedTabDrag(App app, string origin, CancellationToken token)
    {
        var prefs = app.Prefs;
        var saved = (prefs.Layout, prefs.Sidebar, prefs.SidebarOnRight, prefs.HideSidebarUntilHover,
            prefs.MirrorsTabs, prefs.SplitsOnDrop, prefs.TabsOutPinless, prefs.Welcomed);
        prefs.Sidebar = SidebarState.Full;
        prefs.SidebarOnRight = prefs.HideSidebarUntilHover = prefs.MirrorsTabs = false;
        prefs.Welcomed = true;
        var native = Environment.GetEnvironmentVariable("SEARCH_SMOKE_TAB_DRAG_NATIVE") == "1";
        try
        {
            foreach (var layout in new[] { TabLayout.Sidebar, TabLayout.AcrossTop })
            {
                prefs.Layout = layout;
                if (native)
                {
                    await StageAcrossWindows();
                    continue;
                }
                if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_TAB_DRAG") == "1")
                    await ExerciseTabMonitor(app, origin, space => Present(space), token);
                await ExerciseSidebarPress(app, origin, space => Present(space, width: 1300), token);
                await ExerciseRowCarry(app, space => Present(space, width: 1300), token);
                await ExerciseTabSelectionDrag(app, space => Present(space, width: 1300), token);
                await RowDrop(enabled: false, SplitSide.Right, settle: true);
                await RowDrop(enabled: true, SplitSide.Right, settle: true);
                if (layout == TabLayout.Sidebar)
                {
                    await ExercisePairSeparation(app, space => Present(space), token);
                    await ExerciseNoisyRehome(origin, space => Present(space), token);
                    await ExercisePeekBeyond(app, origin, space => Present(space), token);
                    await ExercisePeekSkeleton(app, origin, space => Present(space), token);
                    await ExerciseGroupWindow(app, origin, space => Present(space), token);
                    await ExerciseWindowMove(app, origin, space => Present(space), token);
                    await ExerciseTabNavigation(app, origin, space => Present(space), token);
                    await ExercisePinFolderColumn(app, space => Present(space), token);
                    await ExerciseSidebarMerge(app, space => Present(space), token);
                    await CarryInColumn(pair: false, folded: false);
                    await CarryInColumn(pair: true, folded: false);
                    await CarryInColumn(pair: false, folded: true);
                    await ExerciseSidebarSplitDrag(app, space => Present(space, width: 1300), token);
                    await RowDrop(enabled: true, SplitSide.Left, settle: true);
                    await RowDrop(enabled: true, SplitSide.Right, settle: false);
                }
                await GroupHeadingDrop();
                await GroupBands();
                await StageSplit();
                await StageAcrossWindows();
                if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_TAB_DRAG") == "1")
                    foreach (var screen in Forms.Screen.AllScreens.Where(s => !s.Primary))
                        await StageAcrossWindows(screen);
                await PickedAcrossWindows();
                await TearOff(pinless: false);
                await TearOff(pinless: true);
            }
        }
        finally
        {
            (prefs.Layout, prefs.Sidebar, prefs.SidebarOnRight, prefs.HideSidebarUntilHover,
                prefs.MirrorsTabs, prefs.SplitsOnDrop, prefs.TabsOutPinless, prefs.Welcomed) = saved;
        }

        async Task CarryInColumn(bool pair, bool folded)
        {
            prefs.HideSidebarUntilHover = folded;
            prefs.SplitsOnDrop = true;
            var rows = Enumerable.Range(0, 10).Select(i => new Tab { Name = $"Carried row {i}" }).ToArray();
            var space = new Workspace { Tabs = [.. rows], ActiveId = rows[0].Id };
            if (pair) space.Splits.Add([rows[2].Id, rows[3].Id]);
            var window = Present(space);
            try
            {
                await Idle(window, token);
                if (folded)
                {
                    window.ShowEdgeColumn(true);
                    await Idle(window, token);
                    Check(window.IsFloatingColumn, "The hovering column covers the page.");
                }
                var moving = rows[2];
                var destination = pair ? 4 : rows.Length - 1;
                var source = TabRow(window, moving);
                var target = TabRow(window, rows[destination]);
                var first = DragPoint(source, .3, .5);
                var last = DragPoint(target, .3, .84);
                Drag(window, moving, route =>
                {
                    if (folded)
                    {
                        route.Over(window, window.DragStagePoint(.95, .5));
                        SettleTabDrag();
                        Check(window.ZonePreview.Edge == SplitEdge.Right, "A floating column leaves the uncovered page available to split.");
                        foreach (var now in new[] { 0, 1000 })
                            window.UpdateFoldPointer(new Point(), 900, 2, true, false, true, now).GetAwaiter().GetResult();
                        Check(window.IsFloatingColumn, "The column survives a drag past its normal dismissal delay.");
                    }
                    var steps = pair ? 6 : 60;
                    for (int step = 1; step <= steps; step++)
                    {
                        route.Over(window, new ScreenPoint(last.X, first.Y + (last.Y - first.Y) * step / steps));
                        Check(space.Tabs.SequenceEqual(rows) && TabRow(window, moving) == source &&
                            TabRow(window, rows[destination]) == target && window.Active == rows[0],
                            "Row drag feedback keeps the original tab order, selection and live controls.");
                    }
                    SettleTabDrag();
                    Check(BrowserWindow.DragInsertionOn(target) == true && window.ZonePreview.Edge == null,
                        $"Column marker over page (pair={pair}, folded={folded}, mark={BrowserWindow.DragInsertionOn(target)}, edge={window.ZonePreview.Edge}, pos={last}, bounds={window.ActualHeight}).");
                    route.Release();
                });
                var end = pair ? 4 : 3;
                var expected = rows[..2].Concat(rows[end..(destination + 1)]).Concat(rows[2..end]).Concat(rows[(destination + 1)..]);
                Check(space.Tabs.SequenceEqual(expected) && (pair
                        ? space.Splits.Single().SequenceEqual(new[] { rows[2].Id, rows[3].Id })
                        : space.Splits.Count == 0),
                    "Release commits one reorder with the carried row intact and no incidental split.");
                if (folded)
                {
                    await window.UpdateFoldPointer(new Point(), 900, 2, true, false, false, 2000);
                    await window.UpdateFoldPointer(new Point(), 900, 2, true, false, false, 3000);
                    await Idle(window, token);
                    Check(!window.IsFloatingColumn, "The column can fold again once the drag ends.");
                }
            }
            finally
            {
                window.CloseRequested();
                prefs.HideSidebarUntilHover = false;
            }
        }

        async Task GroupBands()
        {
            var a = new TabGroup { Name = "First", FolderColour = 2 };
            var b = new TabGroup { Name = "Second", FolderColour = 4 };
            var one = new Tab { Name = "First page", Url = origin + "/group-first", GroupId = a.Id };
            var two = new Tab { Name = "Second page", Url = origin + "/group-second", GroupId = b.Id };
            var loose = new Tab { Name = "Outside", Url = origin + "/outside" };
            var space = new Workspace { Tabs = [one, two, loose], ActiveId = one.Id, Groups = [a, b] };
            var window = Present(space, width: 1300);
            var prior = prefs.ShowGroupColourBelowTabs;
            BrowserWindow.TabRunPanel Panel() => VisualChildren(window).OfType<BrowserWindow.TabRunPanel>()
                .Single(panel => panel.IsVisible && panel.Bands.Count == 2);
            try
            {
                await WaitFor(window.GetPage(one), "/group-first", token);
                await Idle(window, token);
                var panel = Panel();
                var band = panel.Bands[0];
                var rect = panel.BandBounds(band);
                var next = panel.BandBounds(panel.Bands[1]);
                Check(band.Fill is SolidColorBrush brush && brush.Color == BrowserWindow.ParseColor(SpacePalette.Colour(2)) &&
                    brush.Opacity == (Design.IsDark(prefs.Look) ? .11 : .07), "Group uses the chosen space color and wash strength.");
                if (prefs.Layout == TabLayout.AcrossTop)
                {
                    Check(rect.Height == 28 && Math.Abs(next.Left - rect.Right - 10) < 1 &&
                        rect.Contains(TabRow(window, one).TranslatePoint(new Point(4, 4), panel)),
                        $"The 28 point band spans the group and leaves ten points before the next. {rect}, {next}");
                }
                else
                {
                    Check(TabRow(window, one).Margin.Left == 14 && TabRow(window, one).Margin.Right == 4,
                        "The column keeps a member gutter and color inset.");
                    prefs.ShowGroupColourBelowTabs = true;
                    window.RefreshPreferences();
                    await Idle(window, token);
                    panel = Panel();
                    var bottom = TabRow(window, one);
                    Check(Math.Abs(panel.BandBounds(panel.Bands[0]).Bottom -
                        bottom.TranslatePoint(new Point(0, bottom.ActualHeight), panel).Y - 4) < 1,
                        "Show group color below extends the wash four points.");
                    prefs.Sidebar = SidebarState.Icons;
                    window.RefreshPreferences();
                    await Idle(window, token);
                    Check(Panel().Bands.All(item => item.Bracket), "Expanded icon groups have a leading bracket.");
                    prefs.Sidebar = SidebarState.Full;
                    window.RefreshPreferences();
                    await Idle(window, token);
                }
                panel = Panel();
                rect = panel.BandBounds(panel.Bands[0]);
                next = panel.BandBounds(panel.Bands[1]);
                var point = prefs.Layout == TabLayout.AcrossTop
                    ? new Point((rect.Right + next.Left) / 2, rect.Top + 12)
                    : new Point(6, TabRow(window, one).TranslatePoint(new Point(0, 12), panel).Y);
                var here = panel.PointToScreen(point);
                Drag(window, one, drag =>
                {
                    Check(drag.Over(window, new((int)Math.Round(here.X), (int)Math.Round(here.Y))) == DragDropEffects.Move,
                        "The exposed gutter accepts a drag out of a group.");
                    drag.Release();
                });
                await Idle(window, token);
                Check(!space.Groups.Contains(a) && one.GroupId == null && space.Tabs.SequenceEqual([two, one, loose]) &&
                    space.Active == one, "The gutter drops before the first loose tab and removes the last member's empty group.");
            }
            finally
            {
                prefs.Sidebar = SidebarState.Full;
                prefs.ShowGroupColourBelowTabs = prior;
                if (!window.IsClosed) window.CloseRequested();
            }
        }

        async Task GroupHeadingDrop()
        {
            var a = new TabGroup { Name = "First" };
            var b = new TabGroup { Name = "Second" };
            var one = new Tab { Name = "First page", Url = origin + "/group-first", GroupId = a.Id };
            var two = new Tab { Name = "Second page", Url = origin + "/group-second", GroupId = b.Id };
            var space = new Workspace { Tabs = [one, two], ActiveId = one.Id, Groups = [a, b] };
            var window = Present(space, width: 1300);
            Button Heading(TabGroup group) => VisualChildren(window).OfType<Button>().Single(button =>
                AutomationProperties.GetAutomationId(button) == "SectionHeading-" + group.Id);
            try
            {
                await WaitFor(window.GetPage(one), "/group-first", token);
                await Idle(window, token);
                var first = Heading(a);
                var target = DragPoint(Heading(b), .5, .5);
                window.DragTestGroup(first, a, data =>
                {
                    var drag = new RoutedOleDrag(DragPoint(first, .5, .5));
                    drag.Begin(first, data);
                    Check(drag.Over(window, target) == DragDropEffects.Move, "A heading accepts another group's move.");
                    drag.Release();
                    return drag.Effect;
                });
                await Idle(window, token);
                Check(space.Groups.SequenceEqual([b, a]) && space.Tabs.SequenceEqual([two, one]) && space.Active == one,
                    "Dropping a heading on a heading reorders the groups and their pages without navigating.");
                void DropText(string value)
                {
                    var source = Heading(b);
                    var point = DragPoint(Heading(a), .5, .5);
                    var drag = new RoutedOleDrag(point, DragDropEffects.Copy);
                    drag.Begin(source, new DataObject(DataFormats.UnicodeText, value));
                    drag.Over(window, point);
                    drag.Release();
                }
                DropText("search-group:" + b.Id);
                Check(space.Tabs.Count == 2 && space.Active == one, "A pasted drag identifier cannot open a page.");
                DropText(origin + "/group-link");
                Check(space.Tabs.Count == 3 && space.Active?.Url == origin + "/group-link",
                    "An external link dropped on the tab list opens a foreground page.");
                await WaitFor(window.GetPage(space.Active!), "/group-link", token);
            }
            finally { if (!window.IsClosed) window.CloseRequested(); }
        }

        async Task RowDrop(bool enabled, SplitSide side, bool settle)
        {
            prefs.SplitsOnDrop = enabled;
            var moving = new Tab { Name = "Carried tab" };
            var target = new Tab { Name = "Target tab" };
            var tail = new Tab { Name = "Last tab" };
            var space = new Workspace { Tabs = [moving, target, tail], ActiveId = target.Id };
            var window = Present(space);
            try
            {
                await Idle(window, token);
                var carried = TabRow(window, moving);
                var opacity = carried.Opacity;
                var button = TabRow(window, target);
                var content = button.Content;
                var split = enabled && settle && prefs.Layout == TabLayout.Sidebar;
                var point = DragPoint(button, side == SplitSide.Left ? .3 : .7, .57);
                Drag(window, moving, route =>
                {
                    var chip = DragChip(moving);
                    Check(chip is { Height: 30, Width: 180, IsHitTestVisible: false } && carried.Opacity < opacity,
                        "Pickup draws a compact, transparent-to-input chip and dims the original tab row.");
                    route.Over(window, point);
                    Check(BrowserWindow.DragInsertionOn(button) == true,
                        $"The {prefs.Layout} insertion marker points to the trailing edge when the drag passes the row midpoint.");
                    var hold = chip!.PointFromScreen(new Point(point.X, point.Y));
                    Check(Math.Abs(hold.X - 30) <= 1 && Math.Abs(hold.Y - 15) <= 1,
                        "The chip follows the pointer at the start of its title.");
                    if (!enabled)
                    {
                        route.Over(window, window.DragStagePoint(.75, .7));
                        Check(BrowserWindow.DragInsertionOn(button) == null, "The insertion marker clears when the pointer leaves the tab run.");
                        route.Over(window, point);
                    }
                    if (settle) SettleTabDrag();
                    route.Feedback();
                    Check((button.Content != content) == split, $"The {prefs.Layout} row shows a split preview only after an enabled column drop settles.");
                    Check((BrowserWindow.DragInsertionOn(button) != null) == !split,
                        "The insertion marker clears when a split preview takes over.");
                    if (split) route.Escape();
                    else route.Release();
                });
                Check(carried.Opacity == opacity && BrowserWindow.DragInsertionOn(button) == null && DragChip(moving) == null,
                    "Ending the drag restores the source row and removes the insertion marker and chip.");
                if (split)
                {
                    Check(button.Content == content && space.Splits.Count == 0 && space.Tabs.SequenceEqual([moving, target, tail]),
                        "Escape clears the split preview and keeps the original tab order.");
                    Drag(window, moving, route =>
                    {
                        route.Over(window, point);
                        SettleTabDrag();
                        route.Release();
                    });
                    var order = side == SplitSide.Left ? new[] { moving.Id, target.Id } : [target.Id, moving.Id];
                    Check(space.Splits.Single().SequenceEqual(order) && space.Panes.SequenceEqual(order) && button.Content == content,
                        $"A settled column drop opens the two pages with the carried tab on the {side} and clears the preview.");
                }
                else
                    Check(space.Splits.Count == 0 && space.Tabs.SequenceEqual([target, moving, tail]),
                        $"The {prefs.Layout} drop reorders the tabs when a row split is unavailable or has not settled.");
            }
            finally { window.CloseRequested(); }
        }

        async Task StageSplit()
        {
            prefs.SplitsOnDrop = false;
            var moving = new Tab { Name = "Stage carried tab" };
            var target = new Tab { Name = "Stage target tab" };
            var space = new Workspace { Tabs = [moving, target], ActiveId = target.Id };
            var window = Present(space);
            try
            {
                await Idle(window, token);
                var previous = app.TwinWindows.ToArray();
                Drag(window, moving, route =>
                {
                    route.Over(window, window.DragStagePoint(.9, .5));
                    SettleTabDrag();
                    route.Release();
                });
                Check(space.Panes.SequenceEqual([target.Id, moving.Id]) && app.TwinWindows.SequenceEqual(previous),
                    $"A settled {prefs.Layout} page-edge split takes priority over tear-off with row splits disabled.");
            }
            finally { window.CloseRequested(); }
        }

        async Task StageAcrossWindows(Forms.Screen? display = null)
        {
            var moving = new Tab { Name = "Carried live pane", Url = origin + "/split-cross-window" };
            var first = new Tab { Name = "First remaining pane" };
            var last = new Tab { Name = "Last remaining pane" };
            var target = new Tab { Name = "Other window's page" };
            var space = new Workspace { Tabs = [first, moving, last], ActiveId = moving.Id,
                Splits = [[first.Id, moving.Id, last.Id]] };
            var other = new Workspace { Tabs = [target], ActiveId = target.Id };
            var source = Present(space, width: 1060);
            var destination = Present(other, offset: 280, width: 1060);
            try
            {
                var page = source.GetPage(moving);
                await WaitFor(page, "/split-cross-window", token);
                var controller = page.Core;
                await page.Execute("window.splitTransfer = 81; history.pushState({}, '', '#preserved')");
                await Idle(destination, token);
                if (display != null)
                {
                    await MoveDragTarget(destination, display, token);
                    Check(space.Id != other.Id && OtherDisplays(source).Any(s => s.DeviceName == display.DeviceName),
                        "The transfer crosses both a workspace and a physical display boundary.");
                }

                // Swift treats the other window as a transfer target, even on a split band.
                var point = destination.DragStagePoint(.95, .5);
                if (display != null) Check(display.Bounds.Contains(point), "The drop is on the destination display.");
                if (native) await NativeDrag(source, moving, point);
                else
                {
                    Drag(source, moving, route => { route.Over(destination, point); route.Escape(); });
                    Check(space.Panes.SequenceEqual([first.Id, moving.Id, last.Id]) && other.Tabs.SequenceEqual([target]),
                        "Escape across windows preserves both windows and all of the original panes.");
                    Drag(source, moving, route => { route.Over(destination, point); SettleTabDrag(); route.Release(); });
                }
                Check(space.Panes.SequenceEqual([first.Id, last.Id]) && other.Panes.SequenceEqual([moving.Id]) &&
                    other.Splits.Count == 0 && other.Tabs.SequenceEqual([target, moving]),
                    $"A settled cross-window page-edge drop transfers only the carried {prefs.Layout} pane and leaves its split siblings together. " +
                    $"Source has {space.Panes.Count} visible-pane IDs and {space.Tabs.Count} tabs. Destination has {other.Panes.Count} visible-pane IDs and {other.Tabs.Count} tabs.");
                Check(destination.GetPage(moving) == page && page.Core == controller && controller?.CanGoBack == true &&
                    await page.Execute("window.splitTransfer") == "81", "Moving a split pane across windows preserves its WebView2 and history.");
                if (display != null)
                    File.AppendAllText(Path.Combine(app.DataPath, "tab-monitors.txt"),
                        $"{prefs.Layout} workspace transfer to {display.DeviceName} at {point} cancelled then committed with history.\n");
            }
            finally
            {
                destination.CloseRequested();
                source.CloseRequested();
            }
        }

        async Task PickedAcrossWindows()
        {
            var a = new Tab { Name = "Picked first", Url = origin + "/picked-a" };
            var b = new Tab { Name = "Left alone" };
            var c = new Tab { Name = "Picked last", Url = origin + "/picked-c" };
            var single = new Tab { Name = "Unpicked" };
            var target = new Tab { Name = "Existing tab" };
            var space = new Workspace { Tabs = [a, b, c, single], ActiveId = a.Id };
            var other = new Workspace { Tabs = [target], ActiveId = target.Id };
            var source = Present(space);
            var destination = Present(other, offset: 280);
            BrowserWindow? torn = null;
            try
            {
                var page = source.GetPage(a);
                await WaitFor(page, "/picked-a", token);
                await page.Execute("window.pickedValue = 73");
                source.ExtendDragSelection(c);
                await Idle(destination, token);
                var point = destination.DragStagePoint(.95, .5);
                Drag(source, single, route => { route.Over(destination, point); route.Release(); });
                Check(other.Tabs.SequenceEqual([target, single]), "An unselected tab moves alone.");
                await Idle(source, token);
                Drag(source, c, route => { route.Over(destination, point); route.Release(); });
                Check(other.Tabs.SequenceEqual([target, single, a, c]) && space.Tabs.SequenceEqual([b]) &&
                    destination.Active == c, "Dragging the last picked tab preserves selection order and leaves unpicked tabs behind.");
                Check(destination.GetPage(a) == page && await page.Execute("window.pickedValue") == "73",
                    "An inactive member of a drag keeps its live page.");
                await WaitFor(destination.GetPage(c), "/picked-c", token);
                destination.ExtendDragSelection(a);
                await Idle(destination, token);
                var existing = app.TwinWindows.ToArray();
                var outside = new ScreenPoint(Forms.SystemInformation.VirtualScreen.Right + 30, 50);
                Drag(destination, a, route => { route.Over(null, outside); route.Release(); });
                torn = app.TwinWindows.Except(existing).Single();
                Check(torn.TwinSpace.Tabs.SequenceEqual([a, c]) && torn.Active == a &&
                    other.Tabs.SequenceEqual([target, single]) && torn.GetPage(a) == page &&
                    await page.Execute("window.pickedValue") == "73", "Selected tabs tear off into a single new window.");
            }
            finally
            {
                torn?.CloseRequested();
                destination.CloseRequested();
                source.CloseRequested();
            }
        }

        async Task NativeDrag(BrowserWindow source, Tab moving, ScreenPoint destination)
        {
            // The test runner switches the input desktop only once the two windows are ready.
            File.WriteAllText(Path.Combine(app.DataPath, "native-drag-ready"), "Ready");
            var row = TabRow(source, moving);
            var start = DragPoint(row, .45, .55);
            var cursor = Forms.Cursor.Position;
            try
            {
                var until = DateTime.UtcNow.AddSeconds(5);
                do
                {
                    app.SwitchTo(source);
                    await Task.Delay(50, token);
                } while (!source.IsActive && DateTime.UtcNow < until);
                Check(source.IsActive, "Activate the temporary input desktop before running the native drag.");
                Forms.Cursor.Position = start;
                await Task.Delay(75, token);
                VerifyInputOwner(true);
                try
                {
                    HoverMouseEvent(0x0002, 0, 0, 0, 0); // Left down.
                    await Task.Delay(100, token);
                    Check(row.IsMouseCaptured, "The native press captures the carried tab's row.");
                    Forms.Cursor.Position = new(start.X + 22, start.Y);
                    await Task.Delay(170, token);
                    Forms.Cursor.Position = destination;
                    await Task.Delay(190, token);
                    VerifyInputOwner(true);
                }
                finally { HoverMouseEvent(0x0004, 0, 0, 0, 0); } // Left up.
                await Task.Delay(100, token);
                await Idle(source, token);
            }
            finally { Forms.Cursor.Position = cursor; }
        }

        async Task TearOff(bool pinless)
        {
            prefs.SplitsOnDrop = true;
            prefs.TabsOutPinless = pinless;
            var pin = new Tab { Name = "Window pin", Url = origin + "/drag-pin" };
            pin.SetPin(true);
            const string shared = "Shared drag pin";
            var moving = new Tab { Name = "Live carried tab", Url = origin + "/drag-live" };
            var first = new Tab { Name = "Before reattach" };
            var last = new Tab { Name = "Reattach target" };
            var space = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N"),
                Tabs = [pin, first, last, moving], ActiveId = moving.Id };
            app.Library(space.Profile).SharedPins.Add(new(shared, origin + "/drag-shared"));
            var source = Present(space);
            BrowserWindow? torn = null;
            try
            {
                var page = source.GetPage(moving);
                await WaitFor(page, "/drag-live", token);
                var controller = page.Core!;
                await page.Execute("window.dragValue = 71; history.pushState({}, '', '#drag-history')");
                await Idle(source, token);
                var pagePoint = source.DragStagePoint(.75, .8);
                Drag(source, moving, route => { route.Over(source, pagePoint); route.Escape(); });
                Check(space.Tabs.Contains(moving), "Escape over the page keeps the live tab in its original window.");

                var area = System.Windows.Forms.SystemInformation.VirtualScreen;
                foreach (var inside in new[] { true, false })
                {
                    await Idle(source, token);
                    var previous = app.TwinWindows.ToArray();
                    var drop = inside ? pagePoint : new ScreenPoint(area.Right + 20, area.Top + area.Height / 2);
                    Drag(source, moving, route =>
                    {
                        route.Over(inside ? source : null, drop);
                        route.Release();
                    });
                    var opened = app.TwinWindows.Except(previous).ToArray();
                    Check(opened.Length == 1, $"A {prefs.Layout} release {(inside ? "over its own page" : "outside the window")} opens one window.");
                    torn = opened[0];
                    await Idle(torn, token);
                    Check(torn.Capture().Pinless == pinless && !source.Capture().Pinless && torn.Active == moving &&
                        !space.Tabs.Contains(moving) && space.Tabs.Contains(pin) && !source.HasLivePage(moving),
                        $"A {prefs.Layout} tear-off applies tabs.outPinless={pinless} only to the new window.");
                    Check(HasTabRow(source, shared) && HasTabRow(source, pin.Label) &&
                        HasTabRow(torn, shared) == !pinless && HasTabRow(torn, pin.Label) == !pinless && torn.TwinSpace.SharesStore(space),
                        "Shared and space pins are visible in the source and follow the tear-off setting in the destination.");
                    Check(torn.GetPage(moving) == page && page.Core == controller && controller.CanGoBack &&
                        await page.Execute("window.dragValue") == "71", "Tear-off preserves the live controller, history and script state.");

                    var beforeTarget = DragPoint(TabRow(source, last), .3, .35);
                    var target = TabRow(source, last);
                    Drag(torn, moving, route =>
                    {
                        route.Over(source, beforeTarget);
                        Check(BrowserWindow.DragInsertionOn(target) == false,
                            $"The {prefs.Layout} destination marks the leading edge for a cross-window insertion.");
                        route.Release();
                    });
                    Check(BrowserWindow.DragInsertionOn(target) == null, "A cross-window release clears the destination marker.");
                    Check(space.Tabs.Where(tab => !tab.IsPin).SequenceEqual([first, moving, last]) &&
                        source.Active == moving && space.Splits.Count == 0 && !torn.TwinSpace.Tabs.Contains(moving) &&
                        !torn.HasLivePage(moving), $"A {prefs.Layout} drop back on the strip inserts before the target.");
                    if (pinless)
                    {
                        Check(torn.Active is { Url: Address.Blank }, "Reattaching the last loose tab leaves a blank in a pinless window.");
                        torn.TogglePinless();
                        await Idle(torn, token);
                        Check(!torn.Capture().Pinless && HasTabRow(torn, shared) && HasTabRow(torn, pin.Label),
                            "Show Pins brings back both kinds of pin after tear-off.");
                    }
                    torn.CloseRequested();
                    torn = null;
                    Check(source.GetPage(moving) == page && page.Core == controller && controller.CanGoBack &&
                        await page.Execute("window.dragValue") == "71", "Reattaching keeps the same live page after the torn window closes.");
                }
            }
            finally
            {
                torn?.CloseRequested();
                source.CloseRequested();
            }
        }

        BrowserWindow Present(Workspace space, int offset = 0, int width = 900)
        {
            var window = app.OpenWindow(new WindowSession { Width = width, Height = 670, SpaceId = space.Id, Spaces = [space] }, show: false);
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = 20 + offset;
            window.Top = 20;
            window.ShowActivated = window.ShowInTaskbar = false;
            window.Show();
            return window;
        }

        static bool HasTabRow(BrowserWindow window, string name) => VisualChildren(window).OfType<Button>().Any(button =>
            button.IsVisible && AutomationProperties.GetName(button) == name);
    }

    private static Button TabRow(BrowserWindow window, Tab tab) => VisualChildren(window).OfType<Button>().Single(button =>
        button.IsVisible && AutomationProperties.GetName(button) == tab.Label);

    private static Border? DragChip(Tab tab) => PresentationSource.CurrentSources.OfType<HwndSource>()
        .Select(source => source.RootVisual).OfType<Border>().FirstOrDefault(border =>
            border.Child is DockPanel row && row.Children.OfType<TextBlock>().Any(title => title.Text == TidyTitles.OwnTitle(tab)));

    private static ScreenPoint DragPoint(FrameworkElement element, double x, double y)
    {
        var point = element.PointToScreen(new Point(x * element.ActualWidth, y * element.ActualHeight));
        return new((int)Math.Round(point.X), (int)Math.Round(point.Y));
    }

    private static void SettleTabDrag() => WaitForDragTimer(SplitLayout.SettleMilliseconds + 60);

    private static void WaitForDragTimer(int milliseconds)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(milliseconds)
        };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static void Drag(BrowserWindow window, Tab tab, Action<RoutedOleDrag> actions)
    {
        var button = TabRow(window, tab);
        var route = new RoutedOleDrag(DragPoint(button, .5, .5));
        window.ReplayTabDrag(button, tab, () => route.Point, () => route.CurrentTarget, (source, data) =>
        {
            route.Begin(source, data);
            actions(route);
            return route.Effect;
        });
    }

    // Call the WPF OLE adapters that perform the actual hit test and raise the
    // preview, bubble and source events. The coordinates belong to this drag.
    private sealed class RoutedOleDrag(ScreenPoint start, DragDropEffects allowed = DragDropEffects.Move)
    {
        private const int LeftDown = (int)DragDropKeyStates.LeftMouseButton;
        private const int Drop = 0x40100, Cancel = 0x40101;
        private static readonly Type Source = typeof(DragDrop).Assembly.GetType("System.Windows.OleDragSource", true)!;
        private static readonly Type Target = typeof(DragDrop).Assembly.GetType("System.Windows.OleDropTarget", true)!;
        private static readonly MethodInfo Query = OleMethod(Source, "OleQueryContinueDrag");
        private static readonly MethodInfo GiveFeedback = OleMethod(Source, "OleGiveFeedback");
        private static readonly MethodInfo Enter = OleMethod(Target, "OleDragEnter");
        private static readonly MethodInfo OverTarget = OleMethod(Target, "OleDragOver");
        private static readonly MethodInfo Leave = OleMethod(Target, "OleDragLeave");
        private static readonly MethodInfo DropTarget = OleMethod(Target, "OleDrop");
        private object? oleSource, oleTarget;
        private DataObject? data;
        private BrowserWindow? targetWindow;
        internal BrowserWindow? CurrentTarget => targetWindow;

        internal ScreenPoint Point { get; private set; } = start;
        internal DragDropEffects Effect { get; private set; }
        private int overEffect;
        private long Position => (uint)Point.X | (long)Point.Y << 32;

        internal void Begin(Button button, DataObject payload)
        {
            data = payload;
            oleSource = Create(Source, button);
        }

        internal DragDropEffects Over(BrowserWindow? window, ScreenPoint point)
        {
            Point = point;
            if (window != targetWindow)
            {
                if (oleTarget != null) Leave.Invoke(oleTarget, null);
                targetWindow = window;
                oleTarget = window == null ? null : Create(Target, new WindowInteropHelper(window).Handle);
                if (oleTarget != null) Enter.Invoke(oleTarget, [data, LeftDown, Position, (int)allowed]);
            }
            overEffect = 0;
            if (oleTarget != null)
            {
                object?[] args = [LeftDown, Position, (int)allowed];
                OverTarget.Invoke(oleTarget, args);
                overEffect = (int)args[2]!;
            }
            Feedback();
            return (DragDropEffects)overEffect;
        }

        internal void Feedback() => GiveFeedback.Invoke(oleSource, [overEffect]);

        internal void Release()
        {
            Check((int)Query.Invoke(oleSource, [0, 0])! == Drop, "The drag source accepts the left-button release.");
            if (oleTarget == null) return;
            object?[] args = [data, 0, Position, (int)allowed];
            DropTarget.Invoke(oleTarget, args);
            Effect = (DragDropEffects)(int)args[3]!;
        }

        internal void Escape()
        {
            Check((int)Query.Invoke(oleSource, [1, LeftDown])! == Cancel, "The drag source cancels on Escape.");
            if (oleTarget != null) Leave.Invoke(oleTarget, null);
        }

        private static object Create(Type type, object arg) => Activator.CreateInstance(type,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, [arg], null)!;

        private static MethodInfo OleMethod(Type type, string name) => type.GetMethods(BindingFlags.Instance | BindingFlags.NonPublic)
            .Single(method => method.Name.EndsWith("." + name, StringComparison.Ordinal));
    }

    private static async Task ExerciseTabDrag(App app, string origin, CancellationToken token)
    {
        var prefs = app.Prefs;
        var before = (prefs.Layout, prefs.Sidebar, prefs.HideSidebarUntilHover, prefs.MirrorsTabs);
        prefs.Layout = TabLayout.AcrossTop;
        prefs.Sidebar = SidebarState.Full;
        prefs.HideSidebarUntilHover = prefs.MirrorsTabs = false;
        var moving = new Tab { Private = true, Url = origin + "/drag-state" };
        var left = new Tab { Name = "Left of drop" };
        var right = new Tab { Name = "Right of drop" };
        var profile = "Profile-" + Guid.NewGuid().ToString("N");
        var space = new Workspace { Profile = profile, SeparateSignIns = true, Tabs = [left, moving, right], ActiveId = moving.Id };
        var source = app.OpenWindow(new WindowSession { Spaces = [space] }, show: false);
        var otherStore = app.OpenWindow(new WindowSession { Spaces = [new Workspace { Profile = profile }] }, show: false);
        var otherPrivacy = app.OpenWindow(new WindowSession
        {
            PrivateWindow = true, Spaces = [new Workspace { Id = space.Id, Profile = profile, SeparateSignIns = true }]
        }, show: false);
        BrowserWindow? torn = null;
        try
        {
            source.WindowStartupLocation = WindowStartupLocation.Manual;
            source.Left = source.Top = -30000;
            source.ShowInTaskbar = source.ShowActivated = false;
            source.Show();
            var page = source.GetPage(moving);
            await WaitFor(page, "/drag-state", token);
            var controller = page.Core!;
            await page.Execute("window.dragValue = 71; history.pushState({}, '', '#drag-history')");
            var drop = new ScreenPoint(100, 100);
            Check(!source.MoveDraggedTab(moving, otherStore, drop) && !source.MoveDraggedTab(moving, otherPrivacy, drop) &&
                source.HasLivePage(moving) && space.Tabs.Contains(moving),
                "Dropping across sign-in stores or window privacy modes leaves the tab in place.");

            torn = source.MoveToWindow(moving, drop, show: false) ?? throw new InvalidOperationException("Tab tear-off was refused.");
            torn.ShowInTaskbar = torn.ShowActivated = false;
            torn.Show();
            await Idle(torn, token);
            var dropPoint = torn.PointFromScreen(new Point(drop.X, drop.Y));
            Check(new Rect(torn.RenderSize).Contains(dropPoint), "The torn window opens over the drop point.");
            Check(torn.Active == moving && !space.Tabs.Contains(moving) && !source.HasLivePage(moving) &&
                torn.CurrentProfile == profile && torn.TwinSpace.SharesStore(space) && controller.Profile.IsInPrivateModeEnabled &&
                torn.Capture().Spaces.All(saved => saved.Tabs.All(tab => tab.Id != moving.Id)),
                "Tearing out a private tab preserves its profile and excludes it from saved sessions.");

            var row = VisualChildren(source).OfType<Button>().Single(button =>
                button.IsVisible && AutomationProperties.GetName(button) == right.Label);
            var beforeRow = row.PointToScreen(new Point(row.ActualWidth / 4, row.ActualHeight / 2));
            Check(torn.MoveDraggedTab(moving, source, new ScreenPoint((int)beforeRow.X, (int)beforeRow.Y)) &&
                space.Tabs.SequenceEqual([left, moving, right]) && source.Active == moving &&
                torn.Active is { Url: Address.Blank } && !torn.HasLivePage(moving),
                "A tab dropped back on the strip inserts beside the target and leaves a blank in its old window.");
            torn.CloseRequested();
            Check(source.GetPage(moving) == page && page.Core == controller && controller.CanGoBack &&
                await page.Execute("window.dragValue") == "71",
                "Closing the old window after a move leaves the same controller, history and script state running.");

            torn = source.MoveToWindow(moving, drop, show: false) ?? throw new InvalidOperationException("Second tear-off was refused.");
            source.CloseRequested();
            Check(torn.Active == moving && page.Core == controller && await page.Execute("window.dragValue") == "71",
                "Closing the original window cannot dispose a controller that has moved out.");
        }
        finally
        {
            if (torn is { IsClosed: false }) torn.CloseRequested();
            otherPrivacy.CloseRequested();
            otherStore.CloseRequested();
            if (!source.IsClosed) source.CloseRequested();
            (prefs.Layout, prefs.Sidebar, prefs.HideSidebarUntilHover, prefs.MirrorsTabs) = before;
        }
    }
}

internal sealed partial class BrowserWindow
{
    internal void DragTestGroup(Button heading, TabGroup group, Func<DataObject, DragDropEffects> send) =>
        DragGroup(heading, group, (_, data, _) => send((DataObject)data));

    internal void ExtendDragSelection(Tab tab)
    {
        browser.ExtendSelection(tab, range: false);
        DrawChrome();
    }

    internal static bool? DragInsertionOn(FrameworkElement row) =>
        AdornerLayer.GetAdornerLayer(row)?.GetAdorners(row)?.OfType<TabInsertionAdorner>().SingleOrDefault()?.Placement.After;

    internal System.Drawing.Point DragStagePoint(double x, double y)
    {
        var point = stageCard.PointToScreen(new Point(x * stageCard.ActualWidth, y * stageCard.ActualHeight));
        return new((int)Math.Round(point.X), (int)Math.Round(point.Y));
    }

    internal void ReplayTabDrag(Button button, Tab tab, Func<System.Drawing.Point> pointer,
        Func<BrowserWindow?> target, Func<Button, DataObject, DragDropEffects> drag)
    {
        // A routed OLE replay does not move the system cursor. Only native mouse
        // tests can resolve the actual drop target through the window hit test.
        var useDesktop = Environment.GetEnvironmentVariable("SEARCH_SMOKE_TAB_DRAG_NATIVE") == "1";
        DragTab(button, tab, pointer, drag, useDesktop ? WindowAtTabDrop : _ => target());
    }
}
