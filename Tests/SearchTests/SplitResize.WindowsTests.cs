using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls.Primitives;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseSplitResize(App app, string origin, CancellationToken token)
    {
        await ExercisePaneLayersGeometry(app, origin, token);
        await ExerciseRememberedSplitFocus(app, origin, token);
        await ExerciseSplitCommands(app, origin, token);
        await ExerciseColumnSplitClicks(app, origin, token);
        var snapped = false;
        var widths = new[] { 400d, 600d, 350d };
        var next = SplitLayout.ResizeNeighbours(widths, 0, 86, snap: true, ref snapped);
        Check(snapped && next.SequenceEqual([500d, 500d, 350d]), "Dragging snaps only the neighbouring panes to equal widths.");
        next = SplitLayout.ResizeNeighbours(widths, 0, 119, snap: true, ref snapped);
        Check(snapped && next[0] == 500, "The divider stays snapped within the release threshold.");
        next = SplitLayout.ResizeNeighbours(widths, 0, 400, snap: true, ref snapped);
        Check(!snapped && next.SequenceEqual([750d, 250d, 350d]), "The divider releases and stops at the minimum pane width.");

        var prefs = app.Prefs;
        var saved = (prefs.Layout, prefs.InstantMotion, prefs.AlwaysShowAddress, prefs.FieldOnWindow, prefs.SearchSuggestions);
        prefs.Layout = TabLayout.AcrossTop;
        prefs.InstantMotion = true;
        var tabs = Enumerable.Range(1, 3).Select(i => new Tab { Url = origin + $"/resize-{i}" }).ToArray();
        var ids = tabs.Select(tab => tab.Id).ToList();
        var space = new Workspace { Tabs = tabs.ToList(), ActiveId = tabs[1].Id, Splits = [ids] };
        space.SetSplitWidths(ids, [.38, .32, .30]);
        var window = app.OpenWindow(new WindowSession { SpaceId = space.Id, Spaces = [space] }, show: false);
        window.ShowActivated = false;
        window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -30000;
        window.Width = 1180;
        window.Show();

        try
        {
            var pages = tabs.Select(window.GetPage).ToArray();
            for (var index = 0; index < pages.Length; index++)
                await WaitFor(pages[index], $"/resize-{index + 1}", token);
            await Idle(window, token);
            GridSplitter[] Dividers() => VisualChildren(window).OfType<GridSplitter>()
                .Where(item => AutomationProperties.GetName(item) == "Resize split pages").ToArray();
            var dividers = Dividers();
            Check(dividers.Length == 2 && dividers.All(item => item.IsVisible && item.ActualWidth == SplitLayout.Gutter),
                "A three-pane split draws two resize grips.");

            var divider = dividers[0];
            var grip = (Border)divider.Template.FindName("Grip", divider);
            Check(grip.Width == 4 && grip.Height == 28, "The full split gutter surrounds a centered resting grip.");
            divider.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.MouseEnterEvent });
            Check(grip.Height == 28, "Passing over a divider leaves the grip at its resting size until dwell.");
            for (var i = 0; i < 10 && grip.Height != 40; i++) await Task.Delay(40, token);
            Check(grip.Height == 40 && divider.IsLoaded, "The mounted grip grows under a resting pointer.");
            divider.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.MouseLeaveEvent });
            Check(grip.Height == 28, "Leaving the divider restores its resting grip.");

            var peer = UIElementAutomationPeer.CreatePeerForElement(divider)!;
            var range = (IRangeValueProvider)peer.GetPattern(PatternInterface.RangeValue)!;
            var percent = range.Value;
            Check(!range.IsReadOnly && Math.Abs(percent - .38 / .7 * 100) < .001 && range.SmallChange == 5,
                "UI Automation reports the divider position as a percentage of the neighbouring panes.");
            range.SetValue(percent + range.SmallChange);
            Check(Math.Abs(range.Value - percent - 5) < .001 && Math.Abs(space.PaneShare(ids[2]) - .30) < .001 &&
                window.UndoSplitSize(), "UI Automation resizes the neighbours and records one undo.");
            void Menu(string title) => divider.ContextMenu!.Items.OfType<MenuItem>()
                .Single(item => Equals(item.Header, title)).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            void KeyPress(Key key) => PlainInput(() => divider.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,
                PresentationSource.FromVisual(window)!, Environment.TickCount, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent }));
            bool Shares(double a, double b, double c) => ids.Select(space.PaneShare).Zip(new[] { a, b, c })
                .All(pair => Math.Abs(pair.First - pair.Second) < 1e-6);

            KeyPress(Key.Home);
            await Idle(window, token);
            Check(Shares(.35, .35, .30) && Math.Abs(pages[0].View.ActualWidth - pages[1].View.ActualWidth) < 2,
                "Resetting a divider evens its neighbours in the live pane layout.");
            Menu("Even Out");
            Check(Shares(1d / 3, 1d / 3, 1d / 3), "Even Out resets every pane.");
            Check(window.RunShortcut(Key.Z, ModifierKeys.Control) && Shares(.35, .35, .30) && !window.UndoSplitSize(),
                "Ctrl+Z restores one completed sizing change.");

            KeyPress(Key.Right);
            await Idle(window, token);
            var share = space.PaneShare(ids[0]);
            Check(share > .35 && Math.Abs(space.PaneShare(ids[2]) - .30) < .002,
                "A divider's keyboard resize leaves other panes in place.");
            window.Width = 680;
            await Idle(window, token);
            Check(dividers.All(item => !item.IsVisible) && !pages[0].View.IsVisible && pages[1].View.IsVisible &&
                !pages[2].View.IsVisible && space.Panes.SequenceEqual(ids), "A narrow stage shows its focused page and keeps the split.");
            window.ExecuteCommand("paneLeft");
            await Idle(window, token);
            Check(pages[0].View.IsVisible && !pages[1].View.IsVisible, "Moving focus brings the other page into the narrow stage.");
            window.Width = 1180;
            await Idle(window, token);
            dividers = Dividers();
            Check(dividers.Length == 2 && dividers.All(item => item.IsVisible) && pages.All(page => page.View.IsVisible) &&
                Math.Abs(space.PaneShare(ids[0]) - share) < 1e-6, "A wider stage brings back the same pane sizes.");
            divider = dividers[0];
            Menu("Undo Resize");
            Check(Shares(.35, .35, .30), "The divider menu restores the last size after the stage changes width.");

            async Task SplitKey()
            {
                Check(window.RunShortcut(Key.N, ModifierKeys.Control | ModifierKeys.Alt),
                    "Ctrl+Alt+N is bound to the Split View command.");
                await Idle(window, token);
            }
            var focused = window.Active!;
            await SplitKey();
            Check(space.Panes.Count == 1 && window.Active == focused && space.Tabs.Count == 3,
                "The split shortcut on a set separates it and keeps every page.");
            await SplitKey();
            Check(space.Panes.Count == 2 && space.Panes[0] == focused.Id && window.Active?.Url == Address.Blank,
                "On a single page the same shortcut focuses a new blank pane to its right.");
            Check(window.UndoSplitChange() && space.Tabs.Count == 3 && window.Active == focused && space.Panes.Count == 1,
                "Undoing a fresh split removes only the untouched blank pane.");
            await Idle(window, token);
            await SplitKey();
            window.Select(focused);
            await SplitKey();
            Check(space.Panes.Count == 1 && window.Active == focused && space.Tabs.Count == 4,
                "Separating the new pair retains focus, the original document and the new tab.");

            space.Splits = [ids];
            space.SplitShapes = [new(ids.ToArray(), SplitAxis.Horizontal, [1, 2], [.5, .5], [1, .4, .6])];
            window.Select(tabs[0]);
            window.Height = 720;
            window.RefreshPreferences();
            await Idle(window, token);
            dividers = Dividers();
            var vertical = dividers.Single(item => item.ResizeDirection == GridResizeDirection.Columns);
            var horizontal = dividers.Single(item => item.ResizeDirection == GridResizeDirection.Rows);
            var first = pages[0].View.TranslatePoint(new Point(), window);
            var second = pages[1].View.TranslatePoint(new Point(), window);
            var third = pages[2].View.TranslatePoint(new Point(), window);
            Check(vertical.ActualWidth == SplitLayout.Gutter && horizontal.ActualHeight == SplitLayout.Gutter &&
                first.X < second.X && Math.Abs(second.X - third.X) < 2 && third.Y > second.Y,
                "The stage draws a single full-height page and two stacked pages with separate resize axes.");
            divider = horizontal;
            KeyPress(Key.Down);
            await Idle(window, token);
            var mixed = space.ShapeFor(space.Panes);
            Check(mixed.Across[1] > .4 && mixed.Along.SequenceEqual(new[] { .5, .5 }),
                "The vertical arrow resizes the stacked pages without changing the columns.");
            Check(window.UndoSplitSize(), "The cross-lane resize can be undone.");
            await Idle(window, token);
            Check(Math.Abs(space.ShapeFor(space.Panes).Across[1] - .4) < 1e-8,
                "Undo restores the stack's saved share.");

            await SplitKey();
            prefs.Layout = TabLayout.Sidebar;
            prefs.AlwaysShowAddress = prefs.FieldOnWindow = prefs.SearchSuggestions = false;
            window.RefreshPreferences();
            await Idle(window, token);
            // First from a loaded page, then from the new tab left by that pair.
            foreach (var draft in new[] { "", "keep these words" })
            {
                await SplitKey();
                var blank = window.Active;
                var editor = AddressEditor(window);
                Check(space.Panes.Count == 2 && blank?.Url == Address.Blank &&
                    VisualChildren(window).OfType<TextBlock>().Any(label => label.IsVisible && label.Text == "Or bring in an open tab"),
                    "The blank pane offers open tabs before separation.");
                editor.Text = draft;
                editor.Select(0, Math.Min(4, draft.Length));
                await SplitKey();
                var live = VisualChildren(window).OfType<Border>().Single(item =>
                    AutomationProperties.GetAutomationId(item) == "FloatingAddressField");
                var resting = VisualChildren(window).OfType<Button>().Single(item =>
                    AutomationProperties.GetName(item) == "New tab field");
                var delta = live.TranslatePoint(default, window) - resting.TranslatePoint(default, window);
                Check(space.Panes.Count == 1 && window.Active == blank && Math.Abs(delta.X) <= 1 && Math.Abs(delta.Y) <= 1 &&
                    Math.Abs(live.ActualWidth - resting.ActualWidth) <= 1 &&
                    !VisualChildren(window).OfType<TextBlock>().Any(label => label.Text == "Or bring in an open tab"),
                    $"Separating the split aligns the editor with Home before a click and drops the open-tab list. Offset {delta}.");
                var after = AddressEditor(window);
                Check(after.Text == draft && after.SelectionLength == Math.Min(4, draft.Length),
                    "Separating the split retains the draft and selection.");
            }
        }
        finally
        {
            window.CloseRequested();
            (prefs.Layout, prefs.InstantMotion, prefs.AlwaysShowAddress, prefs.FieldOnWindow, prefs.SearchSuggestions) = saved;
        }
    }

    // SplitManyTests plus the live editable-page regression in split_caret_kept.py.
    private static async Task ExerciseSplitCommands(App app, string origin, CancellationToken token)
    {
        const string add = "tabs.addPane";
        var prefs = app.Prefs;
        var saved = (prefs.Layout, prefs.Sidebar, prefs.HideSidebarUntilHover);
        prefs.Layout = TabLayout.AcrossTop;
        prefs.Sidebar = SidebarState.Full;
        prefs.HideSidebarUntilHover = false;
        var shortcut = prefs.Shortcuts.GetValueOrDefault(add);
        var doc = new Tab { Name = "Editable pane", Url = origin + "/split-edit" };
        var reference = new Tab { Name = "Reference pane", Url = origin + "/split-reference" };
        var space = new Workspace { Tabs = [doc, reference], ActiveId = doc.Id };
        var window = app.OpenWindow(new WindowSession { SpaceId = space.Id, Spaces = [space], Width = 1250, Height = 680 }, show: false);
        window.ShowActivated = false;
        window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -30000;
        window.Show();
        try
        {
            await Idle(window, token);
            var page = window.GetPage(doc);
            await WaitFor(page, "/split-edit", token);
            Check(window.Shortcuts.Single(command => command.Id == add).Key == Key.None,
                "Add Page to Split View can be assigned a shortcut and has no default binding.");
            prefs.Shortcuts[add] = "Ctrl+Shift+F8";
            for (var count = 2; count <= 5; count++)
            {
                Check(window.RunShortcut(Key.F8, ModifierKeys.Control | ModifierKeys.Shift), "The assigned Add Page shortcut runs.");
                await Idle(window, token);
                Check(space.Panes.Count == Math.Min(count, 4) && window.Active?.Url == Address.Blank,
                    "Add Page makes or grows a split to four, with the new blank page focused.");
            }
            window.ExecuteCommand("split");
            Check(space.Splits.Count == 0 && space.Tabs.Count == 5, "The regular Split command separates the panes and keeps every tab.");
            window.Select(doc);
            await Idle(window, token);
            WithPinSelectionModifiers(ModifierKeys.Alt, () => TabRow(window, reference).RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
            await Idle(window, token);
            Check(space.Panes.SequenceEqual([doc.Id, reference.Id]), "Alt-click on a tab opens it beside the current page with tabs across the top.");

            var host = page.View.Parent;
            await page.Execute("""
                document.body.innerHTML = '<div id="ed" contenteditable>' +
                  Array.from({length: 400}, (_, i) => `<p id="p${i}">Paragraph ${i} of the document</p>`).join('') + '</div>';
                ed.focus(); const range = document.createRange(); range.setStart(p300.firstChild, 10);
                getSelection().removeAllRanges(); getSelection().addRange(range); p300.scrollIntoView();
                """);
            const string caret = "[getSelection().anchorNode.parentElement.id, getSelection().anchorOffset, scrollY]";
            var initial = await page.Execute(caret);
            Check(initial?.StartsWith("[\"p300\",10,", StringComparison.Ordinal) == true,
                "The editable page starts with its caret deep in the document.");
            window.ExecuteCommand("paneRight");
            Check(window.Active == reference, "Moving right stops at the last pane.");
            window.ExecuteCommand("tabs.focusOtherPane");
            Check(window.Active == doc, "Focus Other Page wraps from the last pane to the first.");
            window.ExecuteCommand("paneLeft");
            Check(window.Active == doc, "Moving left stops at the first pane.");
            window.ExecuteCommand("paneRight");
            Check(window.Active == reference, "Moving right focuses the immediate neighbour.");
            window.ExecuteCommand("paneLeft");
            await Idle(window, token);
            Check(window.Active == doc && page.View.Parent == host && await page.Execute(caret) == initial,
                "Walking between panes keeps the live page mounted and preserves its caret and scroll position.");

            WithPinSelectionModifiers(ModifierKeys.Alt, () => TabRow(window, doc).RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
            Check(space.Splits.Count == 0 && window.Active == reference && space.Tabs.Contains(doc),
                "Alt-click on a visible pane takes it out and focuses its neighbour.");
            await Idle(window, token);

            ClickTabCommand(doc, "Open in Split View");
            await Idle(window, token);
            window.Select(reference);
            await Idle(window, token);
            var before = space.Tabs.ToArray();
            ClickTabCommand(doc, "Close Both Pages");
            Check(space.Splits.Count == 0 && !space.Tabs.Contains(reference) && !space.Tabs.Contains(doc),
                "Close Both Pages removes both halves from the tab strip.");
            window.ExecuteCommand("reopen");
            await Idle(window, token);
            Check(space.Tabs.SequenceEqual(before) && space.Panes.SequenceEqual([reference.Id, doc.Id]) &&
                window.Active == reference, "One Reopen restores the original pair, tab order and keyboard focus.");
            window.ExecuteCommand("split");
            window.Select(reference);
            await Idle(window, token);

            var third = window.OpenTab(origin + "/split-third", foreground: false);
            await Idle(window, token);
            ClickTabCommand(doc, "Open in Split View");
            await Idle(window, token);
            ClickTabCommand(third, "Add to Split View");
            await Idle(window, token);
            var order = new[] { reference.Id, doc.Id, third.Id };
            Check(space.Panes.SequenceEqual(order), "An existing tab can be added from its menu beside the focused pane.");
            ClickTabCommand(doc, "Close All Pages");
            Check(space.Splits.Count == 0 && space.Tabs.All(tab => !order.Contains(tab.Id)),
                "Closing all pages of a split leaves unrelated tabs open.");
            window.ExecuteCommand("reopen");
            Check(space.Panes.SequenceEqual(order), "Reopen restores all three closed pages as a single split in their original order.");
        }
        finally
        {
            window.CloseRequested();
            if (shortcut == null) prefs.Shortcuts.Remove(add);
            else prefs.Shortcuts[add] = shortcut;
            (prefs.Layout, prefs.Sidebar, prefs.HideSidebarUntilHover) = saved;
        }

        void ClickTabCommand(Tab tab, string title)
        {
            // Navigation can retitle the page between the row render and the click.
            var row = window.VisibleTabButton(tab) ?? throw new InvalidOperationException($"Missing strip row for {title} on {tab.Label}.");
            var menu = BrowserWindow.PrepareTabMenu(row)!;
            menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, title))
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        }
    }

    private static async Task ExerciseColumnSplitClicks(App app, string origin, CancellationToken token)
    {
        var prefs = app.Prefs;
        var saved = (prefs.Layout, prefs.Sidebar, prefs.HideSidebarUntilHover, prefs.NarrowsToIcons,
            prefs.PrivateTabsInSeparateWindow, prefs.ListPins);
        prefs.Layout = TabLayout.Sidebar;
        prefs.Sidebar = SidebarState.Full;
        prefs.HideSidebarUntilHover = prefs.NarrowsToIcons = prefs.PrivateTabsInSeparateWindow = prefs.ListPins = false;
        var pin = new Tab { Name = "Split pin", Url = origin + "/split-pin" };
        pin.SetPin(true);
        var first = new Tab { Name = "Split first", Url = origin + "/split-first" };
        var second = new Tab { Name = "Split second", Url = origin + "/split-second" };
        var third = new Tab { Name = "Split third", Url = origin + "/split-third" };
        var space = new Workspace { Tabs = [pin, first, second, third], ActiveId = first.Id,
            Profile = "Profile-" + Guid.NewGuid().ToString("N") };
        var window = app.OpenWindow(new WindowSession { SpaceId = space.Id, Spaces = [space], Width = 1200, Height = 800 },
            show: false);
        window.ShowActivated = window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -30000;
        window.Show();
        async Task Click(Tab tab, bool alt = true)
        {
            await Idle(window, token);
            var button = window.VisibleTabButton(tab) ?? throw new InvalidOperationException(
                $"Missing column button for {tab.Url} from {window.Active?.Url}. Found " +
                string.Join(", ", VisualChildren(window).OfType<Button>().Where(b => b.IsVisible).Select(AutomationProperties.GetName)));
            WithPinSelectionModifiers(alt ? ModifierKeys.Alt : ModifierKeys.None, () =>
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
            await Idle(window, token);
        }
        try
        {
            await WaitFor(window.GetPage(first), "/split-first", token);
            await Idle(window, token);
            await Click(second, alt: false);
            Check(window.Active == second && space.Splits.Count == 0, "A plain column click selects only the clicked tab.");
            await Click(third);
            Check(space.Panes.SequenceEqual([second.Id, third.Id]) && window.Active == third,
                "Alt-click in the column puts the selected page on the right and focuses it.");
            var other = window.GetPage(second);
            await WaitFor(other, "/split-second", token);
            await other.Execute("window.recoverySentinel = 1");
            other.RendererExited(DateTimeOffset.UtcNow);
            for (var n = 0; n < 200 && await other.Execute("window.recoverySentinel") == "1"; n++)
                await Task.Delay(25, token);
            await WaitFor(other, "/split-second", token);
            Check(await other.Execute("window.recoverySentinel") != "1" && window.Active == third &&
                space.Panes.SequenceEqual([second.Id, third.Id]), "The unfocused pane reloads after renderer loss without taking focus.");
            await Click(first, alt: false);
            await Click(third);
            Check(space.Splits.Count == 1 && space.Panes.SequenceEqual([first.Id, third.Id]),
                "Alt-click takes just the chosen half out of another pair.");
            await Click(third);
            Check(space.Splits.Count == 0 && window.Active == first && space.Tabs.Contains(third),
                "Alt-click on the visible half takes it out and leaves its neighbour in front.");
            var shy = window.OpenTab(origin + "/split-private", isPrivate: true);
            shy.Name = "Private split candidate";
            window.Select(first);
            await Idle(window, token);
            await Click(shy);
            Check(space.Splits.Count == 0 && window.Active == shy, "Alt-click across the privacy boundary only selects the tab.");
            await Click(first, alt: false);
            await Click(first);
            Check(window.Active?.Url == Address.Blank && space.Panes.Count == 2 && space.Panes[0] == first.Id,
                "Alt-click on the page in front adds a focused empty pane.");
            window.ExecuteCommand("split");
            window.Select(pin);
            await Idle(window, token);
            await Click(pin);
            Check(window.Active?.Url == Address.Blank && space.Panes.Count == 2 && space.Panes[0] == pin.Id,
                "Alt-click on the active square pin also adds an empty pane beside its live page.");
        }
        finally
        {
            window.CloseRequested();
            (prefs.Layout, prefs.Sidebar, prefs.HideSidebarUntilHover, prefs.NarrowsToIcons,
                prefs.PrivateTabsInSeparateWindow, prefs.ListPins) = saved;
        }
    }

    private static async Task ExerciseRememberedSplitFocus(App app, string origin, CancellationToken token)
    {
        var tabs = Enumerable.Range(0, 3).Select(i => new Tab { Url = origin + $"/split-focus-{i}" }).ToArray();
        var space = new Workspace { Tabs = tabs.ToList(), ActiveId = tabs[2].Id,
            Splits = [[tabs[0].Id, tabs[1].Id]], SplitFocus = [tabs[1].Id] };
        tabs[0].LastUsed = tabs[1].LastUsed.AddDays(1);
        var session = new WindowSession { SpaceId = space.Id, Spaces = [space] };
        var window = app.OpenWindow(session.Snapshot(), show: false);
        window.ShowActivated = false;
        window.ShowInTaskbar = false;
        window.Show();
        try
        {
            await Idle(window, token);
            Check(window.RunShortcut(Key.D1, app.Prefs.UsesSpaces && app.Prefs.SpacesOnControl
                    ? ModifierKeys.Control | ModifierKeys.Alt : ModifierKeys.Control) &&
                window.Active?.Id == tabs[1].Id, "A numbered split row opens its saved pane after the window is restored.");
        }
        finally { window.Close(); }
    }
}
