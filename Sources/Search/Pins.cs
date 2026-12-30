using System.Windows.Automation;

namespace Search.Windows;

internal sealed partial class BrowserWindow
{
    // A focused editor deliberately postpones rebuilding chrome. Reflect an
    // explicit suspension on the live tile without disturbing that editor.
    private readonly Dictionary<Guid, Action> pinSleepUpdates = [];

    private void TrackPinSleep(Button button, Tab tab, Action dim)
    {
        void Sleeping()
        {
            AutomationProperties.SetItemStatus(button, "Sleeping");
            dim();
        }
        pinSleepUpdates[tab.Id] = Sleeping;
        if (tab.Suspended) Sleeping();
    }

    private static readonly Lazy<ControlTemplate> ArcPinTile = new(() =>
        Design.ButtonTemplate(false, "PinHover", sidebar: true, hoverWash: false));

    private void StyleArcPin(Button button, Border mark, bool live, bool picked, bool listed)
    {
        var coloured = live && PinSquareColours;
        if (!live && !Prefs.HighContrastTabs && mark.Child is TextBlock)
            ApplyHoverInk(button, "Muted", "PinHoverText");
        if (!coloured)
        {
            button.Template = ArcPinTile.Value;
            if (live) Design.Use(button, Control.BackgroundProperty, "PinLive");
            else if (picked) Design.Use(button, Control.BackgroundProperty, "Wash");
            else
            {
                void Rest()
                {
                    if (listed) button.Background = Brushes.Transparent;
                    else Design.Use(button, Control.BackgroundProperty, "PinRest");
                }
                Rest();
                button.MouseEnter += (_, _) => Design.Use(button, Control.BackgroundProperty, "PinHover");
                button.MouseLeave += (_, _) => Rest();
            }
        }
        if (picked)
        {
            AutomationProperties.SetItemStatus(button, "Selected");
            var ink = ((Brush)FindResource("Ink")).Clone();
            if (!SystemParameters.HighContrast) ink.Opacity = .35;
            button.BorderBrush = ink;
        }
        if (SystemParameters.HighContrast) return;
        var dark = Design.IsDark(Prefs.Look);
        if (!picked && !coloured && (live || !listed))
        {
            button.BorderBrush = new SolidColorBrush(dark
                ? Color.FromArgb(live ? (byte)41 : (byte)20, 255, 255, 255)
                : Color.FromArgb(live ? (byte)20 : (byte)15, 0, 0, 0));
            button.Loaded += (_, _) =>
            {
                if (button.Template.FindName("Edge", button) is Border edge) edge.BorderThickness = new Thickness(.5);
            };
        }
        if (live)
            button.Loaded += (_, _) =>
            {
                if (button.Template.FindName("Surface", button) is Border surface)
                    surface.Effect = new System.Windows.Media.Effects.DropShadowEffect
                    { BlurRadius = 4, ShadowDepth = 1, Direction = 270, Opacity = dark ? .25 : .08 };
            };
    }

    private async void SleepDisplacedSharedPin(Tab tab)
    {
        // A space exchange finishes before any controller is hidden.
        await System.Windows.Threading.Dispatcher.Yield();
        if (closed || !tab.Waiting || !web.TryGetValue(tab.Id, out var page)) return;
        ForgetFloatingVideo(page);
        await page.SleepDisplacedPin();
    }

    private Uri? ShareableHome(Tab tab)
    {
        var home = tab.PinHome ?? tab.Url;
        if (ImportArc.Page(home) is { } web) return web;
        return Uri.TryCreate(home, UriKind.Absolute, out var address) && tab.IsExtensionOptions(address) &&
            ExtensionEntry.OptionsFor(CurrentExtensions, address) != null ? address : null;
    }

