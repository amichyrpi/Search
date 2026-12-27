using System.Windows.Automation;

namespace Search.Windows;

internal sealed partial class BrowserWindow
{
    private static string BookmarkCount(int count) => count == 1 ? "1 bookmark" : $"{count:N0} bookmarks";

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
        var library = Library;
        var name = Design.Entry("Folder name", "New folder");
        BookmarkForm("New folder", name, null, parent, target => library.AddBookmarkFolder(name.Text, target) != null);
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

    private void FillBookmarks(StackPanel list, string filter, BookmarkManagerDrag drag, int visible = 0)
    {
        list.Children.Clear();
        var library = Library;
        var filtering = !string.IsNullOrWhiteSpace(filter);
        var entries = filtering ? library.MatchBookmarks(filter).ToArray() : library.BookmarkTree();
        if (entries.Count == 0)
        {
            list.Children.Add(Design.Text(filtering ? "No matches" : "Nothing here yet", "Muted"));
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
        var index = 0;
        var endTarget = new Border { Height = 14, Background = Brushes.Transparent };
        void More()
        {
            list.Children.Remove(endTarget);
            var end = Math.Min(Math.Max(index + 100, visible), rows.Count);
            while (index < end)
            {
                var (node, depth) = rows[index++];
                var content = new DockPanel();
                var icon = BookmarkIcon(node, inline: true);
                icon.Margin = new Thickness(0, 0, 7, 0);
                content.Children.Add(icon);
                var text = new StackPanel();
                var name = Design.Text(node.Label);
                name.TextTrimming = TextTrimming.CharacterEllipsis;
                text.Children.Add(name);
                if (node.Site is { } site)
                {
                    var detail = Design.Text(Address.Display(site.Url), "Muted", 11.5);
                    detail.TextTrimming = TextTrimming.CharacterEllipsis;
                    text.Children.Add(detail);
                }
                content.Children.Add(text);
                var outline = filtering ? null : new Border { IsHitTestVisible = false };
                var row = Design.Button(outline == null ? content : new Grid { Children = { content, outline } }, node.Label, () =>
                {
                    if (!BookmarkIsCurrent(library, node)) return;
                    if (node.Site != null) { PickBookmark(node.Site); return; }
                    if (filtering) { Design.ShowMenu(content, BookmarkMenu(node.Children)); return; }
                    library.ToggleBookmarkFolder(node.Path);
                    BookmarksChanged();
                });
                row.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                row.Padding = new Thickness(5 + Math.Min(depth, 9) * 13, 5, 5, 5);
                row.DataContext = node;
                row.ContextMenu = BookmarkActions(node);
                BookmarkMiddleClick(row, node);
                row.PreviewKeyDown += (_, args) =>
                {
                    if (args.Key != Key.F2 || !BookmarkIsCurrent(library, node)) return;
                    args.Handled = true;
                    if (node.Site is { } site) EditBookmark(site);
                    else RenameBookmarkFolder(node);
                };
                if (outline != null) drag.AddRow(row, outline, library, node);
                list.Children.Add(row);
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
    }

    private sealed class BookmarkManagerDrag
    {
        private const string Format = "Search.Windows.Bookmark";
        private readonly BrowserWindow owner;
        private (Library Library, BookmarkNode Node, string Token)? active;

        internal BookmarkManagerDrag(BrowserWindow owner, ScrollViewer scroll)
        {
            this.owner = owner;
            scroll.PreviewDragOver += (_, args) =>
            {
                if (active == null) return;
                var y = args.GetPosition(scroll).Y;
                if (y < 20) scroll.LineUp();
                else if (y > scroll.ActualHeight - 20) scroll.LineDown();
            };
        }

        internal void AddRow(Button row, Border outline, Library library, BookmarkNode node)
        {
            Point? start = null;
            row.PreviewMouseLeftButtonDown += (_, args) => start = args.GetPosition(row);
            row.PreviewMouseLeftButtonUp += (_, _) => start = null;
            row.MouseLeave += (_, _) => start = null;
            row.PreviewMouseMove += (_, args) =>
            {
                if (start is not { } origin || active != null || args.LeftButton != MouseButtonState.Pressed) return;
                var travel = args.GetPosition(row) - origin;
                if (Math.Abs(travel.X) < SystemParameters.MinimumHorizontalDragDistance &&
                    Math.Abs(travel.Y) < SystemParameters.MinimumVerticalDragDistance) return;
                start = null;
                if (!owner.BookmarkIsCurrent(library, node)) return;
                var token = Guid.NewGuid().ToString("N");
                active = (library, node, token);
                row.ReleaseMouseCapture();
                try { DragDrop.DoDragDrop(row, new DataObject(Format, token), DragDropEffects.Move); }
                finally { active = null; }
            };
            AddTarget(row, outline, library, node);
        }

        internal void AddTarget(FrameworkElement element, Border outline, Library library, BookmarkNode? target)
        {
            Design.Use(outline, Border.BorderBrushProperty, "Ink");
            element.AllowDrop = true;
            void Land(DragEventArgs args, bool commit)
            {
                outline.BorderThickness = new Thickness(0);
                args.Effects = DragDropEffects.None;
                args.Handled = true;
                if (active is not { } drag || drag.Library != library || owner.Library != library ||
                    args.Data.GetData(Format, autoConvert: false) as string != drag.Token) return;
                var ratio = args.GetPosition(element).Y / Math.Max(1, element.ActualHeight);
                var zone = target is { IsFolder: true } && ratio >= .25 && ratio < .75 ? BookmarkDropZone.Inside :
                    ratio < .5 ? BookmarkDropZone.Before : BookmarkDropZone.After;
                if (!library.CanDropBookmark(drag.Node, target, zone)) return;
                if (commit)
                {
                    if (!library.DropBookmark(drag.Node, target, zone)) return;
                    if (zone == BookmarkDropZone.Inside && target != null) library.ExpandedBookmarkFolders.Add(target.Path);
                    owner.BookmarksChanged();
                }
                else outline.BorderThickness = zone switch
                {
                    BookmarkDropZone.Before => new Thickness(0, 2, 0, 0),
                    BookmarkDropZone.After => new Thickness(0, 0, 0, 2),
                    _ => new Thickness(1)
                };
                args.Effects = DragDropEffects.Move;
            }
            element.DragOver += (_, args) => Land(args, commit: false);
            element.Drop += (_, args) => Land(args, commit: true);
            element.DragLeave += (_, _) => outline.BorderThickness = new Thickness(0);
        }
    }
}
