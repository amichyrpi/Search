using System.Globalization;
using System.Net.Http;
using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace Search.Windows;

internal sealed partial class BrowserWindow
{
    private const string PinFolderFormat = "Search.Windows.PinFolder";
    private const double PinFolderIndent = 14;
    private const double SectionRowGap = 2;
    private TabGroup? animatingSection;
    private TabGroup? namingSection;
    private bool restoreSectionFocus;
    private readonly CancellationTokenSource feedRequests = new();
    private readonly DispatcherTimer feedTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly SemaphoreSlim feedSlots = new(4);

    private void StartFeedRefresh()
    {
        if (feedTimer.IsEnabled) return;
        feedTimer.Tick += (_, _) =>
        {
            feedTimer.Interval = TimeSpan.FromMinutes(30);
            if (!Prefs.ShowsPinRows || !Prefs.PinFolders) return;
            foreach (var group in SpaceRows.SelectMany(space => space.Groups).Where(group => group.IsLive).ToArray())
                _ = RefreshFeed(group);
        };
        feedTimer.Start();
    }

    internal async void AskForFeed(TabGroup? parent = null)
    {
        if (AskText("New Live Folder", "https://") is not { } address) return;
        if (Feed.Address(address) is not { } url) { Status("Enter a website or feed address."); return; }
        await AddFeed(url, parent);
    }

    internal async Task<TabGroup?> AddFeed(Uri url, TabGroup? parent = null)
    {
        var space = browser.Space;
        try
        {
            var read = await Feed.Load(url, feedRequests.Token);
            if (closed || !SpaceRows.Contains(space)) return null;
            var group = new TabGroup
            {
                Name = string.Concat(read.Title.EnumerateRunes().Take(200)), PinFolder = true, FeedUrl = read.Feed.AbsoluteUri,
                Items = read.Items, ParentId = PinTree.CanMake(space, parent?.Id) ? parent?.Id : null
            };
            space.Groups.Add(group);
            if (parent != null && group.ParentId == parent.Id) parent.Collapsed = false;
            Prefs.ListPins = Prefs.PinFolders = true;
            FolderChanged();
            return group;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or OperationCanceledException)
        {
            if (!closed) Status(error is InvalidDataException ? error.Message : "Could not load a feed from " + url.Host + ".");
            return null;
        }
    }

    internal async Task RefreshFeed(TabGroup folder)
    {
        if (closed || folder.Fetching || !Prefs.ShowsPinRows || !Prefs.PinFolders || Feed.Address(folder.FeedUrl) is not { } url) return;
        folder.Fetching = true;
        try
        {
            var token = feedRequests.Token;
            await feedSlots.WaitAsync(token);
            try
            {
                if (!StillHere()) return;
                var read = await Feed.Load(url, token);
                if (!StillHere()) return;
                var items = Feed.KeepingIds(read.Items, folder.Items ?? []);
                var changed = folder.Items is null || !items.SequenceEqual(folder.Items);
                if (changed) { folder.Items = items; app.Dirty(); }
                var failed = folder.FeedFailed;
                folder.FeedFailed = false;
                if ((changed || failed) && browser.Space.Groups.Contains(folder)) DrawChrome();
            }
            finally { feedSlots.Release(); }
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or OperationCanceledException)
        {
            if (!StillHere()) return;
            folder.FeedFailed = true;
            if (browser.Space.Groups.Contains(folder)) DrawChrome();
        }
        finally { folder.Fetching = false; }

        bool StillHere() => !closed && Prefs.PinFolders && Prefs.ShowsPinRows && Feed.Address(folder.FeedUrl) == url &&
            SpaceRows.Any(space => space.Groups.Contains(folder));
    }

    internal void CreatePinFolder(TabGroup? parent = null)
    {
        if (PrivateWindow) return;
        if (browser.NewPinFolder("New Folder", parent?.Id) is { } folder) NameNewPinFolder(folder);
    }