    internal void SharePin(Tab tab)
    {
        if (browser.SharePinnedSplit(tab))
        {
            Draw();
            return;
        }
        if (tab.Private || !browser.Space.Tabs.Contains(tab) ||
            browser.PinUnit(tab).Count > 1 ||
            ShareableHome(tab) is not { } address)
        {
            Status("Only regular web pages and installed extension options can be pinned in every space.");
            return;
        }
        var home = address.AbsoluteUri;
        var shared = Library.SharedPins.Find(pin => pin.Key == home);
        if (shared == null)
        {
            shared = new(tab.Name ?? tab.PinTitle ?? tab.Label, home) { Letter = tab.PinLetter };
            Library.SharedPins.Add(shared);
            if (tab.Pinned)
                (Library.SyncSharedPinIds ??= new(StringComparer.Ordinal))[home] = tab.SyncPinId ?? tab.LivePinId ?? tab.Id;
        }
        if (!browser.Space.Tabs.Any(other => other.SharedPinKey == home))
        {
            PinTree.Leaving(browser.Space, [tab]);
            tab.SetPin(false);
            tab.SharedPinUrl = home;
            tab.PinLetter = string.IsNullOrEmpty(shared.Letter) ? null : shared.Letter;
        }
        app.SpacesChanged();
    }

    internal void RemoveSharedPin(SpacesExport.Pin pin)
    {
        if (pin.Id != null)
        {
            if (browser.TakeSharedPinOut(pin, keepHere: false)) Draw();
            return;
        }
        if (!Library.SharedPins.Remove(pin)) return;
        foreach (var space in SpaceRows.Concat(app.OtherSpaces(this)).Where(space => space.Profile == browser.Space.Profile))
        {
            foreach (var tab in space.Tabs.Where(tab => tab.SharedPinKey == pin.Key).ToArray())
            {
                tab.SharedPinUrl = null;
            tab.PinLetter = null;
                if (tab.LastUsed == DateTimeOffset.MinValue && space.ActiveId != tab.Id &&
                    !space.Splits.Any(split => split.Contains(tab.Id))) space.Tabs.Remove(tab);
            }
        }
        app.SpacesChanged();
    }

    internal void ShowSharedPins()
    {
        if (Library.SharedPins.Count == 0)
        {
            Status("Right-click a web tab and choose Pin in every space.");
            return;
        }
        var menu = Design.Menu(SharedPinEntries.Select<SpacesExport.Pin, (string, Action?)>(
            pin => ("Unpin " + pin.Title, () => RemoveSharedPin(pin))));
        Design.ShowMenu(settings ?? (FrameworkElement)sidebar, menu);
    }

    private Tab? SharedPage(SpacesExport.Pin pin) =>
        browser.SharedPage(pin);

    private SpacesExport.Pin[] SharedPinEntries => Library.SharedPins.Where(pin =>
        SharedPage(pin) is not { } page || browser.PinUnit(page)[0] == page).ToArray();

    private void KeepSharedPinHere(SpacesExport.Pin pin)
    {
        if (browser.TakeSharedPinOut(pin, keepHere: true)) Draw();
    }

    internal Tab OpenSharedPin(SpacesExport.Pin pin, bool focusPane = false)
    {
        if (!Library.SharedPins.Contains(pin) || Browser.SharedPinAddress(pin.Url, splitMember: pin.Id != null) is null &&
            !(pin.Id == null && Uri.TryCreate(pin.Url, UriKind.Absolute, out var address) && ExtensionEntry.IsPageAddress(address)))
            throw new ArgumentException("This pin is not in the current profile.", nameof(pin));
        if (SharedPage(pin) is { } existing)
        {
            var target = focusPane || pin.Id == null ? existing : browser.SplitEntry(existing);
            Select(target);
            return target;
        }
        var tab = MakeSharedPinTab(pin);
        TakeLiveTwin(tab);
        Draw();
        app.Dirty();
        return tab;
    }

