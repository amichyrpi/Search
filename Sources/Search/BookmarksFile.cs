using System.Runtime.CompilerServices;
using System.Windows.Automation;
using System.Windows.Threading;

namespace Search.Windows;

internal sealed partial class BrowserWindow
{
    private StackPanel? bookmarkRowEditor;
    private Action? refreshBookmarkPanel;
    private Action<string>? beginBookmarkFolder;
    private (Library Library, string Parent)? pendingBookmarkFolder;
    private readonly ConditionalWeakTable<Tab, Grid> bookmarkTabs = new();
    internal Action<Button, DataObject>? BookmarkDragForSmoke { get; set; }

    private static string BookmarkCount(int count) => count == 1 ? "1 bookmark" : $"{count:N0} bookmarks";

    private Tab OpenBookmarksTab()
    {
        if (PrivateWindow || Transient || WebsitePopup) return app.RegularWindow(CurrentProfile).OpenBookmarksTab();
        CloseDownloadsPopup();
        CloseDownloadSidePanel();
        DismissOverlay();
        ClosePeek();
        if (findTerm != null) CloseFind();
        var tab = browser.Space.Tabs.Find(item => item.Url == Address.Bookmarks) ?? browser.Open(Address.Bookmarks);
        tab.Title = "Bookmarks";
        browser.Select(tab);
        Draw();
        return tab;
    }

    private Grid BookmarksTabView(Tab tab) => bookmarkTabs.GetValue(tab, _ =>
    {
        var panel = BuildBookmarksPanel();
        var page = new Grid { Children = { panel } };
        Design.Use(page, Panel.BackgroundProperty, "Ground");
        AutomationProperties.SetName(page, "Bookmarks page");
        page.SizeChanged += (_, args) => panel.MaxWidth = OwnPageMetrics.listWidth(600, args.NewSize.Width);
        return page;
    });

