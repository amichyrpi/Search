using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal sealed partial class BrowserWindow
{
    private const double BookmarkButtonSize = 22;
    private const double BookmarkTreeGutter = 16;

    private sealed record BookmarkDisclosure(string Path, bool Open, double From, FrameworkElement[] Outgoing,
        bool Sidebar = false);

    private static FrameworkElement BookmarkChevron(bool open, double? from)
    {
        var arrow = Symbols.Draw("chevron.right", "Faint", 8);
        var angle = open ? 90 : 0;
        var turning = new RotateTransform(angle);
        arrow.RenderTransformOrigin = new Point(.5, .5);
        arrow.RenderTransform = turning;
        if (from is { } progress)
            turning.BeginAnimation(RotateTransform.AngleProperty, Design.Settle(90 * progress, angle));
        return arrow;
    }

    private static FrameworkElement[] BookmarkFolderRows(Panel list, string path, bool sidebar = false) =>
        list.Children.OfType<FrameworkElement>().Where(row => sidebar
            ? SidebarRowIsInFolder(row, path)
            : row.Tag is string parent && (parent == path || parent.StartsWith(path + " / ", StringComparison.Ordinal))).ToArray();

    private static bool SidebarRowIsInFolder(FrameworkElement row, string path)
    {
        static bool DescendsFrom(BookmarkNode? node, string parent) => node != null &&
            node.Path.StartsWith(parent + " / ", StringComparison.Ordinal);
        if (row.DataContext is BookmarkNode node) return DescendsFrom(node, path);
        return row is WrapPanel tiles && tiles.Children.OfType<FrameworkElement>()
            .Any(tile => tile.DataContext is BookmarkNode child && DescendsFrom(child, path));
    }

    private static BookmarkDisclosure ChangeBookmarkDisclosure(StackPanel list, string path, bool open, bool sidebar = false)
    {
        var previous = list.Children.OfType<BookmarkReveal>().FirstOrDefault(row => Equals(row.Tag, path));
        var from = previous == null ? open ? 0d : 1d : Math.Clamp(previous.Progress, 0, 1);
        if (open || !Design.MotionAllowed) return new(path, open, from, [], sidebar);
        if (previous?.Child is StackPanel children)
        {
            var outgoing = children.Children.OfType<FrameworkElement>().ToArray();
            children.Children.Clear();
            return new(path, open, from, outgoing, sidebar);
        }
        return new(path, open, from, BookmarkFolderRows(list, path, sidebar), sidebar);
    }

    private static void AnimateBookmarkDisclosure(StackPanel list, BookmarkDisclosure disclosure)
    {
        var destination = disclosure.Open ? 1d : 0d;
        if (Design.Settle(disclosure.From, destination, glide: disclosure.Sidebar) is not { } animation) return;
        var rows = disclosure.Open ? BookmarkFolderRows(list, disclosure.Path, disclosure.Sidebar) : disclosure.Outgoing;
        if (rows.Length == 0) return;
        var index = disclosure.Open ? list.Children.IndexOf(rows[0]) :
            list.Children.OfType<FrameworkElement>().Select((row, position) => (row, position))
                .Where(pair => pair.row.DataContext is BookmarkNode { IsFolder: true } folder && folder.Path == disclosure.Path)
                .Select(pair => pair.position + 1).DefaultIfEmpty(-1).First();
        if (index < 0) return;
        var children = new StackPanel();
        var reveal = new BookmarkReveal
        {
            Child = children, Tag = disclosure.Path, ClipToBounds = true,
            IsEnabled = disclosure.Open, IsHitTestVisible = disclosure.Open,
            Progress = destination
        };
        foreach (var row in rows)
        {
            if (disclosure.Open) list.Children.Remove(row);
            children.Children.Add(row);
        }
        list.Children.Insert(index, reveal);
        animation.Completed += (_, _) =>
        {
            var position = list.Children.IndexOf(reveal);
            if (position < 0) return;
            var focused = reveal.IsKeyboardFocusWithin ? Keyboard.FocusedElement : null;
            list.Children.RemoveAt(position);
            children.Children.Clear();
            if (disclosure.Open)
                foreach (var row in rows) list.Children.Insert(position++, row);
            if (focused is DependencyObject element && list.IsAncestorOf(element)) Keyboard.Focus(focused);
        };
        reveal.BeginAnimation(BookmarkReveal.ProgressProperty, animation);
    }

    private sealed class BookmarkReveal : Decorator
    {
        internal static readonly DependencyProperty ProgressProperty = DependencyProperty.Register(
            nameof(Progress), typeof(double), typeof(BookmarkReveal),
            new FrameworkPropertyMetadata(1d, FrameworkPropertyMetadataOptions.AffectsMeasure));

        internal double Progress
        {
            get => (double)GetValue(ProgressProperty);
            set => SetValue(ProgressProperty, value);
        }

        protected override Size MeasureOverride(Size constraint)
        {
            var measured = base.MeasureOverride(new Size(constraint.Width, double.PositiveInfinity));
            return new Size(measured.Width, measured.Height * Math.Clamp(Progress, 0, 1));
        }

        protected override Size ArrangeOverride(Size size)
        {
            Child?.Arrange(new Rect(0, 0, size.Width, Child.DesiredSize.Height));
            return size;
        }
    }

    private FrameworkElement MakeBookmarksBar()
    {
        var roots = Library.BookmarkTree();
        var bar = new Grid { Height = BookmarksBar.height, ClipToBounds = true, Background = Brushes.Transparent };
        AutomationProperties.SetName(bar, "Bookmarks bar");
        if (!PageIsCard)
        {
            var rule = Design.Line();
            rule.VerticalAlignment = VerticalAlignment.Bottom;
            rule.IsHitTestVisible = false;
            bar.Children.Add(rule);
        }
        var line = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(BookmarksBar.air, 0, 0, 0)
        };
        bar.Children.Add(line);
        bar.ContextMenu = BookmarkBarMenu();
        var widths = new List<double>();
        var buttons = new List<Button>();
        var shown = 0;
        var doubleChevron = new Grid { Width = 12, Height = 10, IsHitTestVisible = false };
        AddChevron(HorizontalAlignment.Left);
        AddChevron(HorizontalAlignment.Right);
        void AddChevron(HorizontalAlignment edge)
        {
            var chevron = Symbols.Draw("chevron.right", size: 9);
            chevron.HorizontalAlignment = edge;
            doubleChevron.Children.Add(chevron);
        }
        Button? more = null;
        ContextMenu? overflow = null;
        more = Design.Button(doubleChevron, "More bookmarks", () =>
        {
            overflow = BookmarkMenu(roots.Skip(shown));
            AutomationProperties.SetName(overflow, "More bookmarks");
            ShowBookmarkMenu(more!, overflow);
        });
        more.Width = BookmarkButtonSize;
        more.Height = BookmarkButtonSize;
        more.MinHeight = 0;
        more.Tag = new CornerRadius(6);
        more.Padding = new Thickness(0);
        more.HorizontalAlignment = HorizontalAlignment.Right;
        more.VerticalAlignment = VerticalAlignment.Center;
        more.Margin = new Thickness(0, 0, BookmarksBar.air - 4, 0);
        more.Visibility = Visibility.Collapsed;
        bar.Children.Add(more);
        bar.SizeChanged += (_, args) =>
        {
            if (!args.WidthChanged || bar.ActualWidth <= 0) return;
            var used = widths.Sum() + BookmarksBar.gap * Math.Max(0, widths.Count - 1);
            var room = bar.ActualWidth - 2 * BookmarksBar.air;
            // Once the measured prefix exceeds the room, no later bookmark can be visible.
            while (buttons.Count < roots.Count && (buttons.Count == 0 || used <= room))
            {
                var button = BookmarkButton(roots[buttons.Count], side: false);
                button.Measure(new Size(double.PositiveInfinity, BookmarksBar.height));
                var width = button.DesiredSize.Width;
                widths.Add(width);
                used += width + (buttons.Count == 0 ? 0 : BookmarksBar.gap);
                if (buttons.Count != 0) button.Margin = new Thickness(BookmarksBar.gap, 0, 0, 0);
                buttons.Add(button);
            }
            var count = (int)BookmarksBar.fit(widths, bar.ActualWidth);
            var overflowFocused = more.IsKeyboardFocused || overflow is { IsOpen: true };
            var clippedFocus = buttons.Skip(count).Take(Math.Max(0, shown - count)).Any(button => button.IsKeyboardFocused);
            if (count != shown && overflow is { IsOpen: true }) overflow.IsOpen = false;
            if (clippedFocus)
            {
                more.Visibility = Visibility.Visible;
                more.Focus();
            }
            var previous = shown;
            while (line.Children.Count > count) line.Children.RemoveAt(line.Children.Count - 1);
            while (line.Children.Count < count) line.Children.Add(buttons[line.Children.Count]);
            shown = count;
            if (overflowFocused && count == roots.Count && count > 0) buttons[Math.Min(previous, count - 1)].Focus();
            more.Visibility = count < roots.Count ? Visibility.Visible : Visibility.Collapsed;
        };
        return bar;
    }

    private ContextMenu BookmarkBarMenu()
    {
        var menu = Design.Menu([
            ("New folder…", () => NewBookmarkFolder()),
            ("", null),
            ("Show icons only", () => { Prefs.BookmarksIconsOnly = !Prefs.BookmarksIconsOnly; app.PreferencesChanged(); }),
            ("Show bookmarks…", () => ShowLibrary(LibraryPage.Bookmarks)),
            ("Hide bookmarks bar", () => ExecuteCommand("bookmarks.bar"))
        ]);
        var iconsOnly = (MenuItem)menu.Items[2];
        iconsOnly.IsCheckable = true;
        iconsOnly.IsChecked = Prefs.BookmarksIconsOnly;
        return menu;
    }

    private FrameworkElement? AddSideBookmarks(StackPanel list)
    {
        var roots = Library.BookmarkTree();
        if (roots.Count == 0) return null;
        var compact = icons || OpeningIcons;
        var panel = new StackPanel { ContextMenu = BookmarkBarMenu(), ClipToBounds = true };
        var folders = new Dictionary<string, Button>(StringComparer.Ordinal);
        AutomationProperties.SetName(panel, "Sidebar bookmarks");
        void Rows(IReadOnlyList<BookmarkNode> nodes, int depth, BookmarkNode? toggled = null)
        {
            WrapPanel? tiles = null;
            foreach (var node in nodes)
            {
                var tile = !compact && Prefs.BookmarksIconsOnly && !node.IsFolder;
                var button = BookmarkButton(node, side: true, tile: tile, toggleFolder: () => Toggle(node),
                    animate: ReferenceEquals(node, toggled));
                button.DataContext = node;
                if (tile)
                {
                    if (tiles == null)
                    {
                        // The child margins are gaps between tiles. Allow the last margin
                        // to extend past the run so it does not count towards fitting or height.
                        tiles = new WrapPanel { Margin = new Thickness(Indent(BookmarkTreeGutter), BeforeRow(),
                            -SectionRowGap, -SectionRowGap) };
                        panel.Children.Add(tiles);
                    }
                    button.Margin = new Thickness(0, 0, SectionRowGap, SectionRowGap);
                    tiles.Children.Add(button);
                }
                else
                {
                    tiles = null;
                    button.Margin = new Thickness(Indent(0), BeforeRow(), 0, 0);
                    panel.Children.Add(button);
                    if (node.IsFolder) folders[node.Path] = button;
                    if (node.IsFolder && !compact && Library.SideExpandedBookmarkFolders.Contains(node.Path))
                        Rows(node.Children, depth + 1, toggled);
                }
            }
            double Indent(double gutter) => Math.Min(depth * PinFolderIndent + gutter, Math.Max(0, LiveColumnWidth - 92));
            double BeforeRow() => panel.Children.Count == 0 ? 0 : SectionRowGap;
        }
        void Toggle(BookmarkNode folder)
        {
            var focused = folders.GetValueOrDefault(folder.Path)?.IsKeyboardFocused == true;
            var open = Library.ToggleBookmarkFolder(folder.Path, sidebar: true);
            var disclosure = ChangeBookmarkDisclosure(panel, folder.Path, open, sidebar: true);
            panel.Children.Clear();
            folders.Clear();
            Rows(roots, 0, folder);
            AnimateBookmarkDisclosure(panel, disclosure);
            if (focused && folders.TryGetValue(folder.Path, out var button)) button.Focus();
            app.Dirty();
        }
        Rows(roots, 0);
        list.Children.Add(panel);
        var line = Design.Line();
        var inset = compact ? 8 : 10;
        line.Margin = new Thickness(inset, 6, inset, 6);
        AutomationProperties.SetAutomationId(line, "SidebarBookmarksDivider");
        list.Children.Add(line);
        return line;
    }

    private FrameworkElement BookmarkIcon(BookmarkNode node, bool inline = false, double size = 16)
    {
        if (node.Site is not { } site) return Symbols.Draw("folder", size: size - (inline ? 3 : 2));
        var first = site.Host.EnumerateRunes().First().ToString();
        var letter = Design.Text(first.ToUpperInvariant(), "Muted", size * .62);
        letter.HorizontalAlignment = HorizontalAlignment.Center;
        var badge = new Border { Width = size, Height = size, CornerRadius = new CornerRadius(size * .22), Child = letter };
        Design.Use(badge, Border.BackgroundProperty, "Tile");
        if (!Prefs.SiteIcons || PrivateWindow || !Uri.TryCreate(site.Url, UriKind.Absolute, out var url) ||
            url.Scheme is not ("http" or "https")) return badge;

        var profile = CurrentProfile;
        var library = Library;
        var origin = url.GetLeftPart(UriPartial.Authority);
        var mark = new Border { Width = size, Height = size };
        void Draw(ImageSource? icon) => mark.Child = icon == null ? badge : new Image { Source = icon };
        void Read() => Draw(app.TileIcons.Cached(profile, url, library) ?? web.Values.FirstOrDefault(page =>
            !page.Tab.Private && !page.IsPeek && page.Profile == profile && page.Source == url && page.Favicon != null)?.Favicon);
        void Arrived(string changedProfile, string changedOrigin)
        {
            if (profile == changedProfile && origin == changedOrigin) Read();
        }
        mark.Loaded += (_, _) => { app.TileIcons.Arrived += Arrived; Read(); };
        mark.Unloaded += (_, _) => app.TileIcons.Arrived -= Arrived;
        Read();
        return mark;
    }

    private Button BookmarkButton(BookmarkNode node, bool side, bool tile = false, Action? toggleFolder = null,
        bool animate = false)
    {
        var library = Library;
        var namedIcons = side && OpeningIcons;
        var inline = side && !icons && !namedIcons;
        var bare = side ? tile || icons : node.Site is { } site && (Prefs.BookmarksIconsOnly || site.Unnamed);
        var folder = inline && node.IsFolder;
        var expanded = folder && library.SideExpandedBookmarkFolders.Contains(node.Path);
        var arc = inline && ArcColumn;
        var row = new DockPanel { LastChildFill = !bare, VerticalAlignment = VerticalAlignment.Center, ClipToBounds = true };
        if (inline && !tile && !arc)
        {
            if (folder) row.Children.Add(SectionDisclosure(!expanded, animate));
            else row.Children.Add(new Border { Width = BookmarkTreeGutter });
        }
        var compactFolder = side && !inline && node.IsFolder;
        var image = compactFolder ? CompactFolderMark(true, false) : folder ? DrawFolderMark(!expanded, arc) :
            BookmarkIcon(node, inline, side ? (icons || namedIcons ? 16 : 15) : 13);
        var mark = new Border { Width = namedIcons ? Metrics.iconTile : side && !bare ? FolderMarkSize : image.Width, Child = image };
        image.HorizontalAlignment = HorizontalAlignment.Center;
        image.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(mark);
        if (!side && node.IsFolder)
        {
            var chevron = Symbols.Draw("chevron.down", "Faint", 8);
            chevron.Margin = new Thickness(6, 0, 0, 0);
            DockPanel.SetDock(chevron, Dock.Right);
            row.Children.Add(chevron);
        }
        var label = side && !tile && node.Site is { Unnamed: true } unnamed ? unnamed.Host : node.Label;
        Button? button = null;
        button = Design.Button(row, label, () =>
        {
            if (!BookmarkIsCurrent(library, node)) return;
            if (node.Site != null) PickBookmark(node.Site, sidebar: side);
            else if ((Keyboard.Modifiers & Ctrl) != 0) OpenFolder(node);
            else if (inline) toggleFolder?.Invoke();
            else
            {
                var menu = BookmarkMenu(node.Children, node, sidebar: side);
                if (compactFolder)
                {
                    // In the icon rail only the menu expands. Leave the full
                    // column's inline disclosure preference untouched.
                    menu.Opened += (_, _) => mark.Child = CompactFolderMark(false, true);
                    menu.Closed += (_, _) => mark.Child = CompactFolderMark(true, true);
                }
                ShowBookmarkMenu(button!, menu);
            }
        });
        button.MinHeight = 0;
        button.Height = !side ? BookmarkButtonSize : icons || namedIcons ? Metrics.iconTile : SidebarRowHeight;
        button.Tag = new CornerRadius(arc ? 10 : side ? 9 : 6);
        button.Padding = new Thickness(bare || namedIcons ? 0 : side ? 10 : 8, 0, bare ? 0 : side ? 10 : 8, 0);
        button.ClipToBounds = true;
        if (bare) button.Width = button.Height;
        if (side && !bare) button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        if (!bare)
        {
            var name = Design.Text(label, "Ink", folder ? FolderTitleSize : side ? 13 : 12);
            name.Margin = new Thickness(arc ? 10 : side ? 8 : 6, 0, 0, 0);
            if (!side)
            {
                name.MaxWidth = 150;
                name.TextTrimming = TextTrimming.CharacterEllipsis;
            }
            if (folder)
            {
                AutomationProperties.SetItemStatus(button, expanded ? "Open" : "Folded");
                StyleFolderHeading(button, name, image, arc);
            }
            row.Children.Add(name);
        }
        var namedTip = side && icons || node.Site != null && (tile || !side && Prefs.BookmarksIconsOnly);
        button.ToolTip = namedTip || node.Site == null ? label : BookmarkTip(node.Site);
        button.ContextMenu = BookmarkActions(node);
        BookmarkMiddleClick(button, node);
        return button;
    }

    private static string BookmarkTip(Bookmark site) => Uri.TryCreate(site.Url, UriKind.Absolute, out var url)
        ? Address.WithoutCredentials(url).AbsoluteUri : site.Label;

    private bool BookmarkIsCurrent(Library library, BookmarkNode node)
    {
        if (closed || Library != library) return false;
        return node.Site is { } site ? library.Bookmarks.Any(item => ReferenceEquals(item, site)) :
            library.BookmarkTree().Any(root => ReferenceEquals(root, node) || root.Descendants().Contains(node));
    }

    private static void ShowBookmarkMenu(FrameworkElement anchor, ContextMenu menu, PlacementMode placement = PlacementMode.Bottom)
    {
        void Detach(object sender, RoutedEventArgs args) => menu.IsOpen = false;
        anchor.Unloaded += Detach;
        menu.Closed += (_, _) => anchor.Unloaded -= Detach;
        Design.ShowMenu(anchor, menu, placement);
    }

    private void BookmarkMiddleClick(UIElement element, BookmarkNode node, ContextMenu? popup = null)
    {
        var library = Library;
        element.MouseDown += (_, args) =>
        {
            if (args.ChangedButton != MouseButton.Middle || args.Handled) return;
            args.Handled = true;
            if (!BookmarkIsCurrent(library, node)) return;
            if (popup != null && node.Site != null && (Keyboard.Modifiers & Shift) != 0) popup.IsOpen = false;
            if (node.Site is { } site) PickBookmark(site, separate: true);
            else OpenFolder(node);
        };
    }

    private ContextMenu BookmarkMenu(IEnumerable<BookmarkNode> nodes, BookmarkNode? folder = null, bool sidebar = false)
    {
        var library = Library;
        var menu = SearchMenu.Create();
        Populate(menu, nodes, folder);
        return menu;

        void Populate(ItemsControl parent, IEnumerable<BookmarkNode> entries, BookmarkNode? owner)
        {
            foreach (var node in entries)
            {
                var name = Design.Text(node.Label);
                name.MaxWidth = 280;
                var item = new MenuItem { Header = name, Icon = BookmarkIcon(node), ContextMenu = new ContextMenu() };
                AutomationProperties.SetName(item, node.Label);
                void OpenActions(PlacementMode placement)
                {
                    if (BookmarkIsCurrent(library, node))
                        Design.ShowMenu(item, BookmarkActions(node), placement);
                }
                bool OwnMenuItem(object source)
                {
                    for (var element = source as DependencyObject; element != null;
                         element = element is Visual ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element))
                        if (element is MenuItem menuItem) return menuItem == item;
                    return false;
                }
                item.PreviewMouseRightButtonUp += (_, args) =>
                {
                    if (args.Handled || !OwnMenuItem(args.OriginalSource)) return;
                    args.Handled = true;
                    OpenActions(PlacementMode.MousePoint);
                };
                item.ContextMenuOpening += (_, args) =>
                {
                    if (args.Handled || !OwnMenuItem(args.OriginalSource)) return;
                    args.Handled = true;
                    OpenActions(args.CursorLeft < 0 ? PlacementMode.Bottom : PlacementMode.MousePoint);
                };
                if (node.Site is { } site)
                {
                    item.ToolTip = BookmarkTip(site);
                    item.Click += (_, args) =>
                    {
                        if (args.OriginalSource == item && BookmarkIsCurrent(library, node)) PickBookmark(site, sidebar: sidebar);
                    };
                }
                else
                {
                    item.Items.Add(new MenuItem());
                    item.SubmenuOpened += (_, args) =>
                    {
                        if (args.OriginalSource != item) return;
                        item.Items.Clear();
                        Populate(item, node.Children, node);
                    };
                }
                BookmarkMiddleClick(item, node, menu);
                parent.Items.Add(item);
            }
            if (parent.Items.Count == 0) parent.Items.Add(new MenuItem { Header = "Empty folder", IsEnabled = false });
            if (owner == null || DirectBookmarks(owner).Count < 2) return;
            parent.Items.Add(new Separator());
            var all = new MenuItem { Header = "Open all in new tabs" };
            all.Click += (_, args) =>
            {
                if (args.OriginalSource == all && BookmarkIsCurrent(library, owner)) OpenFolder(owner);
            };
            parent.Items.Add(all);
        }
    }

    private ContextMenu BookmarkActions(BookmarkNode node)
    {
        var library = Library;
        Action ForCurrent(Action run) => () => { if (BookmarkIsCurrent(library, node)) run(); };
        if (node.Site is { } site)
        {
            var menu = Design.Menu([
                ("Open in new tab", ForCurrent(() => PickBookmark(site, separate: true))),
                ("Open in new window", ForCurrent(() => OpenBookmarksWindow([site]))),
                ("Open in Split View", ForCurrent(() => OpenBookmarkSplit(site))),
                ("Open in private tab", ForCurrent(() => OpenTab(site.Url, isPrivate: true))),
                ("", null),
                ("Rename…", ForCurrent(() => RenameBookmark(site))),
                ("Edit address…", ForCurrent(() => EditBookmarkAddress(site))),
                ("Copy address", ForCurrent(() => CopyAddress(site.Url, false))),
                ("Copy clean address", ForCurrent(() => CopyAddress(site.Url, true))),
                ("", null),
                ("Remove bookmark", ForCurrent(() => { if (library.RemoveBookmark(site)) BookmarksChanged(); }))
            ]);
            AddBrowserMenu(menu, null, () => BookmarkIsCurrent(library, node) ? site.Url : null, 4);
            var split = (MenuItem)menu.Items[2];
            split.IsEnabled = CanOpenBookmarkSplit;
            menu.Opened += (_, _) => split.IsEnabled = CanOpenBookmarkSplit;
            AddMove(menu);
            return menu;
        }
        var actions = Design.Menu([
            ("Open all in new tabs", ForCurrent(() => OpenFolder(node))),
            ("Open all in new window", ForCurrent(() => OpenBookmarksWindow(DirectBookmarks(node)))),
            ("Open all in tab group", ForCurrent(() => OpenFolder(node, group: true))),
            ("", null),
            ("Rename folder…", ForCurrent(() => RenameBookmarkFolder(node))),
            ("New folder inside…", ForCurrent(() => NewBookmarkFolder(node.Path))),
            ("New bookmark…", ForCurrent(() => BookmarkEditor(folder: node.Path))),
            ("", null),
            (node.Children.Count == 0 ? "Remove folder" : "Remove folder…", ForCurrent(() =>
            {
                if (node.Children.Count != 0) RemoveBookmarkFolder(node);
                else if (library.RemoveBookmarkFolder(node.Path)) BookmarksChanged();
            }))
        ]);
        var hasSites = node.Children.Any(child => child.Site != null);
        for (var index = 0; index < 3; index++) ((MenuItem)actions.Items[index]).IsEnabled = hasSites;
        if (CanConvertBookmarkFolder)
        {
            var convert = new MenuItem { Header = "Convert to Space…" };
            var run = ForCurrent(() => ConvertBookmarkFolder(node));
            convert.Click += (_, _) => run();
            actions.Items.Insert(actions.Items.Count - 2, convert);
        }
        AddMove(actions);
        return actions;

        void AddMove(ContextMenu menu)
        {
            var move = new MenuItem { Header = "Move to" };
            move.Items.Add(new MenuItem());
            menu.Opened += (_, _) => move.Visibility = node.InFolder || library.BookmarkDestinations(node).Any()
                ? Visibility.Visible : Visibility.Collapsed;
            move.SubmenuOpened += (_, args) =>
            {
                if (args.OriginalSource != move) return;
                move.Items.Clear();
                if (!BookmarkIsCurrent(library, node)) return;
                var destinations = library.BookmarkDestinations(node).ToArray();
                if (node.InFolder)
                {
                    AddTarget("", "Top level", 0);
                    if (destinations.Length != 0) move.Items.Add(new Separator());
                }
                foreach (var (path, label, depth) in destinations) AddTarget(path, label, depth);
                void AddTarget(string destination, string label, int depth)
                {
                    var target = new MenuItem { Header = Design.Text(label) };
                    ((TextBlock)target.Header).Margin = new Thickness(Math.Min(10, depth) * 9, 0, 0, 0);
                    AutomationProperties.SetName(target, label);
                    target.Click += (_, _) =>
                    {
                        if (!BookmarkIsCurrent(library, node)) return;
                        var changed = node.Site is { } site ? library.MoveBookmark(site, destination) :
                            library.MoveBookmarkFolder(node.Path, destination);
                        if (changed) BookmarksChanged();
                    };
                    move.Items.Add(target);
                }
            };
            menu.Items.Insert(menu.Items.Count - 1, move);
        }
    }

    private static List<Bookmark> DirectBookmarks(BookmarkNode folder) =>
        folder.Children.Select(child => child.Site).OfType<Bookmark>().ToList();

    private void RenameBookmark(Bookmark site)
    {
        var library = Library;
        if (AskText("Rename bookmark", site.Title) is { } name && Library == library &&
            library.EditBookmark(site, name, site.Url, site.Folder)) BookmarksChanged();
    }

    private void EditBookmarkAddress(Bookmark site)
    {
        var library = Library;
        var address = BookmarkTip(site);
        var prompt = "Edit bookmark address";
        while (AskText(prompt, address) is { } typed && Library == library &&
            library.Bookmarks.Any(item => ReferenceEquals(item, site)))
        {
            if (library.EditBookmark(site, site.Title, typed, site.Folder))
            {
                BookmarksChanged();
                return;
            }
            address = typed;
            prompt = "Enter a valid bookmark address";
        }
    }

    private void PickBookmark(Bookmark site, bool separate = false, bool sidebar = false)
    {
        var modifiers = Keyboard.Modifiers;
        var newTab = separate || (modifiers & Ctrl) != 0;
        if (sidebar && Prefs.SidebarBookmarksReuseTab && !newTab && !little && !PrivateWindow &&
            Uri.TryCreate(site.Url, UriKind.Absolute, out var address) && address.Scheme is "http" or "https" &&
            CurrentTabs.OrderByDescending(tab => tab == Active).FirstOrDefault(tab => !tab.Private &&
                Uri.TryCreate(tab.Url, UriKind.Absolute, out var current) &&
                (SameBookmarkAddress(address, current) || tab.BookmarkRedirectKey is { } key &&
                    key == BookmarkRedirectKey(address, current))) is { } existing)
        {
            Select(existing);
            if (address.Fragment.Length > 0 && Uri.TryCreate(existing.Url, UriKind.Absolute, out var current) &&
                current.Fragment != address.Fragment)
                Navigate(new UriBuilder(current) { Fragment = address.Fragment }.Uri.AbsoluteUri);
            return;
        }
        var behind = newTab && (modifiers & Shift) == 0;
        if (!newTab && Active is { Url: Address.Blank, IsPin: false } && !LittlePreview) Navigate(site.Url);
        else OpenTab(site.Url, Active?.Private == true, foreground: !behind);
    }

    private static string BookmarkIdentity(Uri url) => History.Identity(Shield.CleanLink(url).AbsoluteUri);

    internal static bool SameBookmarkAddress(Uri first, Uri second) => BookmarkIdentity(first) == BookmarkIdentity(second);

    internal static string BookmarkRedirectKey(Uri start, Uri destination) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            BookmarkIdentity(start) + "\n" + BookmarkIdentity(destination))));

    private void OpenFolder(BookmarkNode node, bool group = false)
    {
        var pages = DirectBookmarks(node);
        if (pages.Count == 0) return;
        var grouping = group ? new TabGroup { Name = node.Label } : null;
        if (grouping != null) browser.Space.Groups.Add(grouping);
        var tabs = pages.Select(item => new Tab { Url = item.Url, Title = item.Label,
            Private = PrivateWindow || Active?.Private == true, GroupId = grouping?.Id }).ToArray();
        browser.Space.Tabs.AddRange(tabs);
        if (group) Select(tabs[0]);
        else DrawChrome();
        app.Dirty();
    }

    private void OpenBookmarksWindow(IReadOnlyList<Bookmark> pages)
    {
        if (pages.Count == 0) return;
        var isPrivate = PrivateWindow || Active?.Private == true;
        var space = new Workspace { Name = browser.Space.Name, Profile = CurrentProfile,
            Tabs = pages.Select(item => new Tab { Url = item.Url, Title = item.Label, Private = isPrivate }).ToList() };
        space.ActiveId = space.Tabs[0].Id;
        app.OpenWindow(new WindowSession { SpaceId = space.Id, Spaces = [space], PrivateWindow = isPrivate });
    }

    private bool CanOpenBookmarkSplit => !WebsitePopup && !little && Active is { } anchor && browser.CanAddSplitPane(anchor);

    private void OpenBookmarkSplit(Bookmark site)
    {
        if (!CanOpenBookmarkSplit || Active is not { } anchor) return;
        var other = browser.Open(site.Url, anchor.Private, select: false);
        PairWithLink(anchor, other);
    }

    private bool CanConvertBookmarkFolder => Prefs.UsesSpaces && !PrivateWindow && !Transient && Active?.Private != true;

    private void ConvertBookmarkFolder(BookmarkNode folder)
    {
        if (!CanConvertBookmarkFolder) return;
        var library = Library;
        if (MessageBox.Show(this, $"Move the contents of “{folder.Label}” into pinned rows in a new space?",
                "Convert bookmark folder", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) !=
            MessageBoxResult.OK || !BookmarkIsCurrent(library, folder)) return;
        ShowBookmarkSpaceCard(library, folder);
    }

    internal bool ConvertBookmarkFolderToSpace(Library library, BookmarkNode folder, string name,
        string? icon = null, bool separateSignIns = false)
    {
        if (string.IsNullOrWhiteSpace(name) || !folder.IsFolder || !CanConvertBookmarkFolder ||
            !BookmarkIsCurrent(library, folder)) return false;
        var space = new Workspace { Name = name.Trim(), Profile = CurrentProfile, Icon = icon, SeparateSignIns = separateSignIns };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var bookmark in folder.Descendants().Select(node => node.Site).OfType<Bookmark>())
        {
            if (!Uri.TryCreate(bookmark.Url, UriKind.Absolute, out var address) ||
                address.Scheme is not ("http" or "https" or "file"))
            {
                Status("This folder contains an address that cannot be pinned.");
                return false;
            }
            var url = Address.WithoutCredentials(address).AbsoluteUri;
            if (!seen.Add(url)) continue;
            var tab = new Tab { Url = url, Title = bookmark.Label };
            tab.SetPin(true, row: true);
            space.Tabs.Add(tab);
        }
        if (!library.RemoveBookmarkFolder(folder.Path)) return false;
        browser.Session.Spaces.Add(space);
        ChangeSpace(space);
        BookmarksChanged();
        return true;
    }

    internal void AddBookmarkMenu(TabPage page, CoreWebView2 core, CoreWebView2ContextMenuRequestedEventArgs args)
    {
        if (!Prefs.BookmarksFromMenu || !Address.IsBookmark(page.Tab.Url) || page.Profile != CurrentProfile ||
            args.ContextMenuTarget.Kind != CoreWebView2ContextMenuTargetKind.Page || args.ContextMenuTarget.HasLinkUri) return;
        var items = args.MenuItems;
        var reload = TabPage.PageMenuIndex(items, "reload");
        if (reload < 0) return;
        var entry = core.Environment.CreateContextMenuItem(BookmarkCommand(page.Tab), null, CoreWebView2ContextMenuItemKind.Command);
        var original = page.Tab.Url;
        entry.CustomItemSelected += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            if (!closed && !page.IsDisposed && Prefs.BookmarksFromMenu && page.Profile == CurrentProfile &&
                original == page.Tab.Url && (page == peek || browser.Space.Panes.Contains(page.Tab.Id)))
                BookmarkTab(page.Tab);
        });
        items.Insert(reload + 1, entry);
    }
}