    private Tab MakeSharedPinTab(SpacesExport.Pin pin, bool select = true)
    {
        var tab = browser.Open(pin.Url, select: select);
        tab.Title = pin.Title;
        tab.SharedPinUrl = pin.Url;
        tab.SharedPinId = pin.Id;
        tab.PinLetter = string.IsNullOrEmpty(pin.Letter) ? null : pin.Letter;
        return tab;
    }

    private void OpenSharedCopy(SpacesExport.Pin pin, bool foreground = true)
    {
        if (!Library.SharedPins.Contains(pin)) return;
        if (Uri.TryCreate(pin.Url, UriKind.Absolute, out var address) && ExtensionEntry.IsPageAddress(address))
        {
            if (ExtensionEntry.OptionsFor(CurrentExtensions, address) is { } entry)
                OpenExtensionOptions(CurrentExtensions, address.Host, entry, foreground);
            else Status("This extension’s options are unavailable in this profile.");
            return;
        }
        OpenTab(pin.Url, foreground: foreground);
    }

    private Button SharedPinButton(SpacesExport.Pin pin)
    {
        var live = SharedPage(pin);
        var shown = live ?? new Tab
        {
            Title = pin.Title, Url = pin.Url, SharedPinUrl = pin.Url,
            PinLetter = string.IsNullOrEmpty(pin.Letter) ? null : pin.Letter
        };
        var unit = live == null ? [shown] : browser.PinUnit(live);
        var mark = MakeTabBadge(shown, tile: true);
        var active = Active is { } current && unit.Contains(current);
        var selected = active || live != null && browser.Selection.Contains(live.Id);
        if (!selected && !PinSquareColours && PinLooksAsleep(shown)) mark.Opacity = .45;
        var badge = WithUnreadBadge(shown, mark);
        FrameworkElement icon = WithActivity(shown, badge, true, OpeningIcons && Prefs.OpenedIconPills);
        if (unit.Count > 1)
        {
            var panes = new System.Windows.Controls.Primitives.UniformGrid { Rows = unit.Count > 2 ? 2 : 1, Columns = 2 };
            foreach (var pane in unit)
                panes.Children.Add(new Viewbox { MaxWidth = 12, MaxHeight = 12, Child = MakeTabBadge(pane, tile: true) });
            icon = panes;
        }
        var title = unit.Count == 1 ? pin.Title : string.Join(" / ", unit.Select(tab => tab.Label));
        var button = Design.Button(icon, title, () =>
        {
            var modifiers = Keyboard.Modifiers;
            if (Prefs.PinControlNewTab && modifiers.HasFlag(Ctrl))
            {
                if (live is not null) ControlClickPin(live);
                else OpenSharedCopy(pin, foreground: false);
            }
            else if (modifiers == Alt) PickSplitTab(live ?? MakeSharedPinTab(pin, select: false));
            else OpenSharedPin(pin);
        }, active ? "Wash" : "Tile");
        System.Windows.Automation.AutomationProperties.SetAutomationId(button, "SharedPin-" + pin.Key);
        if (!top && !OpeningIcons)
        {
            Design.Use(button, Control.BackgroundProperty, active ? "PinLive" : "PinRest");
            button.Template = (active ? Design.SidebarSelection : Design.SidebarPin).Value;
        }
        if (!top && !OpeningIcons && active && UseLiquidTab(square: true))
            MatchSidebarSelection(button, Active!.Id, liquid: true);
        shortcutRows[pin.Key] = button;
        if (!active && live != null)
            TrackPinSleep(button, live, () => { if (!PinSquareColours) mark.Opacity = .45; });
        foreach (var pane in unit.Skip(1)) shortcutRows[pane.SharedPinKey!] = button;
        AttachPreview(button, shown);
        button.Margin = new Thickness(1);
        button.Padding = new Thickness(4);
        button.Height = Prefs.RoomyTabs && !icons ? 38 : 32;
        if (!Prefs.ArcSidebar || top || icons) button.Width = icons ? 32 : Prefs.RoomyTabs ? 42 : 34;
        if (active && PinSquareColours) ColourPin(button, mark);
        if (ArcColumn)
            StyleArcPin(button, mark, active, unit.Any(tab => browser.Selection.Contains(tab.Id)), listed: false);
        MarkKeptAwake(button, mark, shown, selected, square: true);
        if (active && !top && SystemParameters.HighContrast) button.BorderBrush = SystemColors.WindowTextBrush;
        if (top) SizeStripPin(button);
        if (OpeningIcons) ConfigureOpenedIconRow(button, shown, icon, active, true);
        button.PreviewMouseLeftButtonDown += (_, args) =>
        {
            if (live is not null && !OnTileControl(args.OriginalSource)) PinPress(live, args);
        };
        button.ContextMenu = live is { SharedPinId: not null } ? new ContextMenu { Tag = (Func<ContextMenu>)(() => TabMenu(live)) } : Design.Menu([
            ("Open in new tab", () => OpenSharedCopy(pin)),
            ("Put Tab to Sleep", live == null ? null : () =>
            {
                if (SharedPage(pin) is { } opened) SleepByHand(opened);
            }),
            ("Site Information…", Address.IsBookmark(pin.Url) ? () =>
            {
                if (Library.SharedPins.Contains(pin)) ShowSiteInformation(OpenSharedPin(pin, focusPane: true));
            } : null),
            ("Rename pin", () =>
            {
                if (AskText("Rename pin", pin.Title) is not { Length: > 0 } name) return;
                var index = Library.SharedPins.IndexOf(pin);
                if (index < 0) return;
                Library.SharedPins[index] = pin with { Title = name };
                app.SpacesChanged();
            }),
            ("Unpin from every space", () => RemoveSharedPin(pin)),
            ("Close page", () => { if (SharedPage(pin) is { } page) CloseTab(page, single: true); })
        ]);
        if (live is { SharedPinId: not null }) button.ContextMenuOpening += (_, _) => PrepareTabMenu(button);
        return button;
    }