    private void NameNewPinFolder(TabGroup folder)
    {
        var space = browser.Space;
        var ancestors = PinTree.Ancestors(space, folder.Id).ToHashSet();
        foreach (var group in space.Groups.Where(group => ancestors.Contains(group.Id))) group.Collapsed = false;
        namingSection = folder;
        FolderChanged();
        if (shortcutRows.ContainsKey(folder.Id)) return;
        namingSection = null;

        // A window can create a folder from Settings even when it has no pinned rows on screen.
        var card = new StackPanel();
        var field = Design.Entry("Folder name", folder.Name);
        AutomationProperties.SetAutomationId(field, "PinFolderName");
        field.Margin = new Thickness(0, 0, 0, 8);
        card.Children.Add(field);
        card.Children.Add(Design.ActionPill("Done", "Save folder name", () => Finish(true), filled: true));
        card.Unloaded += (_, _) => { if (nameEditor == field) nameEditor = null; };
        field.PreviewKeyDown += (_, args) =>
        {
            if (args.Key is not (Key.Enter or Key.Escape)) return;
            args.Handled = true;
            Finish(args.Key == Key.Enter);
        };
        ShowCard(card, width: 220, padding: 12);
        nameEditor = field;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (nameEditor != field || !field.IsVisible) return;
            field.Focus();
            field.SelectAll();
        });

        void Finish(bool commit)
        {
            if (nameEditor != field) return;
            if (commit && browser.Space == space && SaveSectionName(folder, field.Text)) app.Dirty();
            nameEditor = null;
            DismissOverlay();
            ActivePage?.FocusPage();
        }
    }

    private void FolderChanged()
    {
        Draw();
        app.Dirty();
    }

    private double FolderMarkSize => Prefs.RoomyTabs ? 17 : 15;
    private double FolderTitleSize => Prefs.RoomyTabs ? 14 : 12.5;

    private void StyleFolderHeading(Button heading, TextBlock label, FrameworkElement mark, bool arc, bool tinted = false)
    {
        label.FontWeight = FontWeights.Medium;
        Design.Use(label, TextBlock.ForegroundProperty, Prefs.HighContrastTabs || arc ? "Ink" : "Muted");
        if (!arc || Prefs.HighContrastTabs || SystemParameters.HighContrast) return;
        heading.MouseEnter += (_, _) => UpdateOpacity();
        heading.MouseLeave += (_, _) => UpdateOpacity();
        heading.IsKeyboardFocusWithinChanged += (_, _) => UpdateOpacity();
        UpdateOpacity();

        void UpdateOpacity()
        {
            label.Opacity = heading.IsMouseOver || heading.IsKeyboardFocusWithin ? .92 : .76;
            if (!tinted) mark.Opacity = label.Opacity;
        }
    }

    private FrameworkElement SectionDisclosure(bool collapsed, bool animate, bool folder = true, bool compact = false)
    {
        var arrow = Symbols.Draw("chevron.down", Prefs.HighContrastTabs ? "Ink" : "Muted",
            compact ? 6.5 : folder ? 10 : 9);
        var rotation = new RotateTransform(collapsed ? -90 : 0);
        arrow.RenderTransform = rotation;
        arrow.RenderTransformOrigin = new Point(.5, .5);
        arrow.IsHitTestVisible = false;
        AutomationProperties.SetAutomationId(arrow, "SectionDisclosure");
        arrow.Margin = compact ? new Thickness(2, 0, 0, 0) : folder ? new Thickness(0, 0, 6, 0) : new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(arrow, !compact && folder ? Dock.Left : Dock.Right);
        if (animate && Design.MotionAllowed) arrow.Loaded += AnimateDisclosure;
        return arrow;

        void AnimateDisclosure(object sender, RoutedEventArgs args)
        {
            arrow.Loaded -= AnimateDisclosure;
            rotation.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(collapsed ? 0 : -90,
                rotation.Angle, TimeSpan.FromMilliseconds(150))
            {
                FillBehavior = FillBehavior.Stop,
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            });
        }
    }

    // Keep the glyph on the same axis as favicons. The disclosure fits in
    // the left gutter without moving the folder as it opens and closes.
    private Grid CompactFolderMark(bool collapsed, bool animate, bool live = false, int? colour = null)
    {
        var tile = new Grid { Width = Metrics.iconTile, Height = Metrics.iconTile };
        var arrow = SectionDisclosure(collapsed, animate, compact: true);
        arrow.Margin = new Thickness(0);
        arrow.HorizontalAlignment = HorizontalAlignment.Left;
        tile.Children.Add(arrow);
        tile.Children.Add(DrawFolderMark(collapsed, false, live, colour));
        return tile;
    }

    private Button MakeSectionHeading(TabGroup group, int depth, bool horizontal, bool compact, Tab? member)
    {
        var folder = group.PinFolder;
        var arc = folder && !horizontal && !compact && ArcColumn;
        var toggled = ReferenceEquals(animatingSection, group);
        var mark = FolderMarkSize;
        var titleSize = compact ? 9.5 : folder ? FolderTitleSize : 12.5;
        var title = new Grid();
        var line = new DockPanel();
        var surface = new Grid();
        var label = Design.Text("", "Muted", titleSize);
        var kind = folder ? "Folder" : "Group";
        label.FontWeight = FontWeights.Medium;
        title.Children.Add(label);
        surface.Children.Add(line);
        var compactFolder = compact && folder;
        var heading = Design.Button(surface, group.Name, () => { }, compact && !folder ? "Tile" : null);
        heading.Tag = new CornerRadius(compact && !folder ? 6 : arc ? 10 : 9);
        if (!SystemParameters.HighContrast && group.FolderColour is > 0 &&
            ParseColor(SpacePalette.Colour(group.FolderColour.Value)) is { } tint)
            heading.Background = new SolidColorBrush(tint) { Opacity = Design.IsDark(Prefs.Look) ? .11 : .07 };
        heading.Height = compact ? folder ? Metrics.iconTile : 18 : horizontal ? 28 : !folder ? 24 : SidebarRowHeight;
        if (compactFolder) heading.Width = Metrics.iconTile;
        heading.MinHeight = 0;
        heading.Margin = horizontal ? new Thickness(0, 0, SectionRowGap, 0) : new Thickness(0, 0, 0, SectionRowGap);
        heading.Padding = compact ? new Thickness(0) : new Thickness(folder && !horizontal ? 10 : 9, 0, 9, 0);
        heading.HorizontalContentAlignment = compact ? HorizontalAlignment.Center : HorizontalAlignment.Stretch;
        if (folder && !horizontal && !compact)
            line.Margin = new Thickness(depth * PinFolderIndent, 0, 0, 0);

        var showArrow = !compactFolder && (compact || !horizontal && (!folder || !arc));
        var hoverArrow = showArrow && !compact && !folder;
        var arrow = showArrow ? SectionDisclosure(group.Collapsed, toggled, folder, compact) : null;
        if (arrow != null) line.Children.Add(arrow);

        if (compactFolder)
        {
            line.Children.Add(CompactFolderMark(group.Collapsed, toggled, group.IsLive, group.FolderColour));
            label.Visibility = Visibility.Collapsed;
        }
        else if (folder)
        {
            var markIcon = DrawFolderMark(group.Collapsed, arc, group.IsLive, group.FolderColour);
            StyleFolderHeading(heading, label, markIcon, arc, group.FolderColour is > 0);
            var cell = new Grid { Width = mark, Margin = new Thickness(0, 0, arc ? 10 : 8, 0) };
            cell.Children.Add(markIcon);
            line.Children.Add(cell);
            if (arc) AddFolderGuides(surface, depth, mark);
        }
        line.Children.Add(title);
        if (compact) label.FontWeight = FontWeights.SemiBold;

        heading.Click += (_, args) => { if (args.OriginalSource == heading) Fold(); };
        heading.PreviewMouseDoubleClick += (_, args) =>
        {
            if (args.ChangedButton != MouseButton.Left || nameEditor?.IsKeyboardFocusWithin == true) return;
            args.Handled = true;
            // The first click already rebuilt this row. Restore its original state before editing.
            if (toggled)
            {
                namingSection = group;
                Fold();
            }
            else Rename();
        };
        heading.PreviewKeyDown += (_, args) =>
        {
            if (Keyboard.Modifiers != ModifierKeys.None ||
                (nameEditor != null && (args.OriginalSource == nameEditor || nameEditor.IsKeyboardFocusWithin))) return;
            switch (args.Key)
            {
                case Key.F2: Rename(); break;
                case Key.Enter: Fold(); break;
                case Key.Left when !group.Collapsed: Fold(); break;
                case Key.Right when group.Collapsed: Fold(); break;
                default: return;
            }
            args.Handled = true;
        };
        if (!folder)
        {
            heading.MouseEnter += (_, _) => UpdateInk();
            heading.MouseLeave += (_, _) => UpdateInk();
            heading.IsKeyboardFocusWithinChanged += (_, _) => UpdateInk();
        }
        heading.ContextMenu = new ContextMenu();
        heading.ContextMenuOpening += (_, args) =>
        {
            args.Handled = true;
            Design.ShowMenu(heading, folder ? FolderMenu(group, Rename, Fold) : GroupMenu(group, member, Rename, Fold));
        };

        UpdateName();
        UpdateInk();
        AttachFolderPeek(heading, group);
        if (folder) FolderDrag(heading, group);
        if (toggled && restoreSectionFocus)
            heading.Loaded += (_, _) => { if (IsActive) heading.Focus(); };
        if (ReferenceEquals(namingSection, group))
            heading.Loaded += (_, _) =>
            {
                if (!ReferenceEquals(namingSection, group) || !heading.IsVisible) return;
                namingSection = null;
                heading.BringIntoView();
                Rename();
            };
        return heading;

        void Fold()
        {
            if (closed || !heading.IsLoaded || !browser.Space.Groups.Contains(group) ||
                nameEditor?.IsKeyboardFocusWithin == true) return;
            HideHoverCards();
            group.Collapsed = !group.Collapsed;
            animatingSection = group;
            restoreSectionFocus = heading.IsKeyboardFocusWithin;
            try { DrawChrome(); }
            finally { animatingSection = null; restoreSectionFocus = false; }
            app.Dirty();
        }

        void Rename()
        {
            if (closed || !heading.IsLoaded || nameEditor is not null || !browser.Space.Groups.Contains(group)) return;
            HideHoverCards();
            EditSectionName(heading, title, group, compact, horizontal, kind, titleSize, UpdateName, UpdateInk);
        }

        void UpdateName()
        {
            label.Text = compact && !folder ? group.Name.Length == 0 ? "•" : StringInfo.GetNextTextElement(group.Name).ToUpperInvariant() : group.Name;
            AutomationProperties.SetName(heading, group.Name);
            AutomationProperties.SetItemStatus(heading, (group.Collapsed ? "Collapsed " : "Expanded ") + kind.ToLowerInvariant());
            AutomationProperties.SetHelpText(heading, "Press F2 to rename.");
            AutomationProperties.SetAutomationId(heading, "SectionHeading-" + group.Id);
            if (folder && group.IsLive)
            {
                var tip = group.FeedFailed ? "Couldn’t refresh" : Feed.Address(group.FeedUrl)?.Host ?? group.FeedUrl;
                heading.ToolTip = !compact ? tip : group.Name + (group.Collapsed ? " — folded" : " — " + tip);
            }
            else if (heading.ToolTip != null)
                heading.ToolTip = compact && group.Collapsed ? group.Name + " — folded" : group.Name;
        }

        void UpdateInk()
        {
            if (folder) return;
            var highlighted = heading.IsMouseOver || heading.IsKeyboardFocusWithin;
            var editing = nameEditor is not null && title.Children.Contains(nameEditor);
            var ink = Prefs.HighContrastTabs || compact && highlighted;
            Design.Use(label, TextBlock.ForegroundProperty, ink ? "Ink" : "Muted");
            if (arrow != null && hoverArrow) arrow.Visibility = editing || !highlighted ? Visibility.Hidden : Visibility.Visible;
        }
    }

    private void EditSectionName(Button heading, Grid title, TabGroup group, bool compact, bool horizontal,
        string kind, double titleSize, Action updateName, Action updateInk)
    {
        var field = Design.Entry(kind + " name", group.Name);
        if (group.PinFolder) AutomationProperties.SetAutomationId(field, "PinFolderName");
        field.FontSize = compact ? group.PinFolder && Prefs.RoomyTabs ? 14 : 12.5 : titleSize;
        field.FontWeight = FontWeights.Medium;
        field.MinHeight = 0;
        field.Padding = new Thickness(0);
        field.BorderThickness = new Thickness(0);
        field.Background = Brushes.Transparent;
        nameEditor = field;
        Popup? popup = null;
        var label = title.Children[0];
        field.PreviewKeyDown += (_, args) =>
        {
            if (args.Key is not (Key.Enter or Key.Escape)) return;
            args.Handled = true;
            Finish(args.Key == Key.Enter, focusHeading: true);
        };
        field.Loaded += (_, _) =>
        {
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                if (field != nameEditor || !field.IsLoaded) return;
                field.Focus();
                field.SelectAll();
            });
        };
        heading.Unloaded += OnHeadingUnloaded;

        if (compact)
        {
            var panel = new Border { Child = field, Padding = new Thickness(10), Width = 180, CornerRadius = new(8), BorderThickness = new(1) };
            Design.Use(panel, Border.BackgroundProperty, "Ground");
            Design.Use(panel, Border.BorderBrushProperty, "Hairline");
            popup = new Popup
            {
                Child = panel, PlacementTarget = heading, StaysOpen = false, AllowsTransparency = true,
                Placement = Prefs.SidebarOnRight ? PlacementMode.Left : PlacementMode.Right
            };
            popup.Closed += (_, _) => Finish(true);
            title.Children.Add(popup);
            popup.IsOpen = true;
        }
        else
        {
            if (horizontal) field.MinWidth = Math.Max(60, title.ActualWidth);
            label.Visibility = Visibility.Collapsed;
            title.Children.Add(field);
            field.LostKeyboardFocus += (_, _) => Finish(true);
        }
        updateInk();

        void OnHeadingUnloaded(object sender, RoutedEventArgs args) => Finish(false);

        void Finish(bool commit, bool focusHeading = false)
        {
            if (nameEditor != field) return;
            nameEditor = null;
            heading.Unloaded -= OnHeadingUnloaded;
            if (commit && SaveSectionName(group, field.Text))
            {
                updateName();
                app.Dirty();
            }
            if (popup is null)
            {
                title.Children.Remove(field);
                label.Visibility = Visibility.Visible;
            }
            else
            {
                popup.IsOpen = false;
                title.Children.Remove(popup);
            }
            updateInk();
            if (focusHeading && heading.IsLoaded) heading.Focus();
        }
    }

    private bool SaveSectionName(TabGroup group, string text)
    {
        var name = text.Trim();
        if (name.Length == 0 || !browser.Space.Groups.Contains(group)) return false;
        if (group.PinFolder && StringInfo.ParseCombiningCharacters(name) is { Length: > 200 } letters)
            name = name[..letters[200]];
        if (name == group.Name) return false;
        group.Name = name;
        return true;
    }

    private static readonly Geometry OpenFolderMark = Geometry.Parse("M.9,3.1 Q.9,2.1 1.9,2.1 H4.35 L5.55,3.05 H10.1 Q11.1,3.05 11.1,4.05 V8.7 Q11.1,9.7 10.1,9.7 H1.9 Q.9,9.7 .9,8.7 Z");
    private static readonly Geometry FeedFolderMark = Geometry.Parse("M2,9.5 A1,1 0 1 1 4,9.5 A1,1 0 1 1 2,9.5 M2,6 A4,4 0 0 1 6,10 M2,2 A8,8 0 0 1 10,10");

    private FrameworkElement DrawFolderMark(bool collapsed, bool arc, bool live = false, int? colour = null)
    {
        var size = FolderMarkSize * (arc ? .85 : collapsed && !live ? 1 : .8);
        var tint = colour is > 0 && !SystemParameters.HighContrast ?
            ParseColor(SpacePalette.Colour(colour.Value)) : null;
        var brush = tint.HasValue ? "SectionMark" : Prefs.HighContrastTabs || ArcColumn ? "Ink" : "Muted";

        FrameworkElement icon;
        if (live || !collapsed)
        {
            var shape = new System.Windows.Shapes.Path
            {
                Data = live ? FeedFolderMark : OpenFolderMark, Stretch = Stretch.Uniform,
                Width = size, Height = size, HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false,
                StrokeThickness = 1.2, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
            };
            Design.Use(shape, live ? Shape.StrokeProperty : Shape.FillProperty, brush);
            icon = shape;
        }
        else icon = Symbols.Draw("folder", brush, size);
        AutomationProperties.SetAutomationId(icon, "FolderMark");
        if (tint is { } color) icon.Resources[brush] = new SolidColorBrush(color);
        return icon;
    }

    private static void AddFolderGuides(Grid surface, int depth, double mark, double leading = 0)
    {
        for (var level = 0; level < depth; level++)
        {
            var guide = new Border { Width = 1, Margin = new Thickness(leading + mark / 2 + level * PinFolderIndent, 0, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Left, Opacity = .7, IsHitTestVisible = false };
            AutomationProperties.SetAutomationId(guide, "PinFolderGuide");
            Design.Use(guide, Border.BackgroundProperty, "Hairline");
            surface.Children.Insert(0, guide);
        }
    }

    private Grid ArcFolderRow(FrameworkElement row, int depth)
    {
        var wrap = new Grid { Margin = new Thickness(0, 0, 0, row.Margin.Bottom), Children = { row } };
        row.Margin = new Thickness(depth * PinFolderIndent, 0, 0, 0);
        AddFolderGuides(wrap, depth, Prefs.RoomyTabs ? 18 : 16, leading: 10);
        return wrap;
    }

    private Button MakeFeedFolderRow(FeedItem post, Uri link, int depth, bool horizontal, bool compact)
    {
        var icon = Symbols.Draw("doc", "Ink", compact ? 11 : 10);
        FrameworkElement content = icon;
        if (!compact)
        {
            var line = new DockPanel { Margin = new Thickness(horizontal ? 0 : depth * PinFolderIndent, 0, 0, 0) };
            line.Children.Add(new Grid { Width = 15, Margin = new Thickness(0, 0, ArcColumn ? 10 : 8, 0), Children = { icon } });
            line.Children.Add(Design.Text(post.Title, "Ink", Prefs.RoomyTabs ? 14 : 12.5));
            var surface = new Grid { Children = { line } };
            if (!horizontal && ArcColumn) AddFolderGuides(surface, depth, Prefs.RoomyTabs ? 17 : 15);
            content = surface;
        }
        var row = Design.Button(content, post.Title, () => OpenTab(link.AbsoluteUri));
        row.ToolTip = compact ? post.Title : link.AbsoluteUri;
        row.Tag = new CornerRadius(ArcColumn ? 10 : 9);
        row.MinHeight = 0;
        row.Height = compact ? Metrics.iconTile : horizontal ? 28 : Prefs.RoomyTabs ? 36 : 28;
        row.Margin = horizontal ? new Thickness(0, 0, SectionRowGap, 0) : new Thickness(0, 0, 0, SectionRowGap);
        row.Padding = compact ? new Thickness(0) : new Thickness(9, 0, 9, 0);
        row.HorizontalContentAlignment = compact ? HorizontalAlignment.Center : HorizontalAlignment.Stretch;
        return row;
    }

    private ContextMenu GroupMenu(TabGroup group, Tab? member, Action rename, Action fold)
    {
        var menu = Design.Menu([
            ("Rename Group", rename),
            (group.Collapsed ? "Expand Group" : "Collapse Group", fold)
        ]);
        menu.Items.Add(SectionColors(group));
        if (SpaceMoveMenu("Move Group to Space", new SpreadDrag(browser.Space, Group: group)) is { } spaces)
            menu.Items.Add(spaces);
        menu.Items.Add(new Separator());
        menu.Items.Add(SectionMenuItem("Ungroup Tabs", () => { PinTree.Remove(browser.Space, group); FolderChanged(); }));
        menu.Items.Add(SectionMenuItem("Close Group", () => { if (member != null) CloseSet(TabCloseAction.Group, member); }));
        return menu;
    }

    private void CreateFolderWithPinRows(Tab[] tabs)
    {
        if (browser.MakeFolderWithPinRows(tabs, "New Folder") &&
            browser.Space.Groups.Find(group => group.Id == tabs[0].GroupId) is { } folder)
            NameNewPinFolder(folder);
    }

    private MenuItem? PinRowFolderMenu(Tab[] tabs)
    {
        var menu = new MenuItem { Header = "Move to Folder" };
        var folders = browser.Space.Groups.Where(group => group.PinFolder && !group.IsLive).ToLookup(group => group.ParentId);
        AddFolders(null, 0);
        if (tabs.Any(tab => tab.GroupId != null))
        {
            if (menu.HasItems) menu.Items.Add(new Separator());
            menu.Items.Add(SectionMenuItem("Remove from Folder", () => Move(null)));
        }
        return menu.HasItems ? menu : null;

        void AddFolders(Guid? parent, int depth)
        {
            if (depth >= PinTree.MaxDepth) return;
            foreach (var folder in folders[parent])
            {
                var entry = SectionMenuItem(folder.Name, () => Move(folder));
                entry.IsEnabled = tabs.Any(tab => tab.GroupId != folder.Id);
                entry.Margin = new Thickness(depth * 10, 0, 0, 0);
                menu.Items.Add(entry);
                AddFolders(folder.Id, depth + 1);
            }
        }

        void Move(TabGroup? folder)
        {
            if (browser.FilePinRows(tabs, folder)) FolderChanged();
        }
    }

    private ContextMenu FolderMenu(TabGroup folder, Action rename, Action fold)
    {
        var space = browser.Space;
        var menu = Design.Menu([
            ("Rename Folder", rename),
            (folder.Collapsed ? "Expand Folder" : "Collapse Folder", fold)
        ]);
        menu.Items.Add(SectionColors(folder));
        if (folder.IsLive) menu.Items.Add(SectionMenuItem("Refresh", () => _ = RefreshFeed(folder)));
        else if (PinTree.CanMake(space, folder.Id))
        {
            menu.Items.Add(SectionMenuItem("New Folder Inside", () => CreatePinFolder(folder)));
            menu.Items.Add(SectionMenuItem("New Live Folder Inside…", () => AskForFeed(folder)));
        }
        var move = new MenuItem { Header = "Move Folder To" };
        move.Items.Add(SectionMenuItem("Top of Pinned Rows", () => Move(null)));
        foreach (var parent in space.Groups.Where(group => group.PinFolder && PinTree.CanMove(space, folder.Id, group.Id)))
        {
            var entry = SectionMenuItem(parent.Name, () => Move(parent.Id));
            entry.IsChecked = parent.Id == folder.ParentId;
            entry.Margin = new Thickness((PinTree.Depth(space, parent.Id) - 1) * 10, 0, 0, 0);
            move.Items.Add(entry);
        }
        menu.Items.Add(move);
        var spaces = new MenuItem { Header = "Move Folder to Space" };
        foreach (var destination in SpaceRows.Where(item => item != space && item.SharesStore(space)))
            spaces.Items.Add(SectionMenuItem(destination.Name, () =>
            {
                if (browser.MovePinFolder(folder, destination)) FolderChanged();
                else Status("Separate split pages before moving this folder.");
            }));
        if (spaces.HasItems) menu.Items.Add(spaces);
        menu.Items.Add(new Separator());
        menu.Items.Add(SectionMenuItem("Delete Folder", () => { PinTree.Remove(space, folder); FolderChanged(); }));
        if (browser.FolderPins(folder).Count > 0)
            menu.Items.Add(SectionMenuItem("Delete Folder and Pins", () => DeleteFolderAndPins(folder)));
        return menu;

        void Move(Guid? parent)
        {
            if (PinTree.Move(space, folder.Id, parent)) FolderChanged();
        }
    }

    private MenuItem SectionColors(TabGroup group)
    {
        var colors = new MenuItem { Header = "Color" };
        foreach (var (name, index) in SpacePalette.Names.Select((name, index) => (name, index)))
        {
            var item = SectionMenuItem(name, () => { group.FolderColour = index == 0 ? null : index; FolderChanged(); });
            item.IsChecked = (group.FolderColour ?? 0) == index;
            if (ParseColor(SpacePalette.Colour(index)) is { } color)
                item.Icon = new Border { Background = new SolidColorBrush(color), Width = 12, Height = 12, CornerRadius = new(6) };
            colors.Items.Add(item);
        }
        return colors;
    }

    private static MenuItem SectionMenuItem(string title, Action run)
    {
        var item = new MenuItem { Header = title };
        item.Click += (_, _) => run();
        return item;
    }

    private void DeleteFolderAndPins(TabGroup folder)
    {
        var ids = PinTree.Subtree(browser.Space, folder.Id);
        var doomed = browser.FolderPins(folder).OrderBy(tab => tab == Active).ToArray();
        if (!doomed.All(CanCloseDocument)) return;
        browser.Space.Groups.RemoveAll(item => ids.Contains(item.Id));
        browser.CloseTogether(() =>
        {
            foreach (var tab in doomed)
                if (browser.Space.Tabs.Contains(tab)) CloseTab(tab, single: true, deletePin: true);
        });
        FolderChanged();
    }

    private void FolderDrag(Button heading, TabGroup folder)
    {
        var start = new Point();
        heading.PreviewMouseLeftButtonDown += (_, args) => start = args.GetPosition(heading);
        heading.PreviewMouseMove += (_, args) =>
        {
            if (nameEditor?.IsKeyboardFocusWithin == true || args.LeftButton != MouseButtonState.Pressed || !heading.IsMouseCaptured) return;
            var delta = args.GetPosition(heading) - start;
            if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            HideHoverCards();
            try { DragDrop.DoDragDrop(heading, new DataObject(PinFolderFormat, folder.Id.ToString()), DragDropEffects.Move); }
            finally
            {
                if (heading.IsMouseCaptured) heading.ReleaseMouseCapture();
            }
        };
        heading.PreviewDrop += (_, args) =>
        {
            if (DraggedFolder(args) is not { } carry) return;
            args.Handled = true;
            if (carry == folder) return;
            var before = folder.IsLive || args.GetPosition(heading).Y < heading.ActualHeight / 3;
            if (PinTree.Move(browser.Space, carry.Id, before ? folder.ParentId : folder.Id, before ? folder.Id : null))
                FolderChanged();
        };
    }

    private TabGroup? DraggedFolder(DragEventArgs args) =>
        args.Data.GetDataPresent(PinFolderFormat) && Guid.TryParse(args.Data.GetData(PinFolderFormat) as string, out var id)
            ? browser.Space.Groups.Find(group => group.PinFolder && group.Id == id) : null;
}
