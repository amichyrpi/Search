using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using FoldGesture = Search.Core.Fold;

namespace Search.Windows;

internal sealed partial class BrowserWindow
{
    private FrameworkElement? addressAnchor;
    private double? draggingWidth;
    private double LiveColumnWidth => ShowsInlineSpaceCreation ? Math.Max(216, draggingWidth ?? Prefs.ColumnWidth)
        : draggingWidth ?? (OpeningIcons ? Math.Clamp(Prefs.SidebarWidth, Metrics.sideMin, Metrics.sideMax) : Prefs.ColumnWidth);
    private bool DraggedStrip => draggingWidth == null ? Prefs.NarrowStrip : draggingWidth == Metrics.iconColumn;
    private ScrollViewer? tabScroller;
    private TabRowsWindow? looseTabRun;
    private Action? refreshBookmarkDoor;
    private double tabScroll;
    private bool icons;
    private bool top;
    private bool barHidden;
    private bool renderTopBar;
    private bool WatchFoldEdge => FoldGesture.EdgeWatched(!top, Prefs.HideSidebarUntilHover, Prefs.FoldStaysPut, hiddenRevealed);

    internal static bool ShowColumnSeam(bool onFrame, bool onGlass, bool homeBehind) =>
        !onFrame && !onGlass && !homeBehind;