    private IEnumerable<Tab> LocalTabs()
    {
        if (browser.HidesPins) return browser.DrawnTabs;
        var shared = Library.SharedPins.Select(pin => pin.Key).ToHashSet(StringComparer.Ordinal);
        return browser.Space.Tabs.Where(tab => tab.SharedPinKey is not { } key || !shared.Contains(key));
    }

    private bool SelectNumberedTab(int index)
    {
        var targets = TabTargets();
        var sharedCount = CountSharedTargets;
        var slot = Browser.NumberIndex(index + 1, sharedCount + targets.Count);
        if (slot < 0) return false;
        if (slot < sharedCount)
        {
            var pin = SharedPinEntries[slot];
            if (SharedPage(pin) is { } live && browser.PreviousForNumber(live) is { } prior) Select(prior);
            else OpenSharedPin(pin);
        }
        else
        {
            var target = targets[slot - sharedCount];
            if (browser.PreviousForNumber(target.Page) is { } previous) Select(previous);
            else Select(target.Page, keepFolded: target.Folded);
        }
        return true;
    }

    private Guid? pinOpenedOnPress;

    private void PinPress(Tab tab, MouseButtonEventArgs args)
    {
        if (args.ClickCount == 1) pinOpenedOnPress = tab != Active ? tab.Id : null;
        if (Keyboard.Modifiers != ModifierKeys.None || args.ClickCount != 2) return;
        args.Handled = true;
        if (!PinIconHome.GoesHome(args.ClickCount, tab == Active, pinOpenedOnPress == tab.Id, PinIconHome.Away(tab))) return;
        if (PinIconHome.Away(tab)) GoToPinHome(tab);
        else EditPinLetter(tab);
    }