    private DockPanel BuildBookmarksPanel(Action? back = null)
    {
        var panel = SidePanel();
        panel.MaxWidth = OwnPageMetrics.listTabCap;
        panel.VerticalAlignment = VerticalAlignment.Top;
        panel.Margin = new Thickness(0, back == null ? 44 : 20, 0, 0);
        var header = new DockPanel { Margin = new Thickness(22, 0, 22, 20) };
        if (back != null)
        {
            var close = Design.Quick(Symbols.Draw("xmark", "Muted", 11), "Close panel", back, icon: true);
            DockPanel.SetDock(close, Dock.Right);
            header.Children.Add(close);
        }
        var title = Design.Text("Bookmarks", "Ink", 22);
        title.FontWeight = FontWeights.SemiBold;
        header.Children.Add(title);
        DockPanel.SetDock(header, Dock.Top);
        panel.Children.Add(header);
        var filter = HistorySearch(panel, "Search bookmarks", "Search bookmarks", "Clear bookmark search");
        var count = Design.Text("", "Muted", 12);
        count.VerticalAlignment = VerticalAlignment.Center;
        var actions = new WrapPanel();
        var caption = Design.Text("Bring in from", "Muted", 12);
        caption.VerticalAlignment = VerticalAlignment.Center;
        actions.Children.Add(caption);
        actions.Children.Add(Design.Pill("Bring in…", BringThingsOver));
        actions.Children.Add(Design.ActionPill("File…", "Import bookmarks", ImportBookmarks));
        actions.Children.Add(Design.ActionPill("New Bookmark…", "Add bookmark",
            () => BookmarkEditor(tab: Active is { } tab && Address.IsBookmark(tab.Url) ? tab : null)));
        actions.Children.Add(Design.ActionPill("New Folder…", "New folder", () => NewBookmarkFolder()));
        Button? more = null;
        more = Design.Quick(Design.Text("…", "Muted", 15), "More bookmark actions", () =>
            Design.ShowMenu(more!, Design.Menu([
                ("Bookmark all tabs…", BookmarkAllTabs),
                ("Export bookmarks…", ExportBookmarks),
                ("Replace or restore bookmarks…", () => Dispatcher.BeginInvoke(() => BookmarkRecovery(more!)))
            ])), icon: true);
        actions.Children.Add(more);
        foreach (FrameworkElement item in actions.Children) item.Margin = new Thickness(0, 4, 8, 4);
        var footer = new DockPanel { Margin = new Thickness(22, 0, 22, 8) };
        DockPanel.SetDock(count, Dock.Right);
        count.Margin = new Thickness(8, 4, 0, 4);
        footer.Children.Add(count);
        footer.Children.Add(actions);
        DockPanel.SetDock(footer, Dock.Bottom);
        panel.Children.Add(footer);
        var rule = Design.Line();
        rule.Margin = new Thickness(22, 14, 22, 8);
        DockPanel.SetDock(rule, Dock.Bottom);
        panel.Children.Add(rule);

        var list = new StackPanel { Margin = new Thickness(6) };
        var scroll = new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 440 };
        ChromeScrollbars.Use(scroll);
        var card = new Border
        {
            Child = scroll, CornerRadius = new CornerRadius(11), BorderThickness = new Thickness(1),
            Margin = new Thickness(22, 0, 22, 0), VerticalAlignment = VerticalAlignment.Top
        };
        Design.Use(card, Border.BorderBrushProperty, "Hairline");
        panel.Children.Add(card);
        BookmarkManagerDrag drag = null!;
        StackPanel? draft = null;
        string? draftParent = null;
        var suppressFilter = false;
        drag = new(this, scroll, RefreshDisclosure);
        void ChangeFilter(string text)
        {
            suppressFilter = true;
            filter.Text = text;
            suppressFilter = false;
        }
        void Refresh(BookmarkDisclosure? disclosure = null, BookmarkNode? reveal = null)
        {
            var rows = list.Children.OfType<Grid>().Where(row => row.DataContext is BookmarkNode).ToArray();
            var focused = rows.FirstOrDefault(row => row.IsKeyboardFocusWithin)?.DataContext;
            FillBookmarks(list, filter.Text, drag, RefreshDisclosure, ShowInFolder, rows.Length, disclosure, draft, draftParent, reveal);
            count.Text = BookmarkCount(Library.Bookmarks.Count);
            if (reveal != null || focused != null)
            {
                var match = list.Children.OfType<Grid>().FirstOrDefault(row => row.DataContext == (reveal ?? focused));
                if (reveal != null) match?.BringIntoView();
                match?.Children.OfType<Button>().FirstOrDefault()?.Focus();
            }
        }
        void RefreshDisclosure(BookmarkNode folder)
        {
            var open = Library.ToggleBookmarkFolder(folder.Path);
            if (!open && draftParent is { } parent &&
                (parent == folder.Path || parent.StartsWith(folder.Path + " / ", StringComparison.Ordinal))) ClearDraft();
            Refresh(ChangeBookmarkDisclosure(list, folder.Path, open));
            app.Dirty();
        }
        void ShowInFolder(BookmarkNode node)
        {
            ChangeFilter("");
            ExpandBookmarkPath(node.Path);
            Refresh(reveal: node);
            app.Dirty();
        }
        void BeginFolder(string parent)
        {
            ClearDraft();
            ChangeFilter("");
            var library = Library;
            draftParent = parent;
            if (ExpandBookmarkPath(parent)) app.Dirty();
            var name = Design.Entry("Folder name");
            var make = Design.ActionPill("Make", "Make folder", Make, filled: true);
            make.IsEnabled = false;
            name.TextChanged += (_, _) => make.IsEnabled = Search.Core.Library.FolderName(name.Text).Length != 0;
            var cancel = Design.ActionPill("Cancel", "Cancel new folder", Cancel);
            var fields = new DockPanel();
            foreach (var button in new[] { cancel, make })
            {
                button.Margin = new Thickness(6, 0, 0, 0);
                DockPanel.SetDock(button, Dock.Right);
                fields.Children.Add(button);
            }
            fields.Children.Add(name);
            var label = Design.Text("Folder name", "Muted", 12);
            label.Margin = new Thickness(0, 0, 0, 4);
            draft = new StackPanel { Margin = new Thickness(10, 4, 10, 6), Children = { label, fields } };
            AutomationProperties.SetName(draft, "New bookmark folder");
            draft.PreviewKeyDown += (_, args) =>
            {
                if (args.Key is not (Key.Enter or Key.Escape)) return;
                args.Handled = true;
                if (args.Key == Key.Escape) Cancel();
                else Make();
            };
            bookmarkRowEditor = draft;
            Refresh();
            name.BringIntoView();
            name.Focus();

            void Make()
            {
                if (Library != library || Search.Core.Library.FolderName(name.Text).Length == 0) return;
                if (library.AddBookmarkFolder(name.Text, parent) is not { } path)
                {
                    Status("The folder can’t be created here.");
                    return;
                }
                ClearDraft();
                BookmarksChanged();
                var node = library.BookmarkTree().SelectMany(root => root.Descendants().Prepend(root))
                    .FirstOrDefault(item => item.IsFolder && item.Path == path);
                Refresh(reveal: node);
            }
            void Cancel()
            {
                ClearDraft();
                Refresh();
                filter.Focus();
            }
        }
        void ClearDraft()
        {
            if (bookmarkRowEditor == draft) bookmarkRowEditor = null;
            draft = null;
            draftParent = null;
        }
        Action refresh = () => Refresh();
        Action<string> begin = BeginFolder;
        panel.Loaded += (_, _) =>
        {
            refreshBookmarkPanel += refresh;
            beginBookmarkFolder = begin;
            Refresh();
            if (pendingBookmarkFolder is { } request)
            {
                pendingBookmarkFolder = null;
                if (request.Library == Library)
                    _ = Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () =>
                    {
                        if (panel.IsLoaded && request.Library == Library) BeginFolder(request.Parent);
                    });
            }
        };
        panel.Unloaded += (_, _) =>
        {
            refreshBookmarkPanel -= refresh;
            if (beginBookmarkFolder == begin) beginBookmarkFolder = null;
            ClearDraft();
        };
        filter.TextChanged += (_, _) =>
        {
            if (suppressFilter) return;
            ClearDraft();
            scroll.ScrollToTop();
            Refresh();
        };
        filter.PreviewKeyDown += (_, args) =>
        {
            if (args.Key != Key.Enter || Library.MatchBookmarks(filter.Text).FirstOrDefault(node => !node.IsFolder)?.Site is not { } site) return;
            args.Handled = true;
            PickBookmark(site);
        };
        Refresh();
        return panel;
    }

    private bool ExpandBookmarkPath(string path)
    {
        var changed = false;
        while (path.Length > 0)
        {
            changed |= Library.ExpandedBookmarkFolders.Add(path);
            path = BookmarkParentPath(path);
        }
        return changed;
    }

    private static string BookmarkParentPath(string path)
    {
        var split = path.LastIndexOf(" / ", StringComparison.Ordinal);
        return split < 0 ? "" : path[..split];
    }

    private void BookmarksChanged()
    {
        app.Dirty();
        DrawChrome();
        RefreshHomeSites();
        refreshBookmarkPanel?.Invoke();
    }

    private string BookmarkCommand(Tab tab) =>
        Library.Bookmarks.Any(item => item.Url == tab.Url) ? "Edit bookmark…" : "Bookmark this page";

    private void BookmarkTab(Tab? tab, string? typed = null)
    {
        if (Library.BookmarkTarget(tab, typed) is not { } target) return;
        if (Library.Bookmarks.Any(site => ReferenceEquals(site, target))) EditBookmark(target);
        else BookmarkEditor(draft: target);
    }

    private void EditBookmark(Bookmark item) => BookmarkEditor(item);

    private void BookmarkEditor(Bookmark? item = null, Tab? tab = null, string? folder = null, Bookmark? draft = null)
    {
        var library = Library;
        var title = Design.Entry("Bookmark name", item?.Title ?? draft?.Title ?? tab?.Label ?? "");
        var address = Design.Entry("Bookmark address", item?.Url ?? draft?.Url ?? tab?.Url ?? "");
        BookmarkForm(item == null ? "Add bookmark" : "Edit bookmark", title, address, item?.Folder ?? folder ?? library.LastBookmarkFolder,
            parent =>
            {
                if (item != null) return library.EditBookmark(item, title.Text, address.Text, parent);
                var added = library.AddBookmark(title.Text, address.Text, parent);
                if (added == null) return false;
                library.LastBookmarkFolder = added.Folder;
                return true;
            }, item == null ? null : () => library.RemoveBookmark(item));
    }

    private void BookmarkAllTabs()
    {
        var library = Library;
        var pages = Library.BookmarkableTabs(browser.Space.Tabs);
        if (pages.Count == 0) { Status("There are no regular pages to bookmark."); return; }
        var name = Design.Entry("Folder name", "New folder");
        BookmarkForm($"Bookmark {pages.Count} tabs", name, null, "",
            parent => library.BookmarkAllTabs(pages, name.Text, parent) > 0);
    }

    private void NewBookmarkFolder(string parent = "")
    {
        if (PrivateWindow || Transient || WebsitePopup)
        {
            app.RegularWindow(CurrentProfile).NewBookmarkFolder(parent);
            return;
        }
        if (beginBookmarkFolder is { } begin &&
            (spreadSurface == null ? Active?.Url == Address.Bookmarks : spreadPlace == SpreadPlace.Bookmarks))
        {
            begin(parent);
            return;
        }
        pendingBookmarkFolder = (Library, parent);
        ShowLibrary(LibraryPage.Bookmarks);
    }

    private void RenameBookmarkFolder(BookmarkNode node)
    {
        var library = Library;
        if (AskText("Rename folder", node.Label) is not { Length: > 0 } name || Library != library) return;
        if (library.RenameBookmarkFolder(node.Path, name)) BookmarksChanged();
        else Status("Choose a different folder name.");
    }

    private void MoveBookmarkFolder(BookmarkNode node)
    {
        var library = Library;
        var cut = node.Path.LastIndexOf(" / ", StringComparison.Ordinal);
        BookmarkForm("Move " + node.Label, null, null, cut < 0 ? "" : node.Path[..cut],
            parent => library.MoveBookmarkFolder(node.Path, parent), except: node.Path);
    }

    private void RemoveBookmarkFolder(BookmarkNode node)
    {
        var library = Library;
        if (MessageBox.Show(this, $"Remove “{node.Label}” and all its bookmarks?", "Remove folder",
            MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK ||
            Library != library) return;
        if (library.RemoveBookmarkFolder(node.Path)) BookmarksChanged();
    }

    private void BookmarkForm(string caption, TextBox? name, TextBox? address, string folder, Func<string, bool> save,
        Func<bool>? remove = null, string? except = null)
    {
        var library = Library;
        var dialog = new Window
        {
            Owner = this, Title = caption, Width = 406, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false
        };
        Design.Apply(dialog, Prefs.Look);
        Design.Use(dialog, BackgroundProperty, "Ground");
        var form = new StackPanel { Margin = new Thickness(18, 12, 18, 16) };
        dialog.Content = form;
        void Field(string label, FrameworkElement control)
        {
            var text = Design.Text(label, "Muted", 12);
            text.Margin = new Thickness(0, 7, 0, 4);
            form.Children.Add(text);
            form.Children.Add(control);
        }
        if (name != null) Field("Name", name);
        if (address != null) Field("Address", address);
        var folders = library.BookmarkFolderPaths().Where(path => except == null ||
            path != except && !path.StartsWith(except + " / ", StringComparison.Ordinal)).Prepend("").ToList();
        var locations = new ComboBox
        {
            ItemsSource = folders.Select(path => path == "" ? "Top level" : path).ToList(),
            SelectedIndex = Math.Max(0, folders.IndexOf(folder)), MaxDropDownHeight = 300
        };
        SearchPicker.Apply(locations);
        AutomationProperties.SetName(locations, "Bookmark folder");
        Field("Folder", locations);
        var error = Design.Text("", "Muted", 12);
        error.TextWrapping = TextWrapping.Wrap;
        error.Margin = new Thickness(0, 5, 0, 5);
        form.Children.Add(error);
        var buttons = new DockPanel();
        if (remove != null)
        {
            var delete = Design.Button("Remove", "Remove bookmark", () => { if (Library == library && remove()) dialog.DialogResult = true; });
            DockPanel.SetDock(delete, Dock.Left);
            buttons.Children.Add(delete);
        }
        var right = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = Design.Button("Cancel", "Cancel", () => dialog.DialogResult = false);
        cancel.IsCancel = true;
        var done = Design.Button("Save", "Save", () =>
        {
            if (Library != library) { dialog.DialogResult = false; return; }
            if (locations.SelectedIndex >= 0 && save(folders[locations.SelectedIndex])) dialog.DialogResult = true;
            else error.Text = address == null ? "Check the folder name and destination." : "Check the address and folder.";
        }, "Wash");
        done.IsDefault = true;
        right.Children.Add(cancel);
        right.Children.Add(done);
        buttons.Children.Add(right);
        form.Children.Add(buttons);
        dialog.Loaded += (_, _) => { if (name != null) { name.Focus(); name.SelectAll(); } else locations.Focus(); };
        if (dialog.ShowDialog() == true) BookmarksChanged();
    }

    private void FillBookmarks(StackPanel list, string filter, BookmarkManagerDrag drag, Action<BookmarkNode> toggle,
        Action<BookmarkNode> showInFolder, int visible, BookmarkDisclosure? disclosure, StackPanel? draft, string? draftParent,
        BookmarkNode? reveal)
    {
        list.Children.Clear();
        var library = Library;
        var filtering = !string.IsNullOrWhiteSpace(filter);
        var entries = filtering ? library.MatchBookmarks(filter).ToArray() : library.BookmarkTree();
        if (draft != null && draftParent == "") list.Children.Add(draft);
        if (entries.Count == 0)
        {
            if (draft == null)
            {
                var empty = Design.Text(filtering ? "Nothing matches." : "Nothing kept yet. Add a bookmark or bring yours in below.", "Muted", 13);
                empty.Margin = new Thickness(10, 8, 10, 8);
                empty.TextWrapping = TextWrapping.Wrap;
                list.Children.Add(empty);
            }
            return;
        }
        var rows = new List<(BookmarkNode Node, int Depth)>();
        void Collect(IReadOnlyList<BookmarkNode> nodes, int depth)
        {
            foreach (var node in nodes)
            {
                rows.Add((node, depth));
                if (!filtering && node.IsFolder && library.ExpandedBookmarkFolders.Contains(node.Path))
                    Collect(node.Children, depth + 1);
            }
        }
        Collect(entries, 0);
        var hasFolders = !filtering && entries.Any(entry => entry.IsFolder);
        if (reveal != null || !string.IsNullOrEmpty(draftParent))
            visible = Math.Max(visible, rows.FindIndex(item => item.Node == reveal ||
                item.Node.IsFolder && item.Node.Path == draftParent) + 1);
        if (disclosure is { } change)
            visible = Math.Max(visible, rows.FindIndex(item => item.Node.IsFolder && item.Node.Path == change.Path) + 2);
        var index = 0;
        Action? finishEdit = null;
        var endTarget = new Border { Height = 14, Background = Brushes.Transparent };
        void More()
        {
            list.Children.Remove(endTarget);
            var end = Math.Min(Math.Max(index + 100, visible), rows.Count);
            while (index < end)
            {
                var (node, depth) = rows[index++];
                var open = !filtering && node.IsFolder && library.ExpandedBookmarkFolders.Contains(node.Path);
                var content = new DockPanel();
                if (hasFolders)
                {
                    var from = node.IsFolder && disclosure is { } motion && node.Path == motion.Path ? motion.From : (double?)null;
                    var arrow = BookmarkChevron(open, from);
                    arrow.Margin = new Thickness(0, 0, 8, 0);
                    if (!node.IsFolder) arrow.Visibility = Visibility.Hidden;
                    content.Children.Add(arrow);
                }
                var icon = BookmarkIcon(node, inline: true, size: 15);
                if (node.IsFolder)
                {
                    var badge = new Border { Width = 15, Height = 15, CornerRadius = new CornerRadius(3), Child = icon };
                    Design.Use(badge, Border.BackgroundProperty, "Tile");
                    icon = badge;
                }
                icon.Margin = new Thickness(0, 0, 8, 0);
                content.Children.Add(icon);
                var text = new StackPanel();
                var name = Design.Text(node.Label, node.Site is { Unnamed: true } ? "Muted" : "Ink", filtering ? 13 : 12.5);
                name.TextTrimming = TextTrimming.CharacterEllipsis;
                text.Children.Add(name);
                if (filtering)
                {
                    var parent = node.IsFolder ? BookmarkParentPath(node.Path) : node.Path;
                    var address = node.Site == null ? "" : Address.Display(node.Site.Url);
                    var path = parent.Length == 0 ? address : address.Length == 0 ? parent : parent + "  ›  " + address;
                    var detail = Design.Text(path.Length == 0 ? "Top level" : path, "Muted", 11.5);
                    detail.TextTrimming = TextTrimming.CharacterEllipsis;
                    text.Children.Add(detail);
                }
                content.Children.Add(text);
                var outline = filtering ? null : new Border { IsHitTestVisible = false };
                var row = Design.Button(outline == null ? content : new Grid { Children = { content, outline } }, node.Label, () =>
                {
                    if (!BookmarkIsCurrent(library, node)) return;
                    if (node.Site != null) { PickBookmark(node.Site); return; }
                    if (filtering) showInFolder(node);
                    else toggle(node);
                });
                row.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                row.Tag = new CornerRadius(8);
                row.MinHeight = 0;
                var indent = 10 + Math.Min(depth, 9) * 18;
                row.Padding = new Thickness(indent, filtering ? 9 : 6, filtering ? 150 : 66, filtering ? 9 : 6);
                row.ContextMenu = BookmarkActions(node);
                if (filtering)
                {
                    var revealResult = new MenuItem { Header = "Show in Folder" };
                    revealResult.Click += (_, _) => showInFolder(node);
                    row.ContextMenu.Items.Insert(0, revealResult);
                }
                BookmarkMiddleClick(row, node);
                if (node.IsFolder && !filtering) AutomationProperties.SetItemStatus(row, open ? "Open" : "Folded");
                var parentPath = node.IsFolder ? BookmarkParentPath(node.Path) : node.Path;
                var frame = new Grid { DataContext = node, Tag = parentPath, Margin = new Thickness(0, 0, 0, 1) };
                frame.Children.Add(row);
                Action? beginEdit = null;
                var edit = Design.ActionPill("Edit", "Edit " + node.Label, () => beginEdit?.Invoke());
                beginEdit = BeginEdit;
                edit.HorizontalAlignment = HorizontalAlignment.Right;
                edit.VerticalAlignment = VerticalAlignment.Center;
                edit.Margin = new Thickness(0, 0, 4, 0);
                edit.Opacity = 0;
                edit.IsHitTestVisible = false;
                frame.Children.Add(edit);
                Button? revealButton = null;
                if (filtering)
                {
                    revealButton = Design.Quick(Design.Text("Show in Folder", "Ink", 11.5),
                        "Show " + node.Label + " in Folder", () => showInFolder(node));
                    revealButton.HorizontalAlignment = HorizontalAlignment.Right;
                    revealButton.VerticalAlignment = VerticalAlignment.Center;
                    revealButton.Margin = new Thickness(0, 0, 60, 0);
                    revealButton.Opacity = 0;
                    revealButton.IsHitTestVisible = false;
                    frame.Children.Add(revealButton);
                }
                else if (node.IsFolder && node.Children.Count != 0)
                {
                    var total = Design.Text(node.Descendants().Count(item => !item.IsFolder).ToString("N0"), "Faint", 11);
                    total.HorizontalAlignment = HorizontalAlignment.Right;
                    total.VerticalAlignment = VerticalAlignment.Center;
                    total.Margin = new Thickness(0, 0, 10, 0);
                    total.IsHitTestVisible = false;
                    edit.Margin = new Thickness(0, 0, 31, 0);
                    frame.Children.Add(total);
                }
                void ShowEdit()
                {
                    var show = frame.IsMouseOver || frame.IsKeyboardFocusWithin;
                    edit.Opacity = show ? 1 : 0;
                    edit.IsHitTestVisible = show;
                    if (revealButton == null) return;
                    revealButton.Opacity = edit.Opacity;
                    revealButton.IsHitTestVisible = show;
                }
                frame.MouseEnter += (_, _) => ShowEdit();
                frame.MouseLeave += (_, _) => ShowEdit();
                frame.IsKeyboardFocusWithinChanged += (_, _) => ShowEdit();
                row.PreviewKeyDown += (_, args) =>
                {
                    if (args.Key != Key.F2) return;
                    args.Handled = true;
                    BeginEdit();
                };
                if (outline != null) drag.AddRow(row, outline, library, node, open);
                list.Children.Add(frame);
                if (draft != null && node.IsFolder && node.Path == draftParent)
                {
                    draft.Margin = new Thickness(indent + 18, 4, 10, 6);
                    list.Children.Add(draft);
                }
                else if (open && node.Children.Count == 0)
                {
                    var empty = Design.Text("Empty", "Muted", 12);
                    var place = new Border { Child = empty, Tag = node.Path, Padding = new Thickness(indent + 43, 4, 0, 4),
                        Background = Brushes.Transparent };
                    drag.AddTarget(place, place, library, node, fixedZone: BookmarkDropZone.Inside);
                    list.Children.Add(place);
                }

                void BeginEdit()
                {
                    if (!BookmarkIsCurrent(library, node) || row.Visibility != Visibility.Visible) return;
                    finishEdit?.Invoke();
                    if (!list.IsAncestorOf(frame))
                    {
                        var next = list.Children.OfType<Grid>().FirstOrDefault(candidate => candidate.DataContext is BookmarkNode current &&
                            (node.Site is { } site ? ReferenceEquals(site, current.Site) : current.IsFolder && current.Path == node.Path));
                        next?.Children.OfType<Button>().Skip(1).First().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        return;
                    }
                    var title = node.Site?.Title ?? node.Label;
                    var nameField = Design.Entry(node.IsFolder ? "Folder name" : "Bookmark name", title);
                    var addressField = node.Site is { } page ? Design.Entry("Bookmark address", page.Url) : null;
                    var fields = new DockPanel();
                    var editor = new StackPanel { Margin = new Thickness(indent + 22, 3, 4, 3) };
                    AutomationProperties.SetName(editor, "Edit bookmark row");
                    var ended = false;
                    var cancel = Design.ActionPill("Cancel", "Cancel bookmark edit", () => EndEdit(save: false, focusRow: true));
                    DockPanel.SetDock(cancel, Dock.Right);
                    cancel.Margin = new Thickness(5, 0, 0, 0);
                    fields.Children.Add(cancel);
                    fields.Children.Add(nameField);
                    editor.Children.Add(fields);
                    if (addressField != null)
                    {
                        addressField.Margin = new Thickness(0, 4, 0, 0);
                        editor.Children.Add(addressField);
                    }
                    void EndEdit(bool save, bool focusRow)
                    {
                        if (ended) return;
                        ended = true;
                        finishEdit = null;
                        if (bookmarkRowEditor == editor) bookmarkRowEditor = null;
                        frame.Children.Remove(editor);
                        row.Visibility = edit.Visibility = Visibility.Visible;
                        if (focusRow) row.Focus();
                        if (!save || !BookmarkIsCurrent(library, node)) return;
                        var typed = Address.Clean(nameField.Text).Trim();
                        var changed = false;
                        if (node.Site is { } site)
                        {
                            var address = Address.TryNavigate(addressField!.Text, out var url) && url.Scheme is "http" or "https"
                                ? url.AbsoluteUri : site.Url;
                            changed = (typed != site.Title || address != site.Url) && library.EditBookmark(site, typed, address, site.Folder);
                        }
                        else if (typed != node.Label) changed = library.RenameBookmarkFolder(node.Path, typed);
                        if (!changed) return;
                        var position = list.Children.IndexOf(frame);
                        BookmarksChanged();
                        if (focusRow && !filtering && position >= 0 && position < list.Children.Count && list.Children[position] is Grid updated)
                            updated.Children.OfType<Button>().First().Focus();
                    }
                    editor.PreviewKeyDown += (_, args) =>
                    {
                        if (args.Key == Key.Escape) { args.Handled = true; EndEdit(save: false, focusRow: true); }
                        if (args.Key != Key.Enter) return;
                        args.Handled = true;
                        if (args.OriginalSource == nameField && addressField != null) addressField.Focus();
                        else EndEdit(save: true, focusRow: true);
                    };
                    editor.LostKeyboardFocus += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
                    {
                        if (editor.IsLoaded && !editor.IsKeyboardFocusWithin) EndEdit(save: true, focusRow: false);
                    });
                    editor.Unloaded += (_, _) =>
                    {
                        if (bookmarkRowEditor == editor) bookmarkRowEditor = null;
                        if (!ended) Dispatcher.BeginInvoke(DispatcherPriority.Background, () => EndEdit(save: true, focusRow: false));
                    };
                    finishEdit = () => EndEdit(save: true, focusRow: false);
                    row.Visibility = edit.Visibility = Visibility.Collapsed;
                    frame.Children.Add(editor);
                    bookmarkRowEditor = editor;
                    nameField.Focus();
                    nameField.SelectAll();
                }
            }
            if (index < rows.Count)
            {
                Button? more = null;
                more = Design.Button("Show more", "Show more bookmarks", () => { list.Children.Remove(more!); More(); });
                list.Children.Add(more);
            }
            if (!filtering) list.Children.Add(endTarget);
        }
        if (!filtering) drag.AddTarget(endTarget, endTarget, library, null);
        More();
        if (disclosure != null) AnimateBookmarkDisclosure(list, disclosure);
    }

    private sealed class BookmarkManagerDrag
    {
        private const string Format = "Search.Windows.Bookmark";
        private readonly BrowserWindow owner;
        private (Library Library, BookmarkNode Node, string Token)? active;
        private readonly DispatcherTimer spring = new() { Interval = TimeSpan.FromMilliseconds(700) };
        private BookmarkNode? springFolder;
        private Border? marker;

        internal BookmarkManagerDrag(BrowserWindow owner, ScrollViewer scroll, Action<BookmarkNode> springOpen)
        {
            this.owner = owner;
            spring.Tick += (_, _) =>
            {
                spring.Stop();
                if (active is not { } drag || springFolder is not { } folder ||
                    !owner.BookmarkIsCurrent(drag.Library, folder)) return;
                ClearAim();
                if (!drag.Library.ExpandedBookmarkFolders.Contains(folder.Path)) springOpen(folder);
            };
            scroll.Unloaded += (_, _) => ClearAim();
            scroll.PreviewDragOver += (_, args) =>
            {
                if (active == null) return;
                var y = args.GetPosition(scroll).Y;
                if (y < 20) scroll.LineUp();
                else if (y > scroll.ActualHeight - 20) scroll.LineDown();
            };
        }

        private void ClearAim()
        {
            spring.Stop();
            springFolder = null;
            if (marker != null) marker.BorderThickness = new Thickness(0);
            marker = null;
        }

        internal void AddRow(Button row, Border outline, Library library, BookmarkNode node, bool open)
        {
            Point? start = null;
            row.PreviewMouseLeftButtonDown += (_, args) => start = args.GetPosition(row);
            row.PreviewMouseLeftButtonUp += (_, _) => start = null;
            row.LostMouseCapture += (_, _) => start = null;
            row.PreviewMouseMove += (_, args) =>
            {
                if (start is not { } origin || active != null || args.LeftButton != MouseButtonState.Pressed) return;
                var travel = args.GetPosition(row) - origin;
                if (Math.Abs(travel.X) < SystemParameters.MinimumHorizontalDragDistance &&
                    Math.Abs(travel.Y) < SystemParameters.MinimumVerticalDragDistance) return;
                start = null;
                if (!owner.BookmarkIsCurrent(library, node)) return;
                args.Handled = true;
                var token = Guid.NewGuid().ToString("N");
                active = (library, node, token);
                row.ReleaseMouseCapture();
                try
                {
                    var data = new DataObject(Format, token);
                    if (owner.BookmarkDragForSmoke is { } smokeDrag) smokeDrag(row, data);
                    else DragDrop.DoDragDrop(row, data, DragDropEffects.Move);
                }
                finally { active = null; ClearAim(); }
            };
            AddTarget(row, outline, library, node, open);
        }

        internal void AddTarget(FrameworkElement element, Border outline, Library library, BookmarkNode? target,
            bool open = false, BookmarkDropZone? fixedZone = null)
        {
            Design.Use(outline, Border.BorderBrushProperty, "Ink");
            element.AllowDrop = true;
            void Land(DragEventArgs args, bool commit)
            {
                args.Effects = DragDropEffects.None;
                args.Handled = true;
                if (active is not { } drag || drag.Library != library || owner.Library != library ||
                    args.Data.GetData(Format, autoConvert: false) as string != drag.Token) { ClearAim(); return; }
                var ratio = args.GetPosition(element).Y / Math.Max(1, element.ActualHeight);
                var zone = fixedZone ?? (target is { IsFolder: true } && ratio >= .25 && ratio <= .75 ? BookmarkDropZone.Inside :
                    ratio < .5 ? BookmarkDropZone.Before : BookmarkDropZone.After);
                if (open && zone == BookmarkDropZone.After) zone = BookmarkDropZone.FirstChild;
                if (!library.CanDropBookmark(drag.Node, target, zone)) { ClearAim(); return; }
                if (commit)
                {
                    ClearAim();
                    if (!library.DropBookmark(drag.Node, target, zone)) return;
                    if (zone == BookmarkDropZone.Inside && target != null) library.ExpandedBookmarkFolders.Add(target.Path);
                    owner.BookmarksChanged();
                }
                else
                {
                    var folded = !open && fixedZone == null && zone == BookmarkDropZone.Inside ? target : null;
                    if (marker != outline || springFolder != folded)
                    {
                        ClearAim();
                        marker = outline;
                        springFolder = folded;
                        if (folded != null) spring.Start();
                    }
                    outline.BorderThickness = zone switch
                    {
                        BookmarkDropZone.Before => new Thickness(0, 2, 0, 0),
                        BookmarkDropZone.After or BookmarkDropZone.FirstChild => new Thickness(0, 0, 0, 2),
                        _ => new Thickness(1)
                    };
                }
                args.Effects = DragDropEffects.Move;
            }
            element.DragOver += (_, args) => Land(args, commit: false);
            element.Drop += (_, args) => Land(args, commit: true);
            element.DragLeave += (_, _) => { if (marker == outline) ClearAim(); };
        }
    }
}