    private void DrawChrome(bool pointerFold = false)
    {
        if (closed || Welcoming) return;
        var wasVisible = wasColumnVisible == true;
        if (draggingWidth != null) return; // Keep capture on the resize thumb until release.
        spareHome = null;
        looseTabRun = null;
        refreshBookmarkDoor = null;
        chromeRefreshPending = false;
        pendingRow = null;
        backgroundRows.Clear();
        refreshedRows.Clear();
        backgroundChromeTimer.Stop();
        RememberSidebarSelection();
        adjustHeader = null;
        edgeColumn.Child = null;
        if (tabScroller is not null) tabScroll = top ? tabScroller.HorizontalOffset : tabScroller.VerticalOffset;
        ResetShortcutRows();
        spacePaint = null;
        KeepPageMounted(chrome.Children, scene);
        chrome.RowDefinitions.Clear();
        chrome.ColumnDefinitions.Clear();
        sidebar.Children.Clear();
        KeepPageMounted(page.Children, stageCard);
        // Keep the live page in place when only the header or bookmarks change.
        if (cardBody.Children.Count > 1) cardBody.Children.RemoveRange(0, cardBody.Children.Count - 1);
        KeepPageMounted(scene.Children, page);
        addressAnchor = null;
        top = Prefs.Layout == TabLayout.AcrossTop;
        if (!Prefs.HideSidebarUntilHover || top || Prefs.Sidebar == SidebarState.Hidden) DockedOverride = false;
        if (top || Prefs.HideSidebarUntilHover || !Prefs.ShowSidebarButton || ButtonFold != Prefs.Sidebar)
            ButtonFold = null;
        if (keyboardReveal && !CanFloatSidebar) hiddenRevealed = false;
        if (!WantsEdgeColumn || ButtonFold != null && !keyboardReveal) hiddenRevealed = false;
        if (!hiddenRevealed) keyboardReveal = false;
        icons = !top && !ShowsInlineSpaceCreation && (OpeningIcons || (draggingWidth == null ? Prefs.IconColumn : DraggedStrip));
        barHidden = little || RestingFolded;
        UpdateFoldCorners();
        renderTopBar = top && !barHidden;
        var card = PageIsCard;
        SetWindowMaterial(card ? "Frame" : "Ground");
        sidebar.Background = Brushes.Transparent;
        var homeWall = HomeCoversChrome(true) ? HomeWall(new Size(chrome.ActualWidth, chrome.ActualHeight)) : null;
        if (homeWall == null) AddSpaceWash();

        chrome.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        chrome.RowDefinitions.Add(new RowDefinition());
        FrameworkElement? headerStrip = null;
        if (renderTopBar)
        {
            headerStrip = MakeTopStrip();
            chrome.Children.Add(headerStrip);
        }

        Grid.SetRow(scene, 1);
        scene.ColumnDefinitions.Clear();
        var sideWidth = LiveColumnWidth;
        if (OpeningIcons)
        {
            var space = new GridLength(Design.IconColumn);
            var rest = new GridLength(1, GridUnitType.Star);
            scene.ColumnDefinitions.Add(new ColumnDefinition { Width = Prefs.SidebarOnRight ? rest : space });
            scene.ColumnDefinitions.Add(new ColumnDefinition { Width = Prefs.SidebarOnRight ? space : rest });
            Grid.SetColumn(page, Prefs.SidebarOnRight ? 0 : 1);
        }
        else if (!top && !barHidden)
        {
            var left = !Prefs.SidebarOnRight;
            scene.ColumnDefinitions.Add(new ColumnDefinition { Width = left ? new GridLength(icons ? Design.IconColumn : sideWidth) : new GridLength(1, GridUnitType.Star) });
            // The resize hit area straddles the boundary. It consumes no page width.
            scene.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0) });
            scene.ColumnDefinitions.Add(new ColumnDefinition { Width = left ? new GridLength(1, GridUnitType.Star) : new GridLength(icons ? Design.IconColumn : sideWidth) });
            Grid.SetColumn(sidebar, left ? 0 : 2);
            Grid.SetColumn(page, left ? 2 : 0);
            scene.Children.Add(sidebar);
            var grip = MakeColumnEdge(left, card);
            Panel.SetZIndex(grip, 2);
            double grabbed = 0, pointer = 0;
            grip.PreviewMouseDoubleClick += (_, args) =>
            {
                args.Handled = true;
                Prefs.HoldSidebar(Metrics.side);
                FinishColumnResize();
            };
            grip.DragStarted += (_, _) =>
            {
                grabbed = icons ? Metrics.narrowLine - SideBar.stripPull : sideWidth;
                pointer = Mouse.GetPosition(this).X;
            };
            grip.DragDelta += (_, _) =>
            {
                var wanted = grabbed + (Mouse.GetPosition(this).X - pointer) * (left ? 1 : -1);
                ResizeColumn(wanted);
            };
            grip.DragCompleted += (_, args) =>
            {
                if (!args.Canceled && draggingWidth.HasValue) Prefs.HoldSidebar(draggingWidth.Value);
                FinishColumnResize();
            };
            Grid.SetColumn(grip, 1);
            scene.Children.Add(grip);
            MakeSidebar();
        }
        else
        {
            columnNav = null;
            scene.ColumnDefinitions.Add(new ColumnDefinition());
            Grid.SetColumn(page, 0);
        }
        DockWebPanel(beforeToolbar: true);
        if (!little && Prefs.Toolbar && !PaneToolbarsShown)
        {
            var field = MakePageToolbar();
            DockPanel.SetDock(field, Dock.Top);
            cardBody.Children.Insert(cardBody.Children.Count - 1, field);
        }
        if (!little && !browser.HidesPins && Prefs.BookmarksBarForTab(barHidden, Active?.Url is null or Address.Blank) &&
            (Library.Bookmarks.Count > 0 || Library.BookmarkFolders.Count > 0))
        {
            var bar = MakeBookmarksBar();
            DockPanel.SetDock(bar, Dock.Top);
            if (card && (!Prefs.Toolbar || PaneToolbarsShown || homeWall != null))
            {
                // Share the card's top gap equally above and below the floating bar.
                bar.Margin = new Thickness(0, Design.CardGap / 2, 0, -Design.CardGap / 2);
                DockBesidePage(bar);
            }
            else
                cardBody.Children.Insert(cardBody.Children.Count - 1, bar);
        }
        DockPanel.SetDock(accessory, Dock.Right);
        DockWebPanel(beforeToolbar: false);
        DockBesidePage(accessory);
        var gap = card ? Design.CardGap : 0;
        stageCard.Margin = new Thickness(barHidden || Prefs.SidebarOnRight ? gap : 0, gap,
            barHidden || !Prefs.SidebarOnRight ? gap : 0, gap);
        stageCard.SetCard(card ? Design.CardRadius : 0);
        stageCard.WallpaperPage = card && homeWall != null;
        PaintStageGround();
        UpdateSplitCards(card);
        Design.Use(stageCard, Border.BorderBrushProperty, "PageEdgeInk");
        stageCard.AllowDrop = true;
        stageCard.Drop -= DropOnPage;
        stageCard.Drop += DropOnPage;
        ArrangeWebInspector();
        ArrangeDeveloperLite();
        if (barHidden && !little && !browser.HidesPins) AddDownloadDoor(downloadEdge);
        if (little && !fullScreen)
        {
            headerStrip = MakeTopStrip();
            chrome.Children.Add(headerStrip);
        }
        if (ButtonFold == SidebarState.Hidden && barHidden && !little && !fullScreen &&
            (!Prefs.Toolbar || PaneToolbarsShown))
        {
            // With both bars gone, leave a small way back on the folded side.
            var reveal = Design.Button(Symbols.Draw(Prefs.SidebarOnRight ? "sidebar.right" : "sidebar.left", size: 14),
                "Fold or show tabs (Ctrl+S)", FoldFromButton);
            reveal.Width = reveal.Height = reveal.MinHeight = 26;
            reveal.Padding = new Thickness(0);
            reveal.Margin = new Thickness(Design.CardGap);
            reveal.VerticalAlignment = VerticalAlignment.Top;
            reveal.HorizontalAlignment = Prefs.SidebarOnRight ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            Design.Use(reveal, Control.BackgroundProperty, "Ground");
            Panel.SetZIndex(reveal, 2);
            scene.Children.Add(reveal);
        }
        PresentFold(wasVisible, pointerFold);
        RefreshEdgeTracking();
        if (homeWall != null) PaintHomeChrome(homeWall, headerStrip != null);
        if (!top && !barHidden && !OverPage && ShowColumnSeam(card, GlassActive, homeWall != null))
        {
            // The one-point seam lives on the column's side of the resize target.
            var seam = new Border
            {
                Width = 1, IsHitTestVisible = false,
                HorizontalAlignment = Prefs.SidebarOnRight ? HorizontalAlignment.Left : HorizontalAlignment.Right
            };
            AutomationProperties.SetAutomationId(seam, "ColumnHairline");
            Design.Use(seam, Border.BackgroundProperty, "Hairline");
            Grid.SetColumn(seam, Grid.GetColumn(sidebar));
            scene.Children.Add(seam);
        }
        RestoreHints();
        ApplySpacesSpreadLayout();
    }

    private bool StableColumn => CanRefreshColumn && !chromeRefreshPending && !backgroundChromeTimer.IsEnabled;

    private bool CanRefreshColumn =>
        !top && !OpeningIcons && !barHidden && !OverPage && !fullScreen && !little &&
        !EditingChrome && draggingWidth == null &&
        !ShowsInlineSpaceCreation && activeTabDrag == null && peek == null && browser.Selection.Count == 0 &&
        browser.Space.Panes.Count == 1;

    // Both rows must already belong to this ungrouped run. Switching a pin,
    // opening a folder or changing the chrome still goes through DrawChrome.
    private bool SwitchColumnRow(Tab previous)
    {
        if (!StableColumn || Prefs.Toolbar || websitePanel != null || previous.Private ||
            Active is not { Private: false } next || paneBorders.Count != 1 || !Equals(paneBorders[0].Tag, previous.Id) ||
            looseTabRun is not { IsLoaded: true } run || tabScroller is not { IsLoaded: true } scroller ||
            web.GetValueOrDefault(previous.Id)?.WebInspectorOpen == true ||
            web.GetValueOrDefault(next.Id)?.WebInspectorOpen == true) return false;
        var wasHome = previous.Url == Address.Blank && !web.ContainsKey(previous.Id);
        var home = next.Url == Address.Blank && !web.ContainsKey(next.Id);
        if (wasHome != home && HomeChangesColumn) return false;
        // On a live address commit, share the row refresh with WebView2's
        // navigation events. Keep the address in sync even if an editor opens
        // before the queued refresh. Home and actual switches update inline.
        if (previous == next && !next.Suspended && web.GetValueOrDefault(next.Id) is
            { View.IsVisible: true, Core: not null } live && paneBorders[0].Child == live.View)
        {
            if (addressAnchor is Button field) RefreshRestingAddress(field);
            QueuePageChrome(next);
            return true;
        }
        if (previous == next ? !run.RefreshRow(next) : !run.Switch(previous, next, scroller)) return false;
        RefreshColumnPage();
        RestoreHints();
        return true;
    }

    private void RefreshColumnPage()
    {
        UnsettleGlass();
        if (addressAnchor is Button field) RefreshRestingAddress(field);
        if (columnNav is { } navigation) RefreshNavigationButtons(navigation.Back, navigation.Forward, navigation.Reload, NavigationFor());
        refreshBookmarkDoor?.Invoke();
        ArrangeWebInspector();
        ArrangeDeveloperLite();
        RefreshPlayers();
    }

    // Glass owns the frame even with “Show behind the tabs” enabled.
    // Match HomeCoversChrome so that setting doesn't force a column rebuild.
    private bool HomeChangesColumn => !GlassActive && Prefs.HomeThemeBehindSidebar && CurrentTheme != HomeTheme.Off ||
        Prefs.BookmarksBarForTab(false, false) != Prefs.BookmarksBarForTab(false, true);

    private bool CanInsertColumnRow(Tab previous, bool blank)
    {
        if (looseTabRun is not { IsLoaded: true } || tabScroller is not { IsLoaded: true } || !StableColumn) return false;
        var home = previous.Url == Address.Blank && !web.ContainsKey(previous.Id);
        if (home && blank) return true;
        if (Prefs.Toolbar || websitePanel != null || home != blank && HomeChangesColumn) return false;
        // The first live address can add a divider or its Clear action.
        // Look at the mounted rows, since OpenLink has already modified Tabs.
        if (home && Prefs.ShowsPinRows && !looseTabRun.HasOtherWebPage(previous)) return false;
        return home || web.GetValueOrDefault(previous.Id) is { IsDisposed: false, WebInspectorOpen: false };
    }

    private bool RemoveColumnRow(Tab removed)
    {
        if (!StableColumn || Prefs.Toolbar || websitePanel != null || removed.Private || removed.IsPin ||
            Active is not { Private: false } next || paneBorders.Count != 1 || paneBorders[0].Tag is not Guid old ||
            looseTabRun is not { IsLoaded: true } run || tabScroller is not { IsLoaded: true } scroller ||
            web.GetValueOrDefault(next.Id)?.WebInspectorOpen == true) return false;
        // A kept-items divider can disappear with the last real page.
        if (removed.Url != Address.Blank && Prefs.ShowsPinRows && !run.HasOtherWebPage(removed)) return false;
        if (old == removed.Id)
        {
            var home = next.Url == Address.Blank && !web.ContainsKey(next.Id);
            if (home != (removed.Url == Address.Blank) && HomeChangesColumn) return false;
        }
        else if (old != next.Id) return false;
        if (!run.RemoveTab(removed, next, scroller)) return false;
        if (old == removed.Id) RefreshColumnPage();
        RestoreHints();
        return true;
    }

    private bool InsertColumnRow(Tab previous, Tab? background = null)
    {
        if ((background ?? Active) is not { Private: false, Pinned: false, GroupId: null } next || next.IsPin || next.SharedPinUrl != null ||
            paneBorders.Count != 1 || !Equals(paneBorders[0].Tag, previous.Id) ||
            looseTabRun is not { } run || tabScroller is not { } scroller ||
            !run.Insert(browser.Space.Tabs, previous, next, scroller, foreground: background == null)) return false;
        if (background == null && (next.Url != Address.Blank || previous.Url != Address.Blank || web.ContainsKey(previous.Id)))
            RefreshColumnPage();
        RestoreHints();
        return true;
    }

    // WebView2CompositionControl needs a stable presentation source while
    // controls around the page are rebuilt.
    private static void KeepPageMounted(UIElementCollection children, UIElement live)
    {
        for (var index = children.Count - 1; index >= 0; index--)
            if (children[index] != live) children.RemoveAt(index);
        if (!children.Contains(live)) children.Add(live);
    }

    private void DockBesidePage(UIElement panel)
    {
        var index = page.Children.IndexOf(stageCard);
        page.Children.Insert(index >= 0 ? index : page.Children.Count, panel);
    }

    private Func<double, bool>? adjustHeader;

    internal void ResizeColumn(double wanted)
    {
        var held = SideBar.held(ShowsInlineSpaceCreation ? Math.Max(216, wanted) : wanted, Prefs.NarrowsToIcons);
        var width = held.width ?? Metrics.iconColumn;
        if (width == LiveColumnWidth && held.narrow == icons) return;
        draggingWidth = width;
        scene.ColumnDefinitions[Grid.GetColumn(sidebar)].Width = new GridLength(width);
        // Keep both the thumb and the live page mounted. Rebuild the column
        // only at a change of orientation, row count or available controls.
        if (held.narrow == icons && adjustHeader?.Invoke(width - 20) == true) return;
        icons = held.narrow;
        tabScroll = tabScroller?.VerticalOffset ?? 0;
        addressAnchor = null;
        ResetShortcutRows();
        sidebar.Children.Clear();
        MakeSidebar();
    }

    internal void FinishColumnResize()
    {
        draggingWidth = null;
        if (!closed) app.SidebarResized();
    }

    internal void RefreshColumn()
    {
        if (!closed && Prefs.Layout == TabLayout.Sidebar) DrawChrome();
    }

    // Thumb captures the mouse during a pull. Keep the cursor scoped to that
    // capture so releasing outside the window never clears a page's own cursor.
    internal sealed class ColumnEdge : Thumb
    {
        internal Action<bool>? LightChanged { get; set; }
        internal bool Lit { get; private set; }

        internal ColumnEdge()
        {
            Cursor = Cursors.SizeWE;
            MouseEnter += (_, _) => SetLit(true);
            MouseLeave += (_, _) => SetLit(IsDragging && IsMouseCaptured);
            DragStarted += (_, _) => SetLit(true);
            DragCompleted += (_, _) => Release();
            LostMouseCapture += (_, _) => Release();
            IsVisibleChanged += (_, _) => { if (!IsVisible) SetLit(false); };
            Unloaded += (_, _) => SetLit(false);
        }

        private void Release()
        {
            Resync(Mouse.GetPosition(this));
            Mouse.UpdateCursor();
        }

        internal void Resync(Point local, bool held = false) =>
            SetLit(held || new Rect(RenderSize).Contains(local));

        private void SetLit(bool value)
        {
            value &= IsVisible && IsLoaded;
            if (value == Lit) return;
            Lit = value;
            LightChanged?.Invoke(value);
        }
    }

    private Thumb MakeColumnEdge(bool left, bool cards)
    {
        // In card mode the last eight points of the column form the gutter.
        // Without the gutter the same hit area reaches eight points over the page.
        var start = cards ? 12 : 4;
        var grip = new ColumnEdge
        {
            Width = 12, Margin = new Thickness(left ? -start : start - 12, 0, left ? start - 12 : -start, 0),
            Focusable = false
        };
        AutomationProperties.SetAutomationId(grip, "ColumnEdge");
        AutomationProperties.SetName(grip, "Resize sidebar");
        var surface = new FrameworkElementFactory(typeof(Border));
        surface.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        var pill = new FrameworkElementFactory(typeof(Border), "Grip");
        pill.SetValue(WidthProperty, 4d);
        pill.SetValue(HeightProperty, 28d);
        pill.SetValue(OpacityProperty, 0d);
        pill.SetValue(Border.CornerRadiusProperty, new CornerRadius(2));
        pill.SetValue(IsHitTestVisibleProperty, false);
        pill.SetValue(RenderTransformProperty, new TranslateTransform((left ? 1 : -1) * (cards ? 1.5 : -2.5), 0));
        pill.SetResourceReference(Border.BackgroundProperty, "Muted");
        surface.AppendChild(pill);
        grip.Template = new ControlTemplate(typeof(Thumb)) { VisualTree = surface };
        grip.LightChanged = Light;
        return grip;

        void Light(bool lit)
        {
            if (grip.Template.FindName("Grip", grip) is not Border mark) return;
            Set(HeightProperty, lit ? 40 : 28);
            Set(OpacityProperty, lit ? 1 : 0);

            void Set(DependencyProperty property, double value)
            {
                var old = (double)mark.GetValue(property);
                mark.BeginAnimation(property, null);
                mark.SetValue(property, value);
                if (old != value && AddressMotion.Animates(Prefs))
                    mark.BeginAnimation(property, new DoubleAnimation(old, value,
                        TimeSpan.FromMilliseconds(140))
                    {
                        EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
                        FillBehavior = FillBehavior.Stop
                    });
            }
        }
    }

    private FrameworkElement MakeTopStrip()
    {
        if (LittlePreview) return MakeLittleStrip();
        var controls = MakeWindowControls(false);
        // Keep the first glyph at x=26 with a full-width Windows hit target.
        var left = controls.Children.Count == 0 ? 8 : 26 - CaptionButtons.StandardWidth / 2;
        var strip = new DockPanel { Margin = new Thickness(left, 0, 12, 0), Height = Prefs.CompactTabStrip ? 36 : 52 };
        if (controls.Children.Count != 0) controls.Margin = new Thickness(0, 0, 8, 0);
        DockPanel.SetDock(controls, Dock.Left);
        strip.Children.Add(controls);
        if (WebsitePopup)
        {
            var title = DragArea();
            var site = ActivePage?.Source;
            title.Children.Add(Design.Text(site is { Scheme: "http" or "https" } ?
                Address.WithoutCredentials(site).GetLeftPart(UriPartial.Authority) : "Search", "Muted"));
            strip.Children.Add(title);
            return strip;
        }
        // The editor replaces the strip tools while naming a space. Keeping
        // them in the same row would hide Create at the minimum window width.
        if (MakeInlineSpaceCard(horizontal: true) is { } editor)
        {
            strip.Children.Add(editor);
            var editingBand = new Grid();
            AutomationProperties.SetAutomationId(editingBand, "TopTabBand");
            editingBand.Children.Add(DragArea());
            editingBand.Children.Add(strip);
            return editingBand;
        }
        var nav = MakeNav(false);
        nav.VerticalAlignment = VerticalAlignment.Center;
        foreach (var door in nav.Children.OfType<Button>())
        {
            door.MinHeight = door.Width = door.Height = 26;
            door.Margin = new Thickness(0, 0, 2, 0);
            door.Padding = new Thickness(0);
        }
        DockPanel.SetDock(nav, Prefs.NavigationOnLeft ? Dock.Left : Dock.Right);
        strip.Children.Add(nav);
        if (!browser.HidesPins) AddDownloadDoor(strip, Dock.Right);
        if (!little)
        {
            void AtEnd(FrameworkElement item)
            {
                if (item is Button button) SizeTool(button);
                DockPanel.SetDock(item, Dock.Right);
                strip.Children.Add(item);
            }
            if (ShowProfileDoor) AtEnd(ToolButton("person.crop.circle", "Profiles", ShowProfiles));
            if (!browser.HidesPins && !Prefs.HideBookmarksButton) AtEnd(BookmarkDoor());
            if (ShowExtensionDoor) AtEnd(ExtensionButton());
            if (PinnedExtensions() is { Length: > 0 } pins) AtEnd(new ExtensionPinPanel(pins));
        }
        if (little)
        {
            var label = DragArea();
            label.Children.Add(Design.Text(Active?.Label ?? "Search", "Muted"));
            strip.Children.Add(label);
            return strip;
        }
        if (Prefs.AlwaysShowAddress)
        {
            var field = MakeRestingAddress();
            field.Margin = new Thickness(0, 0, AddressLine.After, 0);
            field.Width = Prefs.AddressLineWidth;
            DockPanel.SetDock(field, Dock.Left);
            strip.Children.Add(field);
        }
        if (ShowsSpaceSwitcher)
        {
            var spaces = Prefs.SpaceButtons ? MakeAdaptiveSpaceButtons() : SpaceMenuButton();
            spaces.VerticalAlignment = VerticalAlignment.Center;
            spaces.Margin = new Thickness(Prefs.SpaceButtons ? 4 : 0, 0, Prefs.SpaceButtons ? 0 : Metrics.tabGap, 0);
            DockPanel.SetDock(spaces, Prefs.SpaceButtons ? Dock.Right : Dock.Left);
            strip.Children.Add(spaces);
        }
        AddUpdateNotice(strip, strip: true);
        AddAgentNotice(strip, strip: true);
        var tabs = MakeTabList(horizontal: true, out var end);
        strip.Children.Add(tabs);
        // The tint and drag surface run edge to edge. Only the controls are inset.
        var band = new Grid();
        AutomationProperties.SetAutomationId(band, "TopTabBand");
        AttachColumnMenu(band, strip: true);
        band.Children.Add(DragArea(columnMenu: true, inTabRow: point =>
        {
            // The empty end is part of the tab row across the full height of the strip.
            var x = TranslatePoint(point, end).X;
            return x >= 0 && x < end.ActualWidth;
        }));
        band.Children.Add(strip);
        return band;
    }

    private void MakeSidebar()
    {
        var iconHeader = icons;
        var lightsAway = fullScreen && !Prefs.LightsInFullScreen;
        sidebar.Margin = iconHeader ? new Thickness(5, 6, 5, 6) : new Thickness(10, 6, 10, 6);
        SetSidebarBrushes();

        var shortBand = iconHeader && lightsAway;
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, iconHeader ? 0 : 6), MinHeight = iconHeader ? 0 : 40 };
        header.AllowDrop = true;
        header.Background = Brushes.Transparent;
        header.Drop += (_, args) =>
        {
            if (browser.HidesPins || DraggedTab(args) is not { } tab || !browser.DropTab(tab, DropZone.Squares, 0)) return;
            args.Handled = true;
            Draw();
            app.Dirty();
        };
        var buttons = MakeWindowControls(iconHeader);
        if (iconHeader && buttons.Children.Count != 0) buttons.Margin = new Thickness(0, 2, 0, 0);
        if (!iconHeader)
        {
            DockPanel.SetDock(buttons, Dock.Left);
            header.Children.Add(buttons);
        }
        const double controlWidth = 26;
        const double controlGap = 4;
        var navigation = MakeNav(iconHeader, column: true);
        var doors = Prefs.Toolbar ? 0 : navigation.Children.Count;
        var navWidth = doors * controlWidth + Math.Max(0, doors - 1) * controlGap;
        var puzzleWidth = !Prefs.Toolbar && ShowExtensionDoor && AddressInColumn &&
            Prefs.ExtensionsAtTop && !Prefs.ButtonsAtTop ? controlWidth : 0;
        var hasLights = buttons.Children.Count > 0;
        var available = LiveColumnWidth - 20;
        var spacesAtTop = ShowsSpaceSwitcher && Prefs.ButtonsAtTop && !iconHeader;
        var spaceButtons = spacesAtTop && Prefs.SpaceButtons ? SpacesForButtons() : [];
        var spaceRoom = spacesAtTop ? 28 * Math.Max(1, SpaceButtons.Slots(true, spaceButtons.Length, Prefs.SpacePlus)) : 0;
        const double dragRoom = 6;
        const double minimumBand = CaptionButtons.MinimumWidth * 3 + dragRoom;

        (bool Below, bool FoldBelow, double KeyWidth, bool Spread, bool Doors, bool Puzzle) Arrange(double width)
        {
            // Reserve the fold action before fitting the caption and navigation.
            // At the minimum width the action moves onto the navigation row.
            var fold = Prefs.ShowSidebarButton && !iconHeader;
            var foldBelow = fold && hasLights && width - controlWidth - controlGap < minimumBand;
            var foldWidth = fold && !foldBelow ? controlWidth + controlGap : 0;
            var remaining = width - navWidth - foldWidth - puzzleWidth;
            var fits = remaining >= (lightsAway ? 70 : minimumBand);
            var wrap = foldBelow || navWidth > 0 && (lightsAway ? remaining < 0 : !fits);
            var free = width - (wrap ? 0 : navWidth) - puzzleWidth;
            var captionWidth = buttons is CaptionButtons group ? group.Fit(free - foldWidth - dragRoom) : 0;
            var room = width - captionWidth - foldWidth - (wrap ? 0 : navWidth);
            PlaceToolbarButtons(iconHeader || wrap && Prefs.ButtonsAtTop ? 0 : room - spaceRoom, puzzleWidth);
            var spread = !iconHeader && Prefs.EvenNavigation && lightsAway && !wrap && !fits &&
                doors > 1 && !fold && !buttonsUp;
            var keyWidth = foldBelow ? Math.Min(controlWidth, (width - doors * controlGap) / (doors + 1)) : controlWidth;
            return (wrap, foldBelow, keyWidth, spread, buttonsUp, puzzleAtTop);
        }

        var layout = Arrange(available);
        var (below, foldBelow, keyWidth, spreadUp, _, _) = layout;
        adjustHeader = width => Arrange(width) == layout;
        if (columnNav is { Compact: false })
            columnNav.Place(spreadUp || below && Prefs.EvenNavigation && doors > 1, AddressMotion.Animates(Prefs));
        if (Prefs.ShowSidebarButton)
        {
            var fold = Design.Button(Symbols.Draw(Prefs.SidebarOnRight ? "sidebar.right" : "sidebar.left", size: 14), "Fold or show tabs (Ctrl+S)", FoldFromButton);
            SizeControl(fold);
            if (iconHeader)
            {
                fold.HorizontalAlignment = HorizontalAlignment.Center;
                fold.Margin = new Thickness(0, 0, 0, controlGap);
                DockPanel.SetDock(fold, Dock.Top);
                sidebar.Children.Add(fold);
            }
            else if (foldBelow)
            {
                if (Prefs.Toolbar) navigation.Children.Clear();
                navigation.Children.Insert(0, fold);
            }
            else
            {
                fold.Margin = new Thickness(0, 0, controlGap, 0);
                DockPanel.SetDock(fold, Dock.Left);
                header.Children.Add(fold);
            }
        }
        FrameworkElement? secondRow = null;
        for (int i = 0; i < doors + (foldBelow ? 1 : 0); i++)
        {
            var button = (Button)navigation.Children[i];
            SizeControl(button);
            button.Width = keyWidth;
            var gap = i == 0 ? 0 : controlGap;
            button.Margin = iconHeader ? new Thickness(0, gap, 0, 0) : new Thickness(gap, 0, 0, 0);
        }
        if (!iconHeader && (!Prefs.Toolbar || foldBelow))
        {
            if (below)
            {
                Panel row = Prefs.EvenNavigation && doors > 1 ? SpreadNavigation() : navigation;
                secondRow = new Border { Height = 32, Child = row };
                row.VerticalAlignment = VerticalAlignment.Top;
            }
            else if (!spreadUp)
            {
                navigation.VerticalAlignment = VerticalAlignment.Center;
                DockPanel.SetDock(navigation, Dock.Left);
                header.Children.Add(navigation);
            }
        }
        if (buttonsUp && !browser.HidesPins)
        {
            AddDownloadDoor(header, Dock.Right);
            if (!Prefs.HideBookmarksButton)
            {
                var bookmarks = BookmarkDoor();
                SizeTool(bookmarks);
                DockPanel.SetDock(bookmarks, Dock.Right);
                header.Children.Add(bookmarks);
            }
            if (spacesAtTop)
            {
                FrameworkElement spaces = spaceButtons.Length > 0 ? MakeSpaceButtons(spaceButtons) : SpaceMenuButton();
                spaces.VerticalAlignment = VerticalAlignment.Center;
                DockPanel.SetDock(spaces, Dock.Right);
                header.Children.Add(spaces);
            }
        }
        if (puzzleAtTop && !ExtensionsInToolbar)
        {
            var puzzle = ExtensionButton();
            SizeTool(puzzle);
            DockPanel.SetDock(puzzle, Dock.Right);
            header.Children.Add(puzzle);
        }
        var grab = DragArea(columnMenu: true);
        if (iconHeader)
        {
            // The lights share the draggable band. Its first six points are the sidebar's inset.
            grab.MinHeight = grab.Height = (shortBand ? 8 : CaptionButtons.VerticalBand) - sidebar.Margin.Top;
            buttons.VerticalAlignment = VerticalAlignment.Top;
            grab.Children.Add(buttons);
        }
        grab.MinWidth = spreadUp ? 0 : 6;
        if (spreadUp)
        {
            var spread = SpreadNavigation();
            spread.VerticalAlignment = VerticalAlignment.Center;
            grab.Children.Add(spread);
        }
        header.Children.Add(grab);
        DockPanel.SetDock(header, Dock.Top);
        sidebar.Children.Insert(0, header);
        if (secondRow != null)
        {
            DockPanel.SetDock(secondRow, Dock.Top);
            sidebar.Children.Add(secondRow);
        }
        if (iconHeader && !Prefs.Toolbar && (!DraggedStrip || Prefs.StripNavigation))
        {
            navigation.HorizontalAlignment = HorizontalAlignment.Center;
            navigation.Margin = new Thickness(0, 0, 0, 8);
            DockPanel.SetDock(navigation, Dock.Top);
            sidebar.Children.Add(navigation);
        }
        if (Prefs.AlwaysShowAddress && !Prefs.AddressAbovePage && !iconHeader)
        {
            var field = WithExtensionPins(MakeRestingAddress(inColumn: true, height: Prefs.RoomyTabs ? 36 : 28));
            field.Margin = new Thickness(1, 0, 1, 6);
            DockPanel.SetDock(field, Dock.Top);
            sidebar.Children.Add(field);
        }

        var footRoom = available;
        var foot = new Border { Child = MakeFoot(footRoom) };
        if (!iconHeader)
        {
            foot.SizeChanged += (_, args) =>
            {
                if (!args.WidthChanged || Math.Abs(args.NewSize.Width - footRoom) < .5) return;
                footRoom = args.NewSize.Width;
                foot.Child = MakeFoot(footRoom);
            };
        }
        DockPanel.SetDock(foot, Dock.Bottom);
        sidebar.Children.Add(foot);
        AddUpdateNotice(sidebar, strip: false);
        AddAgentNotice(sidebar, strip: false);
        AddPlayerRows();
        sidebar.Children.Add(MakeInlineSpaceCard(horizontal: false) ?? MakeTabList(horizontal: false, out _));

        Grid SpreadNavigation()
        {
            var spread = new Grid();
            var items = navigation.Children.OfType<Button>().ToArray();
            navigation.Children.Clear();
            foreach (var item in items)
            {
                if (spread.ColumnDefinitions.Count > 0)
                    spread.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(controlGap) });
                Grid.SetColumn(item, spread.ColumnDefinitions.Count);
                spread.ColumnDefinitions.Add(new ColumnDefinition());
                item.Margin = new Thickness(0);
                item.HorizontalAlignment = HorizontalAlignment.Center;
                spread.Children.Add(item);
            }
            return spread;
        }

        static void SizeControl(Button button)
        {
            button.Width = controlWidth;
            button.MinHeight = button.Height = controlWidth;
            button.Padding = new Thickness(0);
        }
    }

    private bool ArcColumn => Prefs.ArcSidebar && !top && !icons && !OpeningIcons;

    private void SetSidebarBrushes(FrameworkElement? scope = null)
    {
        var dark = Design.IsDark(Prefs.Look);
        var bold = BoldWash;
        var frame = PageIsCard && !hiddenRevealed;
        var arc = ArcColumn;
        // Design.swift's Greys retain the underlying space colour, including
        // beneath an icon column. The frame and the page have different bases.
        var wash = Shade(.063, .073, .0628, .0865, .10, .28);
        var hover = Shade(.035, .045, .0419, .0595, .06, .16);
        var tile = Shade(.063 * .55, .073 * .55, .0314, .0432, .07, .20);
        var live = Shade(.10, .112, .0995, .1243, .16, .42);
        var muted = Shade(.45, .5281, .4241, .5459, .66, .82);
        var faint = Shade(.17, .236, .1309, .2649, .42, .62);
        var ink = dark ? Design.DarkInk : (byte)0x17;
        Set("Tile", tile);
        Set("Wash", wash);
        Set("Hover", hover);
        Set("Muted", muted);
        Set("Faint", faint);
        Set("Hairline", Shade(.09, .10, .09, .10, .14, .24));
        Set("RowLive", arc ? Tint(dark ? .16 : .92, 255) : bold ? (Brush)FindResource("Ground") : wash, "Wash");
        Set("RowHover", arc ? Tint(dark ? .07 : .045) : hover, "Hover");
        Set("RowText", arc ? Tint(.76, ink) : muted, "Muted");
        Set("QuietText", arc ? Tint(.68, ink) : faint, "Faint");
        Set("RowHoverText", Tint(arc ? .92 : .70, ink), "Ink");
        Set("SpaceRestText", Tint(.55, ink), "Muted");
        Set("SpaceHoverText", Tint(.88, ink), "Ink");
        Set("PinRest", arc ? Tint(dark ? .08 : .45, 255) : tile, "Tile");
        Set("PinLive", arc ? Tint(dark ? .18 : .92, 255) : live, "Wash");
        Set("PinHover", arc ? Tint(dark ? .14 : .72, 255) : wash, "Hover");
        Set("PinHoverText", Tint(.70, ink), "Ink");

        Brush Shade(double light, double dim, double lightFrame, double darkFrame, double lightBold, double darkBold) =>
            Tint(bold ? dark ? darkBold : lightBold : frame ? dark ? darkFrame : lightFrame : dark ? dim : light);

        SolidColorBrush Tint(double opacity, byte? grey = null)
        {
            var channel = grey ?? (dark ? (byte)255 : (byte)0);
            var brush = new SolidColorBrush(Color.FromArgb((byte)Math.Round(255 * opacity), channel, channel, channel));
            brush.Freeze();
            return brush;
        }

        void Set(string key, Brush value, string? fallback = null) =>
            (scope ?? sidebar).Resources[key] = SystemParameters.HighContrast ? FindResource(fallback ?? key) : value;
    }

    private Grid DragArea(bool newTab = false, bool columnMenu = false, Func<Point, bool>? inTabRow = null)
    {
        var area = new Grid { Background = Brushes.Transparent, MinHeight = 24 };
        Point pressed = default;
        var clicked = false;
        var doubleClick = false;
        var onTabRow = false;
        area.MouseLeftButtonDown += (_, args) =>
        {
            // Some variants put controls in the title area itself.
            for (var hit = args.OriginalSource as Visual; hit != null && hit != area;
                hit = VisualTreeHelper.GetParent(hit) as Visual)
            {
                if (hit is ButtonBase) return;
            }
            StopTracking();
            pressed = args.GetPosition(this);
            onTabRow = newTab || inTabRow?.Invoke(pressed) == true;
            doubleClick = clicked && args.ClickCount == 2;
            clicked = false;
            PreviewMouseMove += Move;
            PreviewMouseUp += Release;
            MouseLeave += Leave;
            if (IsActive) area.CaptureMouse();
            args.Handled = true;
        };
        area.Unloaded += (_, _) => StopTracking();
        area.LostMouseCapture += (_, _) => StopTracking();
        if (!columnMenu) area.MouseRightButtonUp += (_, _) => ShowMainMenu(area);
        return area;

        bool Moved(Point point) => Math.Abs(point.X - pressed.X) >= SystemParameters.MinimumHorizontalDragDistance ||
            Math.Abs(point.Y - pressed.Y) >= SystemParameters.MinimumVerticalDragDistance;

        void Move(object sender, MouseEventArgs args)
        {
            if (!Moved(args.GetPosition(this))) return;
            StopTracking();
            if (fullScreen || onTabRow && !top && Prefs.ColumnStill) return;
            args.Handled = true;
            // Start the Windows caption move after the drag threshold, including snap and restore.
            const int nonClientLeftDown = 0x00A1, caption = 2;
            var screen = PointToScreen(pressed);
            var coordinates = unchecked((int)((ushort)(int)screen.X | (uint)(ushort)(int)screen.Y << 16));
            _ = SendMessage(new WindowInteropHelper(this).Handle, nonClientLeftDown, caption, coordinates);
        }

        void Release(object sender, MouseButtonEventArgs args)
        {
            if (args.ChangedButton != MouseButton.Left) return;
            StopTracking();
            var released = args.GetPosition(this);
            if (Moved(released) || InputHitTest(released) is not Visual hit || hit != area && !area.IsAncestorOf(hit)) return;
            args.Handled = true;
            clicked = !doubleClick;
            if (!doubleClick) return;
            if (onTabRow && !Prefs.DoubleClickTitleBar) LaunchNewTab(); else ToggleMaximize();
        }

        void Leave(object sender, MouseEventArgs args) => StopTracking();

        void StopTracking()
        {
            PreviewMouseMove -= Move;
            PreviewMouseUp -= Release;
            MouseLeave -= Leave;
            if (area.IsMouseCaptured) area.ReleaseMouseCapture();
        }
    }

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMessage(nint handle, int message, nint value, nint coordinates);

    // Preserve button identity and the location of each glyph across the
    // stack/grid change. Moving a row never reattaches the web controller.
    private sealed class ColumnNavigation(Button back, Button forward, Button reload, bool compact)
    {
        internal bool Compact => compact;
        internal readonly Button Back = back, Forward = forward, Reload = reload;
        private bool? spaced;
        private readonly Dictionary<Button, double> previous = [];

        internal void Detach()
        {
            previous.Clear();
            foreach (var button in new[] { Back, Forward, Reload })
            {
                if (button.Parent is not Panel parent) continue;
                if (button.ActualWidth > 0) previous[button] = button.TranslatePoint(new Point(), parent).X;
                parent.Children.Remove(button);
                button.ClearValue(Grid.ColumnProperty);
                button.ClearValue(HorizontalAlignmentProperty);
            }
        }

        internal void Place(bool spread, bool animated)
        {
            var move = animated && spaced.HasValue && spaced != spread;
            spaced = spread;
            foreach (var (button, from) in previous)
            {
                if (!animated) button.RenderTransform = Transform.Identity;
                if (!move || button.Parent == null) continue;
                button.RenderTransform = Transform.Identity;
                button.LayoutUpdated += Placed;
                void Placed(object? sender, EventArgs args)
                {
                    if (button.Parent is not Panel panel || !button.IsVisible)
                    {
                        button.LayoutUpdated -= Placed;
                        return;
                    }
                    if (!button.IsArrangeValid || !panel.IsArrangeValid) return;
                    button.LayoutUpdated -= Placed;
                    var offset = from - button.TranslatePoint(new Point(), panel).X;
                    if (Math.Abs(offset) < .5) return;
                    var translate = new TranslateTransform();
                    button.RenderTransform = translate;
                    translate.BeginAnimation(TranslateTransform.XProperty,
                        new DoubleAnimation(offset, 0, TimeSpan.FromSeconds(.42))
                        {
                            EasingFunction = new Design.SpringEase(.34, .82, .42),
                            FillBehavior = FillBehavior.Stop
                        });
                }
            }
        }
    }

    private ColumnNavigation? columnNav;

    private StackPanel MakeNav(bool compact, bool column = false)
    {
        // Picking tabs redraws the sidebar without rebuilding the split toolbars.
        RefreshPaneNavigation();
        var nav = new StackPanel { Orientation = compact ? Orientation.Vertical : Orientation.Horizontal };
        var state = NavigationFor();
        if (column && (Prefs.Toolbar || columnNav?.Compact != compact)) columnNav = null;
        var reuse = column ? columnNav : null;
        reuse?.Detach();
        var back = reuse?.Back ?? Design.Button(Symbols.Draw("chevron.left", size: 14), "Back (Ctrl+[)", () => HistoryClick(true));
        var forward = reuse?.Forward ?? Design.Button(Symbols.Draw("chevron.right", size: 14), "Forward (Ctrl+])", () => HistoryClick(false));
        var label = state.Loading ? "Stop loading" : "Reload (Ctrl+R)";
        var reload = reuse?.Reload ?? Design.Button(Symbols.Draw(state.Loading ? "xmark" : "arrow.clockwise", size: 14),
            label, () => PressReload());
        if (reuse == null)
        {
            HookHistoryButton(back, back: true);
            HookHistoryButton(forward, back: false);
            if (column && !Prefs.Toolbar) columnNav = new(back, forward, reload, compact);
        }
        RefreshNavigationButtons(back, forward, reload, state);
        if (Prefs.ShowBack) nav.Children.Add(back);
        if (Prefs.ShowForward) nav.Children.Add(forward);
        if (Prefs.ShowReload) nav.Children.Add(reload);
        return nav;
    }

    private void RefreshNavigationButtons(Button back, Button forward, Button reload, NavigationState state)
    {
        var label = state.Loading ? "Stop loading" : "Reload (Ctrl+R)";
        if (!Equals(reload.ToolTip, label))
        {
            reload.Content = Symbols.Draw(state.Loading ? "xmark" : "arrow.clockwise", size: 14);
            reload.ToolTip = label;
            AutomationProperties.SetName(reload, label);
        }
        SetNavigationEnabled(back, state.Back);
        SetNavigationEnabled(forward, state.Forward);
        SetNavigationEnabled(reload, state.ReloadEnabled);
        ContextMenuService.SetShowOnDisabled(reload, true);
        reload.ContextMenu = MakeReloadMenu(state);
    }

    private FrameworkElement MakeKeepLine()
    {
        var separator = new Grid { Height = 24, Background = Brushes.Transparent, Margin = new Thickness(0, 0, 0, Metrics.tabGap) };
        AutomationProperties.SetAutomationId(separator, "PinnedRowsDivider");
        var line = Design.Line();
        line.Margin = new Thickness(10, 0, 10, 0);
        line.SnapsToDevicePixels = true;
        line.Background = (Brush)FindResource(ArcColumn ? "Ink" : "Hairline");
        if (ArcColumn) line.Opacity = .08;
        line.VerticalAlignment = VerticalAlignment.Center;
        line.IsHitTestVisible = false;
        separator.Children.Add(line);
        if (browser.Closing(TabCloseAction.Clear).Length > 0)
        {
            var label = new StackPanel { Orientation = Orientation.Horizontal };
            var compact = icons;
            if (compact || !ArcColumn)
            {
                var arrow = Symbols.Draw("arrow.right", "Muted", compact ? 13 : 10);
                arrow.RenderTransformOrigin = new Point(.5, .5);
                arrow.RenderTransform = new RotateTransform(90);
                if (!compact) arrow.Margin = new Thickness(0, 0, 3, 0);
                label.Children.Add(arrow);
            }
            if (!compact)
            {
                var title = Design.Text("Clear", "Muted", 12);
                title.FontWeight = FontWeights.Medium;
                label.Children.Add(title);
            }
            var clear = Design.Button(label, "Clear loose tabs", ClearLooseTabs, ArcColumn ? "Tile" : null);
            clear.Tag = new CornerRadius(5);
            clear.MinHeight = 0;
            clear.Padding = new Thickness(6, 2, 6, 2);
            if (compact)
            {
                clear.Width = 26;
                clear.Height = 24;
                clear.HorizontalAlignment = HorizontalAlignment.Center;
            }
            else
            {
                clear.HorizontalAlignment = HorizontalAlignment.Right;
                clear.Margin = new Thickness(0, 0, 10, 0);
            }
            clear.Opacity = 0;
            clear.IsHitTestVisible = false;
            void ReserveLabel(bool reserve)
            {
                if (compact) line.Visibility = reserve ? Visibility.Hidden : Visibility.Visible;
                else line.Margin = new Thickness(10, 0, reserve ? clear.ActualWidth + 16 : 10, 0);
            }
            void Reveal() => AddressMotion.RevealAction(clear,
                separator.IsMouseOver || clear.IsKeyboardFocused, Prefs, ReserveLabel);
            separator.MouseEnter += (_, _) => Reveal();
            separator.MouseLeave += (_, _) => Reveal();
            clear.IsKeyboardFocusedChanged += (_, _) => Reveal();
            clear.SizeChanged += (_, _) => Reveal();
            separator.Children.Add(clear);
        }
        return separator;
    }

    private static void ApplyHoverInk(Button button, string key, string hover = "RowHoverText")
    {
        // Only the quiet text changes. A close button inside the row keeps its own ink.
        button.MouseEnter += (_, _) => button.Resources[key] = button.FindResource(hover);
        button.MouseLeave += (_, _) => button.Resources.Remove(key);
    }

    // One background per group. Keep the buttons as direct children so
    // strip fitting and insertion guides share the displayed coordinates.
    internal sealed class TabRunPanel(bool horizontal, bool compact, bool dark) : StackPanel
    {
        internal readonly record struct Band(TabGroup Group, FrameworkElement Heading, FrameworkElement Last,
            Brush? Fill, bool Bracket);
        internal readonly List<Band> Bands = [];
        // Kept separate from tab groups, whose bands are drop targets.
        internal readonly List<Band> PinBands = [];

        internal void TintPinLine(TabGroup? tint)
        {
            if (tint?.FolderColour is not int index || SystemParameters.HighContrast) return;
            var last = (FrameworkElement)Children[Children.Count - 1];
            if (PinBands.Count != 0 && PinBands[^1].Group == tint &&
                Children[Children.Count - 2] == PinBands[^1].Last)
                PinBands[^1] = PinBands[^1] with { Last = last };
            else if (ParseColor(SpacePalette.Colour(index)) is { } color)
                PinBands.Add(new(tint, last, last, new SolidColorBrush(color) { Opacity = dark ? .11 : .07 }, false));
        }

        internal void EndGroup(TabGroup group, FrameworkElement heading)
        {
            if (group.PinFolder) return;
            var last = (FrameworkElement)Children[Children.Count - 1];
            Brush? fill = null;
            if (group.FolderColour is > 0 && ParseColor(SpacePalette.Colour(group.FolderColour.Value)) is { } color)
                fill = new SolidColorBrush(color) { Opacity = dark ? .11 : .07 };
            Bands.Add(new(group, heading, last, fill, compact && last != heading));
        }

        internal Rect BandBounds(Band band)
        {
            var start = VisualTreeHelper.GetOffset(band.Heading);
            var end = VisualTreeHelper.GetOffset(band.Last);
            return horizontal
                ? new Rect(start.X, (ActualHeight - 28) / 2, Math.Max(0, end.X + band.Last.ActualWidth - start.X), 28)
                : new Rect(0, start.Y, ActualWidth, Math.Max(0, end.Y + band.Last.ActualHeight - start.Y));
        }

        protected override Size ArrangeOverride(Size size)
        {
            var arranged = base.ArrangeOverride(size);
            // The strip can redistribute width without changing its total size.
            if (Bands.Count > 0 || PinBands.Count > 0) InvalidateVisual();
            return arranged;
        }

        protected override void OnRender(DrawingContext dc)
        {
            base.OnRender(dc);
            foreach (var band in PinBands.Concat(Bands))
            {
                var rect = BandBounds(band);
                var radius = compact ? 6 : 9;
                var fill = band.Fill ?? (horizontal && band.Heading != band.Last ? TryFindResource("Tile") as Brush : null);
                if (fill != null) dc.DrawRoundedRectangle(fill, null, rect, radius, radius);
                if (band.Bracket && TryFindResource("Ink") is Brush ink)
                {
                    dc.PushOpacity(.18);
                    dc.DrawRoundedRectangle(ink, null, new Rect(0, rect.Top, 2, rect.Height), 1, 1);
                    dc.Pop();
                }
            }
        }
    }

    private FrameworkElement MakeTabList(bool horizontal, out Grid grab)
    {
        var list = new TabRunPanel(horizontal, !horizontal && icons, Design.IsDark(Prefs.Look))
        {
            Orientation = horizontal ? Orientation.Horizontal : Orientation.Vertical,
            Background = Brushes.Transparent
        };
        var tabs = LocalTabs().Where(item => !item.Pinned || browser.PinUnit(item)[0] == item).ToArray();
        var pinned = tabs.Where(tab => tab.Pinned && (!Prefs.ShowsPinRows || !tab.PinnedAsRow)).ToArray();
        var showFolders = Prefs.ShowsPinRows && Prefs.PinFolders && browser.Space.Groups.Any(group => group.PinFolder);
        var listed = Prefs.ShowsListedPinTiles && !showFolders
            ? tabs.Where(tab => tab.Pinned && tab.PinnedAsRow).ToArray() : [];
        FrameworkElement? bookmarksDivider = null;
        if (horizontal)
        {
            if (!PrivateWindow && !browser.HidesPins) foreach (var pin in SharedPinEntries) list.Children.Add(SharedPinButton(pin));
            foreach (var tab in pinned) list.Children.Add(MakeTabRow(tab, compact: true, pinned: true));
            if (list.Children.Count > 0 && tabs.Any(tab => !tab.Pinned)) list.Children.Add(StripPinLine());
        }
        else if (!PrivateWindow)
        {
            if (!browser.HidesPins)
            {
                var pins = SharedPinEntries.Where(pin => !ShowsSharedPinAsRow(pin)).Select(SharedPinButton)
                    .Concat(pinned.Select(tab => MakeTabRow(tab, true, true))).ToList();
                if (pins.Count > 0) AddSquares(pins, false);
            }
            if (Prefs.ShowsSpaceHeading && !icons && !OpeningIcons) list.Children.Add(SpaceHeading());
            if (!browser.HidesPins && Prefs.SideBookmarks) bookmarksDivider = AddSideBookmarks(list);
            if (listed.Length > 0) AddSquares(listed.Select(tab => MakeTabRow(tab, true, true, listedTile: true)).ToList(), true);
        }

        void AddSquares(List<Button> buttons, bool bare)
        {
            if (!icons && !OpeningIcons) list.Children.Add(PinGrid(buttons, bare));
            else foreach (var button in buttons) list.Children.Add(button);
        }

        var renderedGroups = new HashSet<Guid>();
        var windowedRuns = new List<TabRowsWindow>();
        var addAtTop = !horizontal && (Prefs.NewTabPosition == NewTabPlacement.Top || Prefs.NewTabRowOnTop);
        var newTabSlot = -1;
        var groups = browser.Space.Groups.Where(group => group.PinFolder || Prefs.UsesTabGroups)
            .DistinctBy(group => group.Id).ToDictionary(group => group.Id);
        Guid? Membership(Tab tab) => tab.GroupId is Guid id && groups.TryGetValue(id, out var group) &&
            group.PinFolder == tab.Pinned ? id : null;
        var rows = tabs.Except(pinned).Except(listed).OrderByDescending(tab => tab.Pinned)
            .ThenByDescending(tab => addAtTop && !tab.Pinned && Membership(tab) != null).ToArray();
        var childrenByGroup = groups.Values.ToLookup(group => group.ParentId);
        var tabsByGroup = rows.ToLookup(Membership);
        if (!horizontal && !PrivateWindow && !browser.HidesPins && Prefs.ShowsPinRows)
        {
            foreach (var pin in SharedPinEntries.Where(ShowsSharedPinAsRow))
                if (SharedPage(pin) is { } tab && !AddSplitRow(list, tab))
                {
                    var row = MakeTabRow(tab, false, false);
                    shortcutRows[pin.Key] = row;
                    list.Children.Add(row);
                }
            if (showFolders) AddPinLines();
            else foreach (var pin in rows.Where(tab => tab.Pinned)) AddRow(pin);

            var tabGroups = childrenByGroup[null].Where(item => !item.PinFolder).ToArray();
            foreach (var group in tabGroups) AddGroup(group, 0);
            var loose = rows.Where(tab => !tab.Pinned).ToArray();
            var hasListedPins = tabs.Any(tab => tab.Pinned && tab.PinnedAsRow);
            var hasKeptItems = tabs.Any(tab => tab.Pinned) || Library.SharedPins.Count > 0 || tabGroups.Length > 0;
            if (hasKeptItems && (hasListedPins || loose.Any(tab => Membership(tab) == null && tab.Url != Address.Blank)))
            {
                if (bookmarksDivider != null && list.Children[list.Children.Count - 1] == bookmarksDivider)
                    list.Children.Remove(bookmarksDivider);
                list.Children.Add(MakeKeepLine());
            }
            AddLooseRows(loose);
        }
        else
        {
            if (!horizontal && !icons && !OpeningIcons && !PrivateWindow && !browser.HidesPins &&
                (pinned.Length != 0 || Library.SharedPins.Count != 0) && rows.Any(tab => !tab.Pinned))
                list.Children.Add(Design.Line());
            foreach (var tab in rows.Where(row => row.Pinned)) AddRow(tab);
            foreach (var section in childrenByGroup[null].Where(item => !item.PinFolder && tabsByGroup[item.Id].Any()))
                AddGroup(section, 0);
            AddLooseRows(rows.Where(row => !row.Pinned).ToArray());
        }
        if (horizontal)
        {
            foreach (var band in list.Bands)
            {
                var at = list.Children.IndexOf(band.Last) + 1;
                if (at < list.Children.Count && !band.Group.Collapsed)
                    list.Children.Insert(at, new Border { Width = 8, IsHitTestVisible = false });
            }
        }

        void AddLooseRows(Tab[] loose)
        {
            var reusable = !horizontal && !OpeningIcons && loose.Length > 0 &&
                loose.All(tab => !tab.IsPin && tab.SharedPinUrl == null && tab.GroupId == null) &&
                browser.Space.Splits.Count == 0 && !browser.HidesPins;
            if (horizontal || OpeningIcons || !reusable && loose.Length <= 10 || loose.Any(tab => Membership(tab) != null))
            {
                foreach (var tab in loose) AddRow(tab);
                return;
            }
            if (addAtTop && newTabSlot < 0) newTabSlot = list.Children.Count;
            var panel = new TabRowsWindow(this, loose, null, 0,
                tab => MakeTabRow(tab, compact: icons, pinned: false));
            if (reusable) looseTabRun = panel;
            windowedRuns.Add(panel);
            list.Children.Add(panel);
        }

        void AddRow(Tab tab)
        {
            if ((!tab.Pinned || Prefs.PinFolders) && Membership(tab) is Guid id && groups.TryGetValue(id, out var group))
            {
                var parents = new HashSet<Guid> { group.Id };
                while (group.ParentId is Guid parentId && parents.Add(parentId) && groups.TryGetValue(parentId, out var parent))
                    group = parent;
                AddGroup(group, 0);
                return;
            }
            if (addAtTop && !tab.Pinned && newTabSlot < 0) newTabSlot = list.Children.Count;
            if (!AddSplitRow(list, tab)) list.Children.Add(MakeTabRow(tab, compact: icons, pinned: false));
        }
        var addLine = new StackPanel { Orientation = Orientation.Horizontal };
        var quiet = horizontal ? "Faint" : "QuietText";
        var plus = Symbols.Draw("plus", quiet, ArcColumn ? 11.5 : 10);
        addLine.Children.Add(new Border { Width = 15, Child = plus });
        if (!icons && !horizontal)
        {
            var title = Design.Text("New tab", quiet, Prefs.RoomyTabs ? 14 : 12.5);
            title.FontFamily = Design.SmallText;
            title.Margin = new Thickness(ArcColumn ? 10 : 8, 0, 0, 0);
            addLine.Children.Add(title);
        }
        var add = Design.Button(addLine, "New tab (Ctrl+T)", LaunchNewTab);
        add.HorizontalContentAlignment = icons || horizontal ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        if (icons) add.Width = 33;
        if (!horizontal)
        {
            add.Height = icons || OpeningIcons ? Metrics.iconTile : SidebarRowHeight;
            add.Tag = new CornerRadius(ArcColumn ? 10 : 9);
            add.Template = Design.SidebarRow.Value;
            add.Padding = new Thickness(icons ? 0 : 10, 0, 0, 0);
            ApplyHoverInk(add, quiet);
        }
        else SizeStripPin(add);
        AllowEndDrop(add);
        if (!browser.HidesPins)
            add.ContextMenu = Design.Menu([("New Folder", () => CreatePinFolder()), ("New Live Folder…", () => AskForFeed())]);
        if (!Prefs.HideNewTabButton)
        {
            if (newTabSlot < 0) list.Children.Add(add);
            else list.Children.Insert(newTabSlot, add);
        }
        grab = DragArea(newTab: true, columnMenu: true);
        AllowEndDrop(grab);
        if (horizontal) grab.MinWidth = Metrics.tabRowHold; else grab.MinHeight = 36;
        var run = new DockPanel();
        DockPanel.SetDock(list, horizontal ? Dock.Left : Dock.Top);
        run.Children.Add(list);
        run.Children.Add(grab);

        var scroller = new ScrollViewer
        {
            Content = run, HorizontalScrollBarVisibility = horizontal ? ScrollBarVisibility.Hidden : ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = horizontal ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto,
            PanningMode = horizontal ? PanningMode.HorizontalOnly : PanningMode.VerticalOnly
        };
        ChromeScrollbars.Use(scroller);
        scroller.Loaded += (_, _) =>
        {
            if (horizontal) scroller.ScrollToHorizontalOffset(tabScroll);
            else scroller.ScrollToVerticalOffset(tabScroll);
            foreach (var windowed in windowedRuns) windowed.Refresh(scroller);
        };
        if (windowedRuns.Count > 0) scroller.ScrollChanged += (_, args) =>
        {
            if (args.OriginalSource != scroller || scroller != tabScroller || !scroller.IsLoaded) return;
            foreach (var windowed in windowedRuns) windowed.Refresh(scroller);
        };
        if (horizontal)
        {
            SetSidebarBrushes(scroller);
            FitTabBar(scroller, list, addressAnchor);
        }
        AttachTabListDrop(scroller, horizontal, list);
        AttachTabGestures(scroller, horizontal);
        System.Windows.Automation.AutomationProperties.SetName(scroller, "Tab list");
        tabScroller = scroller;
        return scroller;

        void AllowEndDrop(FrameworkElement target, TabGroup? group = null)
        {
            target.AllowDrop = true;
            target.Drop += (_, args) =>
            {
                if (group is null && DraggedFolder(args) is { } folder)
                {
                    if (browser.PlacePinFolder(folder, null)) FolderChanged();
                    args.Handled = true;
                    return;
                }
                if (DraggedTab(args) is not { } moved) return;
                var zone = group?.PinFolder == true ? DropZone.Listed : DropZone.Loose;
                if (!browser.DropTab(moved, zone, int.MaxValue, group?.Id)) return;
                args.Handled = true;
                Draw();
                app.Dirty();
            };
        }

        void AddPinLines()
        {
            bool Keep(Tab pin, TabGroup folder) => browser.ShowInFoldedFolder(pin, folder, item =>
                web.GetValueOrDefault(item.Id)?.Core is { IsSuspended: false } ||
                !item.Waiting && Address.IsInternal(item.Url));
            var local = LocalTabs().Where(item => item.Pinned && item.PinnedAsRow);
            foreach (var line in PinTree.Lines(browser.Space, local, Keep))
            {
                if (line.Folder is { } folder)
                {
                    var heading = MakeSectionHeading(folder, line.Depth, horizontal, icons, tabsByGroup[folder.Id].FirstOrDefault());
                    shortcutRows[folder.Id] = heading;
                    AllowEndDrop(heading, folder);
                    list.Children.Add(heading);
                }
                else if (line.Post is { } post)
                {
                    if (Feed.Address(post.Link) is not { } link) continue;
                    list.Children.Add(MakeFeedFolderRow(post, link, line.Depth, horizontal, icons));
                }
                else if (line.Pin is { } pin)
                {
                    if (browser.PinUnit(pin)[0] != pin) continue;
                    var parent = pin.GroupId is Guid id ? groups.GetValueOrDefault(id) : null;
                    if (!AddSplitRow(list, pin, parent, Math.Max(0, line.Depth - 1)))
                    {
                        var row = MakeTabRow(pin, compact: icons, pinned: false, inGroup: line.Depth > 0);
                        if (!icons && line.Depth > 0)
                            row.Margin = new Thickness(line.Depth * PinFolderIndent, 0, 0, Metrics.tabGap);
                        list.Children.Add(ArcColumn && line.Depth > 0 ? ArcFolderRow(row, line.Depth) : row);
                    }
                }
                list.TintPinLine(line.Tint);
            }
        }

        void AddGroup(TabGroup group, int depth)
        {
            if (depth >= 64 || !renderedGroups.Add(group.Id)) return;
            var groupRow = MakeSectionHeading(group, depth, horizontal, icons, tabsByGroup[group.Id].FirstOrDefault());
            shortcutRows[group.Id] = groupRow;
            AllowEndDrop(groupRow, group);
            list.Children.Add(groupRow);
            if (group.Collapsed)
            {
                list.EndGroup(group, groupRow);
                return;
            }
            foreach (var child in childrenByGroup[group.Id]) AddGroup(child, depth + 1);
            var members = tabsByGroup[group.Id].ToArray();
            if (!horizontal && !group.PinFolder && !OpeningIcons && members.Length > 10)
            {
                var panel = new TabRowsWindow(this, members, group, depth, SingleRow);
                windowedRuns.Add(panel);
                list.Children.Add(panel);
            }
            else foreach (var member in members)
            {
                if (!AddSplitRow(list, member, group, depth)) list.Children.Add(SingleRow(member));
            }

            FrameworkElement SingleRow(Tab member)
            {
                var row = MakeTabRow(member, compact: icons, pinned: false, inGroup: true);
                if (!horizontal && !icons)
                    row.Margin = new Thickness(group.PinFolder ? (depth + 1) * PinFolderIndent : 14, 0,
                        !group.PinFolder && group.FolderColour is > 0 ? 4 : 0, Metrics.tabGap);
                return ArcColumn && group.PinFolder ? ArcFolderRow(row, depth + 1) : row;
            }
            if (!horizontal && !icons && !group.PinFolder && Prefs.ShowGroupColourBelowTabs &&
                group.FolderColour is > 0 && tabsByGroup[group.Id].Any() &&
                ParseColor(SpacePalette.Colour(group.FolderColour.Value)) is { } colour)
            {
                var inset = new Border
                {
                    Height = 4, Margin = new Thickness(0, -Metrics.tabGap, 0, Metrics.tabGap), IsHitTestVisible = false
                };
                System.Windows.Automation.AutomationProperties.SetAutomationId(inset, "GroupInset-" + group.Id);
                list.Children.Add(inset);
            }
            list.EndGroup(group, groupRow);
        }
    }

    private bool ShowsSharedPinAsRow(SpacesExport.Pin pin) =>
        pin.Id != null && pin.Listed && Prefs.ShowsPinRows && !top && !icons && !OpeningIcons;

    internal static ContextMenu? PrepareTabMenu(Button row)
    {
        // The tab, URL or allowed site commands can change without rebuilding the row.
        if (row.ContextMenu is { IsOpen: false, Tag: Func<ContextMenu> create })
        {
            var menu = create();
            menu.Tag = create;
            row.ContextMenu = menu;
        }
        return row.ContextMenu;
    }

    private Button MakeTabRow(Tab tab, bool compact, bool pinned, bool inGroup = false, bool listedTile = false, bool splitMember = false)
    {
        var live = tab == Active || !splitMember && tab.Pinned && Active is { } current && browser.PinUnit(tab).Contains(current);
        var picked = browser.Selection.Contains(tab.Id);
        var selected = live || picked;
        var row = new DockPanel { LastChildFill = true };
        var openedIcon = OpeningIcons && !splitMember;
        // A text-only New Tab row has no icon slot. Avoid building a letter,
        // unread badge, and media controls that would never enter the tree.
        var plainNewTab = !compact && !openedIcon && !pinned && !top && !tab.Private && tab.Url == Address.Blank;
        var icon = plainNewTab ? new Border() : MakeTabBadge(tab, pinned, listedTile);
        if (!pinned && tab.IsPin && (icons || OpeningIcons)) IconRaster.AddPlate(icon, Design.IsDark(Prefs.Look));
        var badge = plainNewTab ? icon : WithUnreadBadge(tab, icon);
        var sidebarRow = !compact && !openedIcon && !top && !splitMember;
        var liquidRow = sidebarRow && tab == Active && UseLiquidTab(pinned && !listedTile);
        var titleActive = sidebarRow ? live : selected;
        var iconPill = openedIcon && Prefs.OpenedIconPills;
        var mark = plainNewTab ? icon : WithActivity(tab, badge, pinned || compact || openedIcon, iconPill);
        var pageLoading = web.GetValueOrDefault(tab.Id)?.Loading == true;
        if (compact && icons && !pinned && pageLoading) mark = SidebarLoadingRing();
        if ((compact || openedIcon) && tab.Popups.Requests.Count > 0)
        {
            var tile = new Grid();
            tile.Children.Add(mark);
            var sign = PopupSign(tab);
            sign.HorizontalAlignment = HorizontalAlignment.Right;
            sign.VerticalAlignment = VerticalAlignment.Bottom;
            sign.Margin = new Thickness(0, 0, -4, -4);
            tile.Children.Add(sign);
            mark = tile;
        }
        if (!plainNewTab)
        {
            DockPanel.SetDock(mark, Dock.Left);
            row.Children.Add(mark);
        }
        if (!pinned && PinIconHome.Wandered(tab))
        {
            badge.ToolTip = "Back to pinned page";
            var original = badge.Child;
            badge.MouseEnter += (_, _) => badge.Child = Symbols.Draw("arrow.uturn.backward", "Muted", 11);
            badge.MouseLeave += (_, _) => badge.Child = original;
            badge.PreviewMouseLeftButtonDown += (_, args) =>
            {
                if (Keyboard.Modifiers != ModifierKeys.None) return;
                args.Handled = true;
                GoToPinHome(tab);
            };
            if (Prefs.PinSlash && !compact && !openedIcon)
            {
                var slash = Design.Text(" /", "Muted");
                DockPanel.SetDock(slash, Dock.Left);
                row.Children.Add(slash);
            }
        }
        TextBlock? titleText = null;
        PullRequestTitlePanel? titleContent = null;
        Button? stripCross = null;
        Button? sidebarCross = null;
        Button? sidebarPeek = null;
        System.Windows.Shapes.Path? loadingRing = null;
        var loading = sidebarRow && pageLoading;
        var peeking = !compact && !openedIcon && PeeksFor(tab).Count > 0;
        // The ellipsis has its own side bearing and backs up by up to one
        // glyph. Keep the text slot as wide as the other row-end controls.
        const double trailing = 7;
        if (!compact && !openedIcon)
        {
            var delete = tab.Pinned && Prefs.PinCrossDeletes;
            var glyph = PinIconHome.CloseGlyph(tab.IsPin, delete);
            var closeName = (delete ? "Delete pin " : "Close ") + tab.Label;
            var canClose = PinIconHome.ShowsClose(tab.IsPin, !CanCloseTab(tab), delete);
            void Close() => CloseTab(tab, single: delete, deletePin: delete);
            if (sidebarRow)
            {
                if (canClose)
                {
                    sidebarCross = MakeSidebarCross(glyph, closeName, Close);
                    if (tab.IsPin && !delete) sidebarCross.ToolTip = "Put down pin";
                    var overlay = new Canvas { Width = 0 };
                    Canvas.SetRight(sidebarCross, -trailing);
                    overlay.Children.Add(sidebarCross);
                    Panel.SetZIndex(overlay, 1);
                    DockPanel.SetDock(overlay, Dock.Right);
                    row.Children.Add(overlay);
                }
                if (loading)
                {
                    loadingRing = SidebarLoadingRing();
                    loadingRing.Margin = new Thickness(8, 0, 0, 0);
                    DockPanel.SetDock(loadingRing, Dock.Right);
                    row.Children.Add(loadingRing);
                }
            }
            else
            {
                var close = Design.Button(Symbols.Draw(glyph, "Muted", 8), closeName, Close);
                if (tab.IsPin && !delete) close.ToolTip = "Put down pin";
                close.Visibility = canClose ? Visibility.Visible : Visibility.Collapsed;
                close.Width = 20;
                close.MinHeight = 19;
                close.Padding = new Thickness(0);
                close.Opacity = 0;
                DockPanel.SetDock(close, Dock.Right);
                row.Children.Add(close);
                if (top && !splitMember) stripCross = close;
                else
                {
                    void RevealClose(bool hovering)
                    {
                        close.IsHitTestVisible = hovering || close.IsKeyboardFocused;
                        close.Opacity = close.IsHitTestVisible ? 1 : 0;
                    }
                    RevealClose(false);
                    row.MouseEnter += (_, _) => RevealClose(true);
                    row.MouseLeave += (_, _) => RevealClose(false);
                    close.IsKeyboardFocusedChanged += (_, _) => RevealClose(row.IsMouseOver);
                }
            }
            if (peeking)
            {
                var peekBadge = Design.Button(Symbols.Draw("eye", "Muted", 11), "Peek on " + tab.Label, () =>
                {
                    if (peekFrom == tab.Id && Prefs.PeekOverview) ShowPeekOverview();
                    else if (PeeksFor(tab).LastOrDefault() is { } page) BringPeekToFront(tab, page);
                });
                peekBadge.Padding = new Thickness(3, 0, 3, 0);
                DockPanel.SetDock(peekBadge, Dock.Right);
                row.Children.Add(peekBadge);
                if (sidebarRow) sidebarPeek = peekBadge;
            }
            if (tab.Popups.Requests.Count > 0)
            {
                var sign = PopupSign(tab);
                DockPanel.SetDock(sign, Dock.Right);
                row.Children.Add(sign);
            }
            var rest = tab == Active && !Address.IsInternal(tab.Url)
                ? AtRest.Said(RestAddress(tab), Prefs.ShowAddressOnActiveTab) : null;
            var showAddress = rest != null;
            var brush = titleActive || Prefs.HighContrastTabs ? "Ink" : top ? "Muted" : "RowText";
            var label = Design.Text(tab.Label, brush, !top && Prefs.RoomyTabs ? 14 : 12.5);
            label.FontFamily = Design.SmallText;
            titleText = label;
            Action<bool>? updateAddress = null;
            if (rest != null)
            {
                var location = new AtRestLabel("TabRestAddress") { FontSize = label.FontSize };
                Design.Use(location, Control.ForegroundProperty, "Ink");
                location.SetText("", rest, compact: top && !splitMember);
                var inline = new System.Windows.Documents.InlineUIContainer(location) { BaselineAlignment = BaselineAlignment.Center };
                bool EditingAddress() => address != null && !launching && !switchMode;
                void UpdateLabel(bool hover)
                {
                    var showTitle = hover || EditingAddress();
                    if (row.Parent is Button tabButton)
                        System.Windows.Automation.AutomationProperties.SetHelpText(tabButton, showTitle ? "" : rest.Text);
                    if (showTitle)
                    {
                        label.TextTrimming = TextTrimming.CharacterEllipsis;
                        label.Text = tab.Label;
                        ApplyTidyGlint(label, tab);
                    }
                    else if (!ReferenceEquals(label.Inlines.FirstInline, inline))
                    {
                        label.TextTrimming = TextTrimming.None;
                        label.Inlines.Clear();
                        label.Inlines.Add(inline);
                    }
                }
                UpdateLabel(row.IsMouseOver);
                var wasEditing = EditingAddress();
                void EditingChanged(object sender, DependencyPropertyChangedEventArgs args)
                {
                    var editing = EditingAddress();
                    if (editing == wasEditing) return;
                    wasEditing = editing;
                    UpdateLabel(row.IsMouseOver);
                }
                row.Loaded += (_, _) =>
                {
                    wasEditing = EditingAddress();
                    overlay.IsVisibleChanged += EditingChanged;
                    UpdateLabel(row.IsMouseOver);
                };
                row.Unloaded += (_, _) => overlay.IsVisibleChanged -= EditingChanged;
                row.MouseEnter += (_, _) => UpdateLabel(true);
                updateAddress = UpdateLabel;
            }
            else ApplyTidyGlint(label, tab);
            label.Margin = new Thickness(plainNewTab || top && tab.Url == Address.Blank ? 0 : top ? 6 : ArcColumn ? 10 : 8,
                0, sidebarRow ? 0 : 2, 0);
            if (liquidRow) label.FontWeight = FontWeights.SemiBold;
            else if (ArcColumn && live) label.FontWeight = FontWeights.Medium;
            titleContent = PullRequestTitle(tab, label, showAddress, row);
            row.Children.Add(titleContent);
            WatchTabMemory(row, label, tab);
            // Restore the address after the memory handler restores the original label text.
            if (updateAddress != null) row.MouseLeave += (_, _) => updateAddress(false);
        }
        var pinTile = pinned && !listedTile;
        var fill = (top || openedIcon, pinTile, selected) switch
        {
            (true, _, true) => "Wash",
            (true, true, false) => "Tile",
            (false, true, true) => "PinLive",
            (false, true, false) => "PinRest",
            (false, false, true) => "RowLive",
            _ => null
        };
        var button = Design.Button(row, tab.Label, () => PickTab(tab), fill);
        if (!top && !openedIcon)
        {
            button.Template = (selected ? Design.SidebarSelection : pinTile ? Design.SidebarPin : Design.SidebarRow).Value;
            if (!compact)
            {
                button.Tag = new CornerRadius(ArcColumn || liquidRow ? 10 : 9);
                if (!titleActive && !Prefs.HighContrastTabs) ApplyHoverInk(button, "RowText");
            }
        }
        else if (top && splitMember && !compact)
            button.Template = (selected ? Design.SidebarSelection : Design.SidebarRow).Value;
        if (picked) AutomationProperties.SetItemStatus(button, "Selected");
        if (sidebarRow && picked)
        {
            if (!live) Design.Use(button, Control.BackgroundProperty, "Wash");
            var outline = ((Brush)FindResource("Ink")).Clone();
            outline.Opacity = .35;
            button.BorderBrush = outline;
        }
        shortcutRows[tab.Id] = button;
        if (live && !top && !openedIcon && tab == Active)
            MatchSidebarSelection(button, tab.Id, !splitMember && UseLiquidTab(pinTile));
        // A folder pin is drawn as a group row, not a square. Use the same
        // treatment when suspension completes and when the sidebar is rebuilt.
        void ShowSleeping()
        {
            if (pinned)
            {
                if (!PinSquareColours) icon.Opacity = .45;
            }
            else if (inGroup || Prefs.DimSleepingTabs)
            {
                void Dim(bool sleeping)
                {
                    AddressMotion.Fade(icon, sleeping ? .45 : 1, Prefs);
                    if (titleText != null) AddressMotion.Fade(titleText, sleeping ? .45 : 1, Prefs);
                }
                Dim(!button.IsMouseOver);
                button.MouseEnter += (_, _) => Dim(false);
                button.MouseLeave += (_, _) => Dim(true);
            }
        }
        if (!live && tab.IsPin)
            TrackPinSleep(button, tab, ShowSleeping);
        if (!titleActive && !(tab.IsPin && tab.Suspended) && tab.Url != Address.Blank &&
            !Address.IsInternal(tab.Url) && PinLooksAsleep(tab))
            ShowSleeping();
        if (pinned && !ArcColumn && !selected && !Prefs.HighContrastTabs && icon.Child is TextBlock)
            ApplyHoverInk(button, "Muted");
        if (pinned && live && PinSquareColours) ColourPin(button, icon);
        if (ArcColumn && pinned) StyleArcPin(button, icon, live, picked, listedTile);
        // Apply after the Arc tile's hairline so an exempt pin keeps its own rim.
        MarkKeptAwake(button, icon, tab, selected, pinned);
        if (live && (!top || splitMember) && SystemParameters.HighContrast)
            button.BorderBrush = SystemColors.WindowTextBrush;
        if (titleActive && !pinned && !top && !icons && !openedIcon && !SystemParameters.HighContrast &&
            (ArcColumn || BoldWash))
        {
            var dark = Design.IsDark(Prefs.Look);
            var arc = ArcColumn;
            button.Loaded += (_, _) =>
            {
                if (button.Template.FindName("Surface", button) is Border fillLayer)
                    fillLayer.Effect = new System.Windows.Media.Effects.DropShadowEffect
                    {
                        BlurRadius = arc ? 4 : 2, ShadowDepth = 1, Direction = 270,
                        Opacity = !arc ? .12 : dark ? .22 : .07
                    };
                if (arc && !picked && button.Template.FindName("Edge", button) is Border edge)
                    edge.BorderThickness = new Thickness(.5);
            };
            if (arc && !picked)
                button.BorderBrush = new SolidColorBrush(dark ? Color.FromArgb(31, 255, 255, 255) : Color.FromArgb(15, 0, 0, 0));
        }
        button.HorizontalContentAlignment = compact ? HorizontalAlignment.Center : HorizontalAlignment.Stretch;
        button.Padding = compact ? new Thickness(4) : top || openedIcon ? new Thickness(inGroup ? 14 : 8, 1, 2, 1) :
            new Thickness(inGroup && !tab.Pinned ? 24 : 10, 0, trailing, 0);
        if (compact)
        {
            if (!pinned || !Prefs.ArcSidebar || top || icons)
                button.Width = pinned && !icons ? Prefs.RoomyTabs ? 42 : 34 : Metrics.iconTile;
            button.Height = pinned && Prefs.RoomyTabs && !icons ? 38 : Metrics.iconTile;
        }
        else if (top) button.Width = StripPillWidth;
        else if (!openedIcon) button.MinHeight = SidebarRowHeight;
        button.Margin = new Thickness(0, 0, top || compact && !icons ? 4 : 0, compact ? 4 : Metrics.tabGap);
        if (sidebarRow && titleContent != null)
        {
            row.Height = SidebarRowHeight;
            ConfigureSidebarRowEnd(button, sidebarCross, sidebarPeek, loadingRing, titleContent);
        }
        if (top && pinned) SizeStripPin(button);
        else if (stripCross != null) ConfigureStripTab(button, row, mark, stripCross, tab, selected);
        else if (live && !compact && (!top || splitMember)) WatchTabReading(button, tab);
        if (openedIcon) ConfigureOpenedIconRow(button, tab, mark, selected, pinned && !listedTile);
        // Expanded rows own their close target. The compact wrapper replaces
        // the button content and would discard the title and active lens.
        else if (icons && Prefs.HasIconClose(tab, Active) && CanCloseTab(tab))
            AttachIconClose(button, row, tab, Prefs.IconCloseInMiddle && tab == Active);
        // A tab menu includes many commands and submenus. Build them for the
        // row being opened, not for every tab on every navigation or title change.
        button.ContextMenu = new ContextMenu { Tag = (Func<ContextMenu>)(() => TabMenu(tab)) };
        button.ContextMenuOpening += (_, _) => PrepareTabMenu(button);
        if (icons) DescribeIconTile(button, tab);
        AttachPreview(button, tab);
        if (selected && addressAnchor is null) addressAnchor = button;
        bool ChildAction(object source)
        {
            for (var item = source as Visual; item != null && item != button;
                item = VisualTreeHelper.GetParent(item) as Visual)
                if (item is ButtonBase or TextBoxBase || item == badge && PinIconHome.Wandered(tab)) return true;
            return false;
        }
        button.PreviewMouseDoubleClick += (_, args) =>
        {
            if (args.ChangedButton != MouseButton.Left || pinned || nameEditor != null || ChildAction(args.OriginalSource)) return;
            if (Prefs.ClickRenames && !icons) RenameInRow(button, tab);
            else
            {
                if (tab != Active) Select(tab, false);
                if (!Prefs.ClickKeepsName || !Prefs.AlwaysShowAddress || icons) EditTabAddress(tab);
            }
            args.Handled = true;
        };
        Point? dragOrigin = null;
        var middle = false;
        button.PreviewMouseDown += (_, args) =>
        {
            if (ChildAction(args.OriginalSource) || nameEditor != null) return;
            if (args.ChangedButton == MouseButton.Middle)
            {
                middle = true;
                button.CaptureMouse();
                args.Handled = true;
                return;
            }
            if (pinned && args.ChangedButton == MouseButton.Left) PinPress(tab, args);
            if (args.Handled || args.ChangedButton != MouseButton.Left || args.ClickCount != 1) return;
            if (Keyboard.Modifiers == ModifierKeys.None && tab != Active &&
                !(browser.Selection.Count > 1 && browser.Selection.Contains(tab.Id)))
            {
                args.Handled = true;
                SelectOnPress(tab, args.GetPosition(this));
                return;
            }
            dragOrigin = args.GetPosition(button);
        };
        button.PreviewMouseUp += (_, args) =>
        {
            if (!middle || args.ChangedButton != MouseButton.Middle) return;
            args.Handled = true;
            middle = false;
            var inside = new Rect(button.RenderSize).Contains(args.GetPosition(button));
            if (button.IsMouseCaptured) button.ReleaseMouseCapture();
            if (inside && browser.Space.Tabs.Contains(tab)) CloseTab(tab);
        };
        button.MouseLeave += (_, _) => { if (!button.IsMouseCaptured) middle = false; };
        button.LostMouseCapture += (_, _) => { dragOrigin = null; middle = false; };
        button.PreviewMouseMove += (_, args) =>
        {
            if (dragOrigin is not { } origin || !button.IsMouseCaptured || nameEditor != null ||
                args.LeftButton != MouseButtonState.Pressed || OnTileControl(args.OriginalSource)) return;
            var delta = args.GetPosition(button) - origin;
            if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            args.Handled = true;
            button.ReleaseMouseCapture();
            DragTab(button, tab);
        };
        button.AllowDrop = true;
        if (!pinned && !tab.Pinned) AttachSplitDrop(button, tab);
        button.Drop += (_, args) =>
        {
            if (tab.PinnedAsRow && DraggedFolder(args) is { } carry)
            {
                if (browser.PlacePinFolder(carry, tab.GroupId, beside: tab,
                    after: args.GetPosition(button).Y > button.ActualHeight / 2)) FolderChanged();
                args.Handled = true;
                return;
            }
            if (DraggedTab(args) is not { } moved || moved == tab) return;
            var zone = !tab.Pinned ? DropZone.Loose : tab.PinnedAsRow ? DropZone.Listed : DropZone.Squares;
            var candidates = browser.Space.Tabs.Where(item => item != moved && item.SharedPinUrl is null &&
                item.Pinned == tab.Pinned && item.PinnedAsRow == tab.PinnedAsRow && item.GroupId == tab.GroupId &&
                (!item.Pinned || browser.PinUnit(item)[0] == item)).ToList();
            var position = args.GetPosition(button);
            var (edge, after) = TabRowPlacement(tab, button, position);
            var openAfterMove = !top && zone == DropZone.Loose && !moved.IsPin &&
                moved != Active && tab.GroupId == null && moved.GroupId == null && browser.Selection.Count == 0;
            var target = tab.Pinned ? browser.PinUnit(tab)[0] : edge;
            if (!browser.DropTab(moved, zone, candidates.IndexOf(target) + (after ? 1 : 0), tab.GroupId,
                afterPin: zone == DropZone.Listed && after ? target : null)) return;
            args.Handled = true;
            args.Effects = DragDropEffects.Move;
            // Keep the original page under the pointer for edge splits. A
            // completed column reorder selects the carried row on release.
            if (openAfterMove) Select(moved, focus: false);
            else { Draw(); app.Dirty(); }
        };
        return button;
    }

    private double SidebarRowHeight => Prefs.RoomyTabs ? 36 : 28;

    private Button MakeSidebarCross(string glyph, string title, Action close)
    {
        // Keep the full-size hit target in layout and automation. Scrolling
        // through a long column needn't create a glyph for every hidden X.
        var arc = ArcColumn;
        var button = new Button
        {
            Template = OpenedIconButton.Value, DataContext = tileControl, ToolTip = title, BorderBrush = Brushes.Transparent,
            Width = 30, MinHeight = SidebarRowHeight, Height = SidebarRowHeight, Padding = new Thickness(0),
            Visibility = Visibility.Hidden, Opacity = 0, IsHitTestVisible = false, IsTabStop = false
        };
        AutomationProperties.SetName(button, title);
        button.Click += (_, _) => close();
        button.IsVisibleChanged += FirstShow;
        return button;

        void FirstShow(object sender, DependencyPropertyChangedEventArgs args)
        {
            if (!button.IsVisible) return;
            button.IsVisibleChanged -= FirstShow;
            var size = arc ? 18 : 15;
            var face = new Border
            {
                Width = size, Height = size, CornerRadius = new CornerRadius(arc ? 5 : 9),
                Child = Symbols.Draw(glyph, "Muted", arc ? 9 : 8),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            };
            Design.Use(face, Border.BackgroundProperty, "Wash");
            button.Content = face;
            button.MouseEnter += (_, _) => Design.Use(face, Border.BackgroundProperty, "PinHover");
            button.MouseLeave += (_, _) => Design.Use(face, Border.BackgroundProperty, "Wash");
        }
    }

    private void ConfigureSidebarRowEnd(Button button, Button? cross, Button? peekBadge,
        FrameworkElement? ring, PullRequestTitlePanel title)
    {
        if (cross == null) return;
        const double fadeEnd = 25, fadeStart = fadeEnd + 14;
        var exposed = false;
        var transition = 0;
        button.MouseEnter += (_, _) => Show(true);
        button.MouseLeave += (_, _) => Show(button.IsKeyboardFocusWithin);
        button.IsKeyboardFocusWithinChanged += (_, _) => Show(button.IsKeyboardFocusWithin || button.IsMouseOver);
        button.Loaded += (_, _) => Show(button.IsMouseOver || button.IsKeyboardFocusWithin);
        title.SizeChanged += (_, _) => FadeTitle();
        title.ContentWidthChanged += FadeTitle;

        void Show(bool reveal)
        {
            reveal |= cross.IsKeyboardFocused;
            if (exposed == reveal) return;
            exposed = reveal;
            var ticket = ++transition;
            cross.IsHitTestVisible = cross.IsTabStop = reveal;
            if (reveal) cross.Visibility = Visibility.Visible;
            var before = cross.Opacity;
            var opacity = reveal ? 1d : 0d;
            cross.Opacity = opacity;
            if (cross.IsLoaded && AddressMotion.Animates(Prefs))
            {
                var motion = AddressMotion.Tween(before, opacity);
                if (!reveal) motion.Completed += (_, _) =>
                {
                    if (ticket == transition) cross.Visibility = Visibility.Hidden;
                };
                cross.BeginAnimation(OpacityProperty, motion);
            }
            else
            {
                cross.BeginAnimation(OpacityProperty, null);
                if (!reveal) cross.Visibility = Visibility.Hidden;
            }
            if (ring != null) AddressMotion.Fade(ring, exposed ? 0 : 1, Prefs);
            if (peekBadge != null && ring == null) peekBadge.Visibility = exposed ? Visibility.Hidden : Visibility.Visible;
            FadeTitle();
        }

        void FadeTitle()
        {
            var width = title.ActualWidth;
            var available = exposed && width > 0 ? button.ActualWidth - title.TranslatePoint(new Point(), button).X : 0;
            var end = available - fadeEnd;
            if (!exposed || width <= 0 || title.ContentWidth <= end)
            {
                title.ClearValue(OpacityMaskProperty);
                title.ClearValue(ClipProperty);
                return;
            }
            if (SystemParameters.HighContrast)
            {
                title.Clip = new RectangleGeometry(new Rect(0, 0, Math.Max(0, end), title.ActualHeight));
                return;
            }
            var start = Math.Max(0, available - fadeStart);
            title.OpacityMask = new LinearGradientBrush
            {
                MappingMode = BrushMappingMode.Absolute,
                StartPoint = new Point(start, 0),
                EndPoint = new Point(Math.Max(start + .01, end), 0),
                GradientStops = [new GradientStop(Colors.Black, 0), new GradientStop(Colors.Transparent, 1)]
            };
        }
    }

    private System.Windows.Shapes.Path SidebarLoadingRing() => Design.LoadingRing(Prefs);

    private Border MakeTabBadge(Tab tab, bool tile = false, bool listed = false)
    {
        var square = tile && !top && !icons && !OpeningIcons;
        var scale = square ? PinDrop.Square(Prefs, listed) : 34;
        var size = tile ? ArcColumn ? Math.Min(21, scale * 19 / 34) : scale * 16 / 34 :
            top ? 15 : icons || OpeningIcons ? 16 : (Prefs.RoomyTabs ? 17 : 15) + (ArcColumn ? 1 : 0);
        var radius = size * .22;
        var badge = new Border
        {
            Width = size, Height = size, CornerRadius = new CornerRadius(radius),
            VerticalAlignment = VerticalAlignment.Center
        };
        if (!tile && (icons || OpeningIcons) && !tab.Private && tab.Url == Address.Blank)
        {
            badge.Child = BlankIconMark(tab == Active ? "Ink" : "Muted");
            return badge;
        }
        if (tab.PinLetter is null && Prefs.SiteIcons)
        {
            var symbol = Address.InternalRoot(tab.Url) switch
            {
                Address.Settings => "gearshape", Address.Downloads => "arrow.down.circle",
                Address.Bookmarks => "bookmark", Address.History or Address.ArchivedTabs => "clock.arrow.circlepath",
                Address.Passwords => "key", Address.Import => "arrow.down.circle", Address.ReleaseNotes => "sparkles", _ => null
            };
            if (symbol != null)
            {
                badge.Child = Symbols.Draw(symbol, "Ink", size * .88);
                badge.Child.Opacity = .75;
                return badge;
            }
            var icon = web.GetValueOrDefault(tab.Id)?.Favicon;
            if (icon == null && !tab.Private && !PrivateWindow &&
                Uri.TryCreate(tab.Url, UriKind.Absolute, out var url) && url.Scheme is "http" or "https")
                icon = app.TileIcons.Cached(CurrentProfile, url, Library);
            if (icon != null)
            {
                var image = new Image
                {
                    Source = icon, Width = size, Height = size,
                    Clip = new RectangleGeometry(new Rect(0, 0, size, size), radius, radius)
                };
                RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
                badge.Child = image;
                if (tile) IconRaster.AddPlate(badge, Design.IsDark(Prefs.Look));
                return badge;
            }
        }
        if (!tile)
        {
            var ground = ((Brush)FindResource("Ink")).Clone();
            ground.Opacity = .06;
            badge.Background = ground;
        }
        var first = tab.PinLetter ?? tab.Label.EnumerateRunes().FirstOrDefault().ToString();
        var ink = Prefs.HighContrastTabs || tile && Active == tab ? "Ink" : "Muted";
        badge.Child = tab.Private ? Symbols.Draw("lock", ink, size * .6) :
            Design.Text(string.IsNullOrWhiteSpace(first) || first == "\0" ? "+" : first.ToUpperInvariant(), ink,
                tile ? scale * 12 / 34 : size * .56);
        if (badge.Child is TextBlock label)
        {
            label.FontWeight = FontWeights.Medium;
            label.HorizontalAlignment = HorizontalAlignment.Center;
        }
        return badge;
    }

    private bool ShowProfileDoor => !browser.HidesPins && !PrivateWindow && !Prefs.HideProfileButton &&
        app.LinkSpaces().Any(space => App.ProfileName(space.Profile) != CurrentProfile);

    private Button BookmarkDoor()
    {
        ContextMenu? dropdown = null;
        var door = ToolButton("bookmark", "Bookmarks", anchor =>
        {
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)) { Manage(); return; }
            if (dropdown?.IsOpen == true) { dropdown.IsOpen = false; return; }
            var tab = Active;
            var target = Library.BookmarkTarget(tab);
            var kept = target != null && Library.Bookmarks.Contains(target);
            var tree = Library.BookmarkTree();
            dropdown = BookmarkMenu(tree);
            if (tree.Count == 0)
            {
                dropdown.Items.Clear();
                dropdown.Items.Add(new MenuItem { Header = "No bookmarks yet", IsEnabled = false });
            }
            dropdown.Items.Add(new Separator());
            var page = new MenuItem
            {
                Header = kept ? "Edit This Bookmark…" : "Add This Page",
                Icon = BookmarkMark(kept), IsEnabled = target != null
            };
            page.Click += (_, _) => BookmarkTab(tab);
            dropdown.Items.Add(page);
            var manage = new MenuItem { Header = "Manage Bookmarks…" };
            manage.Click += (_, _) => Manage();
            dropdown.Items.Add(manage);
            if (!top && !buttonsUp)
            {
                dropdown.MinWidth = 280;
                ShowBookmarkMenu(anchor, dropdown, Prefs.SidebarOnRight ? PlacementMode.Left : PlacementMode.Right);
            }
            else ShowBookmarkMenu(anchor, dropdown);
        });
        door.MinHeight = door.Width = door.Height = 26;
        door.Padding = new Thickness(0);
        bool? bookmarked = null;
        void Refresh()
        {
            var kept = Library.BookmarkTarget(Active) is { } target && Library.Bookmarks.Contains(target);
            if (bookmarked == kept) return;
            bookmarked = kept;
            door.Content = BookmarkMark(kept);
            AutomationProperties.SetItemStatus(door, kept ? "Bookmarked" : "");
        }
        refreshBookmarkDoor = Refresh;
        Refresh();
        door.Unloaded += (_, _) => { if (dropdown != null) dropdown.IsOpen = false; };
        door.PreviewMouseRightButtonUp += (_, args) => { args.Handled = true; Manage(); };
        door.MouseDoubleClick += (_, args) =>
        {
            if (args.ChangedButton != MouseButton.Left) return;
            args.Handled = true;
            Manage();
        };
        door.MouseDown += (_, args) =>
        {
            if (args.ChangedButton != MouseButton.Middle) return;
            args.Handled = true;
            Manage();
        };
        return door;

        void Manage()
        {
            if (dropdown != null) dropdown.IsOpen = false;
            ShowLibrary(LibraryPage.Bookmarks);
        }
    }

    // Keep at least one tab and the space switcher reachable even with many
    // pinned extensions. Only the tools above the switcher scroll when crowded.
    private sealed class ColumnTools(double reserved) : ScrollViewer
    {
        protected override Size MeasureOverride(Size constraint)
        {
            constraint.Height = Math.Max(0, constraint.Height - reserved);
            return base.MeasureOverride(constraint);
        }
    }

    private FrameworkElement MakeFoot(double room)
    {
        var vertical = icons;
        var spread = !browser.HidesPins && !PrivateWindow && Prefs.ShowsSpacesSpread;
        var profile = ShowProfileDoor;
        var bookmarks = !browser.HidesPins && !Prefs.HideBookmarksButton && !buttonsUp;
        var extensions = ShowExtensionDoor && !puzzleAtTop && !ExtensionsInToolbar;
        var spaces = ShowsSpaceSwitcher && !buttonsUp;
        var downloads = !buttonsUp && !browser.HidesPins;

        if (vertical)
        {
            var column = new DockPanel { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 2) };
            AutomationProperties.SetAutomationId(column, "SidebarFooter");
            var leading = new StackPanel();
            if (downloads) AddDownloadDoor(leading);
            if (!PinnedAtAddress && !ExtensionsInToolbar && PinnedExtensions() is { Length: > 0 } pins)
                leading.Children.Add(new ExtensionPinPanel(pins, perRow: 1) { Margin = new Thickness(0, 2, 0, 0) });
            if (extensions) Add(leading, ExtensionButton());
            if (bookmarks) Add(leading, BookmarkDoor());
            var trailing = new StackPanel();
            if (profile) Add(trailing, Profile());
            if (spread) Add(trailing, Spread());
            var reserved = Metrics.iconTile + 8 + 28 * (trailing.Children.Count + (spaces ? 1 : 0));
            var tools = new ColumnTools(reserved)
            {
                Content = leading, Focusable = false, PanningMode = PanningMode.VerticalOnly,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Hidden
            };
            AutomationProperties.SetAutomationId(tools, "ColumnTools");
            DockPanel.SetDock(tools, Dock.Top);
            column.Children.Add(tools);
            DockPanel.SetDock(trailing, Dock.Bottom);
            column.Children.Add(trailing);
            if (spaces && Prefs.SpaceButtons) column.Children.Add(MakeAdaptiveSpaceButtons(vertical: true));
            else if (spaces) Add(column, SpaceMenuButton());
            else column.LastChildFill = false;
            return column;
        }

        var foot = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) };
        AutomationProperties.SetAutomationId(foot, "SidebarFooter");
        var shown = spaces && Prefs.SpaceButtons ? SpacesForButtons() : [];
        var slots = SpaceButtons.Slots(Prefs.SpaceButtons, shown.Length, Prefs.SpacePlus);
        var downloadSlot = downloads && (Prefs.AlwaysShowDownloads || app.Fetches.Listed(CurrentProfile).Any() ||
            app.Fetches.Running(CurrentProfile).Any() || app.Fetches.JustCompleted(CurrentProfile) || HasFloatingDownloads);
        var doors = (spread ? 1 : 0) + (profile ? 1 : 0) + (bookmarks ? 1 : 0) + (extensions ? 1 : 0) + (downloadSlot ? 1 : 0);
        var separate = slots > 0 && doors * 28 + slots * 22 - 2 <= room;
        var dotSlot = spaces && !separate;
        if (spread && !separate) Add(foot, Spread());
        if (profile) Add(foot, Profile());
        if (dotSlot) Add(foot, SpaceMenuButton());
        var pinnedWidth = 0d;
        if (!PinnedAtAddress && !ExtensionsInToolbar)
        {
            // The puzzle still exposes any pins that cannot fit beside the permanent buttons.
            var reserved = doors + (separate ? slots : dotSlot ? 1 : 0);
            var across = Math.Max(0, (int)((room + 2) / 28) - reserved);
            if (across > 0)
            {
                var pins = PinnedExtensions(2 * across);
                if (pins.Length > 0)
                {
                    pinnedWidth = ExtensionSlot.Step * Math.Min(across, pins.Length);
                    var run = new ExtensionPinPanel(pins, perRow: across) { Width = pinnedWidth };
                    foot.Children.Add(run);
                }
            }
        }
        if (extensions) Add(foot, ExtensionButton());
        if (bookmarks) Add(foot, BookmarkDoor());
        if (separate)
        {
            // Side.swift centers the entire group between the two corner
            // actions. Without individual space buttons it stays leading.
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
            AutomationProperties.SetAutomationId(row, "SidebarFooter");
            AutomationProperties.SetAutomationId(foot, "");
            if (spread) Add(row, Spread());
            var buttonRoom = room - doors * 28 - pinnedWidth;
            if (Prefs.SpacePlus)
            {
                var plusWidth = Math.Clamp(buttonRoom - shown.Length * 22, 20, 26);
                var plus = NewSpaceButton(plusWidth);
                DockPanel.SetDock(plus, Dock.Right);
                row.Children.Add(plus);
                buttonRoom -= plusWidth + 2;
            }
            foot.Margin = new Thickness(0);
            foot.HorizontalAlignment = HorizontalAlignment.Center;
            foot.VerticalAlignment = VerticalAlignment.Center;
            foot.Children.Add(MakeSpaceButtons(shown, separatePlus: true, room: buttonRoom));
            if (downloads) AddDownloadDoor(foot);
            row.Children.Add(foot);
            return row;
        }
        if (downloads) AddDownloadDoor(foot);
        return foot;

        void Add(Panel target, Button item)
        {
            SizeTool(item);
            item.Margin = vertical ? new Thickness(0, 2, 0, 0) : new Thickness(0, 0, 2, 0);
            target.Children.Add(item);
        }
        Button Profile() => ToolButton("person.crop.circle", "Profiles", ShowProfiles);
        Button Spread() => Design.Button(Symbols.Draw("rectangle.split.3x1", size: 14), "Every space side by side", ShowSpacesSpread);
    }

    private static void SizeTool(Button button)
    {
        button.MinHeight = button.Width = button.Height = 26;
        button.HorizontalAlignment = HorizontalAlignment.Center;
        button.VerticalAlignment = VerticalAlignment.Center;
        button.Tag = new CornerRadius(8);
        button.Padding = new Thickness(0);
    }

    private Button ToolButton(string glyph, string title, Action<FrameworkElement> action)
    {
        Button? button = null;
        button = Design.Button(Symbols.Draw(glyph, size: 14), title, () => action(button!));
        ApplyHoverInk(button, "Muted", top ? "Ink" : "RowHoverText");
        return button;
    }

    internal static Brush? Paint(string source)
    {
        var colors = source.Split(',', StringSplitOptions.TrimEntries);
        if (colors.Length == 1 && ParseColor(colors[0]) is { } single)
            return new SolidColorBrush(single);
        if (colors.Length == 2 && ParseColor(colors[0]) is { } first && ParseColor(colors[1]) is { } second)
            return new LinearGradientBrush(first, second, 45);
        return null;
    }

    private void DropOnPage(object sender, DragEventArgs args)
    {
        var pane = stage.InputHitTest(args.GetPosition(stage)) as FrameworkElement;
        while (pane is not null && pane.Tag is not Guid)
            pane = pane.Parent as FrameworkElement;
        var anchor = pane?.Tag is Guid id ? browser.Space.Tabs.Find(tab => tab.Id == id) : Active;
        if (anchor is not null && DraggedTab(args) is { } dragged && browser.PairTabs(anchor, dragged))
        {
            args.Handled = true;
            Draw();
            app.Dirty();
        }
    }
}