    internal void GoToPinHome(Tab tab)
    {
        if ((tab.SharedPinUrl ?? tab.PinHome) is not { } home) return;
        Select(tab);
        if (Active == tab && Uri.TryCreate(home, UriKind.Absolute, out var address) && tab.IsExtensionOptions(address))
        {
            ActivePage?.Navigate(address);
            return;
        }
        Navigate(home);
    }

    private void EditPinLetter(Tab tab)
    {
        if (AskText("Change pin letter", tab.PinLetter ?? "") is not { } value) return;
        var letter = value.Length == 0 ? null : System.Globalization.StringInfo.GetNextTextElement(value);
        tab.PinLetter = letter;
        browser.UpdateSharedPin(tab, pin => pin with { Letter = letter ?? (pin.Id == null ? "" : null) });
        DrawChrome();
        app.Dirty();
    }

    internal void ControlClickPin(Tab tab)
    {
        browser.Selection.Clear();
        if (browser.ControlClickPin(tab) is not { } copy) return;
        if (Uri.TryCreate(copy.Url, UriKind.Absolute, out var home) && tab.IsExtensionOptions(home))
            copy.OpenedExtensionOptions = home;
        Draw();
        app.Dirty();
    }

    private void PickTab(Tab tab)
    {
        var modifiers = Keyboard.Modifiers;
        if (modifiers == Alt) PickSplitTab(tab);
        else if (tab.IsPin && Prefs.PinControlNewTab && modifiers == Ctrl) ControlClickPin(tab);
        else if (modifiers is Ctrl or Shift || modifiers == (Ctrl | Shift))
        {
            browser.ExtendSelection(tab, modifiers.HasFlag(Shift), modifiers.HasFlag(Ctrl));
            DrawChrome();
        }
        else if (tab == Active && browser.Selection.Count == 0 && !tab.IsPin) ClickCurrentTab(tab);
        else Select(tab);
    }

    private void AddTabPinCommands(ContextMenu menu, Tab tab, Tab[] picked)
    {
        var slot = 0;
        MenuItem Add(string name, Action run)
        {
            var item = SectionMenuItem(name, run);
            menu.Items.Insert(slot++, item);
            return item;
        }
        if (picked.Length < 2)
        {
            Tab[] single = [tab];
            if (!tab.IsPin)
            {
                var split = browser.CanPinSplit(tab);
                var canPin = browser.CanChangePins(single, pinned: true);
                Add(split ? "Pin Split View" : "Pin tab", () => SetPins(single, pinned: true)).IsEnabled = canPin;
                if (Prefs.ShowsPinRows && !split)
                    Add("Pin as Row", () => SetPins(single, pinned: true, listed: true)).IsEnabled = canPin;
                if (browser.CanFilePinRows(single)) AddFolderCommands(single, "New Folder");
            }
            else if (tab.Pinned)
            {
                Add("Unpin tab", () => SetPins(single, pinned: false)).IsEnabled = browser.CanChangePins(single, pinned: false);
                if (browser.CanChangePinDisplay(tab))
                {
                    var listed = !tab.PinnedAsRow;
                    Add(listed ? "Show as Row" : "Show as Square", () =>
                    {
                        if (browser.ChangePinDisplay(tab, listed)) FolderChanged();
                    });
                }
                if (Prefs.ShowsPinRows && Prefs.PinFolders)
                {
                    var fileable = browser.CanFilePinRows(single);
                    var parent = fileable ? browser.Space.Groups.Find(folder => folder.Id == tab.GroupId && folder.PinFolder) : null;
                    Add("New Live Folder…", () => AskForFeed(parent));
                    if (fileable) AddFolderCommands(single, "New Folder");
                }
            }
            if (tab.SharedPinId != null && Library.SharedPins.Find(pin => pin.Key == tab.SharedPinKey) is { } shared)
            {
                Add("Only in This Space", () => KeepSharedPinHere(shared));
                Add("Unpin", () => RemoveSharedPin(shared));
                Add("Delete", () => CloseTab(tab, single: true, deletePin: true));
            }
            else if (tab.Pinned && browser.CanSharePinnedSplit(tab))
                Add("Keep in Every Space", () => SharePin(tab));
            else if (browser.PinUnit(tab).Count == 1 && tab.SharedPinUrl == null)
                Add(Prefs.UsesSpaces && tab.Pinned ? "Keep in Every Space" : "Pin in every space", () => SharePin(tab));
            return;
        }

        if (browser.CanChangePins(picked, pinned: true))
        {
            Add($"Pin {picked.Length} Tabs", () => SetPins(picked, pinned: true));
            if (Prefs.ShowsPinRows) Add($"Pin {picked.Length} Tabs as Rows", () => SetPins(picked, pinned: true, listed: true));
        }
        else if (browser.CanChangePins(picked, pinned: false))
        {
            Add($"Unpin {picked.Length} Tabs", () => SetPins(picked, pinned: false));
        }
        if (browser.CanFilePinRows(picked))
        {
            var noun = picked.All(item => item.IsPin) ? "Pins" : "Tabs";
            AddFolderCommands(picked, $"New Folder with {picked.Length} {noun}");
        }

        void AddFolderCommands(Tab[] tabs, string name)
        {
            Add(name, () => CreateFolderWithPinRows(tabs));
            if (PinRowFolderMenu(tabs) is { } folders) menu.Items.Insert(slot++, folders);
        }
    }

    private void SetPins(Tab[] tabs, bool pinned, bool listed = false)
    {
        if (!browser.SetPins(tabs, pinned, listed)) return;
        Draw();
        app.Dirty();
    }

    private FrameworkElement PinGrid(IReadOnlyList<Button> buttons, bool listed)
    {
        var grid = new Canvas
        {
            Margin = new Thickness(0, 0, 0, listed ? Metrics.tabGap : ArcColumn ? 12 : 10), HorizontalAlignment = HorizontalAlignment.Stretch,
            AllowDrop = true, Background = Brushes.Transparent
        };
        AutomationProperties.SetAutomationId(grid, listed ? "ListedPinGrid" : "PinGrid");
        var ghost = new Border { IsHitTestVisible = false, Opacity = .65, Visibility = Visibility.Collapsed };
        AutomationProperties.SetAutomationId(ghost, "PinDropSlot");
        Design.Use(ghost, Border.BackgroundProperty, "Hover");
        Design.Use(ghost, Border.BorderBrushProperty, "Muted");
        ghost.BorderThickness = new Thickness(1);
        foreach (var button in buttons)
        {
            button.Margin = new Thickness(0);
            button.MinHeight = 0;
            grid.Children.Add(button);
        }
        grid.Children.Add(ghost);
        Button? carried = null;
        int? opening = null;

        CornerRadius Corners(PinCell cell) => new(ArcColumn ? 12 : PinDrop.Radius(Prefs.PinCorner, Math.Min(cell.Width, cell.Height)));

        static void Place(FrameworkElement tile, PinCell cell)
        {
            Canvas.SetLeft(tile, cell.X);
            Canvas.SetTop(tile, cell.Y);
            tile.Width = cell.Width;
            tile.Height = cell.Height;
        }

        void Arrange(double width)
        {
            var cells = PinDrop.Cells(buttons.Count + (opening.HasValue && carried == null ? 1 : 0), Math.Max(20, width), Prefs, listed);
            var index = 0;
            foreach (var button in buttons)
            {
                if (button == carried) continue;
                if (index == opening) index++;
                var cell = cells[index++];
                Place(button, cell);
                button.Tag = Corners(cell);
            }
            if (opening is int slot)
            {
                var cell = cells[slot];
                Place(ghost, cell);
                ghost.CornerRadius = Corners(cell);
            }
            grid.Height = cells[^1].Y + cells[^1].Height;
        }
        Arrange(LiveColumnWidth - sidebar.Margin.Left - sidebar.Margin.Right);
        grid.SizeChanged += (_, args) => { if (args.WidthChanged) Arrange(args.NewSize.Width); };
        grid.PreviewDragOver += (_, args) => Locate(args, drop: false);
        grid.PreviewDrop += (_, args) => Locate(args, drop: true);
        grid.PreviewDragLeave += (_, args) =>
        {
            if (!new Rect(grid.RenderSize).Contains(args.GetPosition(grid))) Clear();
        };
        grid.Unloaded += (_, _) => Clear();
        return grid;

        void Clear()
        {
            if (clearSidebarDrop == Clear) clearSidebarDrop = null;
            if (!opening.HasValue) return;
            if (carried != null) carried.Visibility = Visibility.Visible;
            carried = null;
            opening = null;
            ghost.Child = null;
            ghost.Visibility = Visibility.Collapsed;
            Arrange(grid.ActualWidth);
        }

        void Locate(DragEventArgs args, bool drop)
        {
            if (DraggedTab(args) is not { } moved || moved.Private || moved.SharedPinUrl != null ||
                !moved.Pinned && Address.IsInternal(moved.Url))
            {
                Clear();
                return;
            }
            var icon = shortcutRows.GetValueOrDefault(browser.PinUnit(moved)[0].Id);
            var source = icon is Button tile && buttons.Contains(tile) ? tile : null;
            var cells = PinDrop.Cells(buttons.Count + (source == null ? 1 : 0), Math.Max(20, grid.ActualWidth), Prefs, listed);
            var point = args.GetPosition(grid);
            var sharedCount = listed ? 0 : SharedPinEntries.Count(pin => !ShowsSharedPinAsRow(pin));
            var slot = PinDrop.LocalSlot(PinDrop.GridSlot(point.X, point.Y, cells), cells.Length, sharedCount);
            if (slot >= cells.Length) return;
            args.Handled = true;
            args.Effects = DragDropEffects.Move;
            if (drop)
            {
                Clear();
                if (browser.DropTab(moved, listed ? DropZone.Listed : DropZone.Squares, slot - sharedCount))
                {
                    Draw();
                    app.Dirty();
                }
                return;
            }
            if (opening == slot && carried == source) return;
            if (!opening.HasValue)
            {
                clearSidebarDrop?.Invoke();
                clearSidebarDrop = Clear;
                ghost.Child = MakeTabBadge(moved, tile: true, listed: listed);
                ghost.Visibility = Visibility.Visible;
                carried = source;
                if (carried != null) carried.Visibility = Visibility.Hidden;
            }
            opening = slot;
            Arrange(grid.ActualWidth);
        }
    }

    private bool PinLooksAsleep(Tab tab)
    {
        // Sleep.Windows records successful suspension and resume on the tab.
        // Avoid a synchronous WebView query per row as the viewport changes.
        var asleep = tab.PutDown || tab.Waiting || tab.Suspended;
        return PinIconHome.LooksAsleep(asleep, tab.IsPin, tab.Waiting, Prefs.DimWaitingPins);
    }

    private void ClearLooseTabs() => CloseSet(TabCloseAction.Clear);
}

internal sealed partial class TabPage
{
    internal async Task SleepDisplacedPin()
    {
        await StartAsync();
        if (disposed || visible || !Tab.Waiting || Core is not { IsSuspended: false } core) return;
        SetVisible(false);
        if (InPicture)
            await Execute("document.exitPictureInPicture?.().catch(() => {})");
        if (disposed || visible || !Tab.Waiting || await SuspendPage(core, SleepState, check: null)) return;
        // A playing document can refuse native suspension. Pause its media
        // before retrying so the parked page can keep its Back history.
        if (disposed || visible || !Tab.Waiting) return;
        await RunOnMediaFrames("document.querySelectorAll('audio,video').forEach(media => media.pause())");
        if (!disposed && !visible && Tab.Waiting)
            await SuspendPage(core, SleepState, check: null);
    }
}
