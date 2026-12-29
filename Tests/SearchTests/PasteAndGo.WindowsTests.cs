namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseStartTabPaste(App app, string origin, CancellationToken token, bool systemClipboard = false)
    {
        var space = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N") };
        var window = app.OpenWindow(new WindowSession { Spaces = [space], SpaceId = space.Id }, show: false);
        var url = origin + "/address-paste?from=menu#place";
        uint? written = null;
        try
        {
            window.ShowInTaskbar = false;
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = window.Top = -30000;
            window.Show();
            var blank = window.Active!;
            var count = space.Tabs.Count;
            if (!systemClipboard) window.AddressClipboard = () => new DataObject(DataFormats.UnicodeText, url);
            window.Activate();
            window.FocusAddress(true);
            await Idle(window, token);
            var editor = AddressEditor(window);
            editor.Text = "q";
            if (systemClipboard)
            {
                var before = GetClipboardSequenceNumber();
                Check(CountClipboardFormats() == 0 && GetClipboardSequenceNumber() == before,
                    "The opt-in paste check needs an empty Windows clipboard.");
                var data = AddressFieldMenu.LinkData(new Uri(url));
                data.SetData(DataFormats.UnicodeText, "Local fixture");
                Clipboard.SetDataObject(data, true);
                written = GetClipboardSequenceNumber();
                Check(written != before, "The native URL was placed on the Windows clipboard.");
            }
            var menu = editor.ContextMenu;
            menu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent));
            var item = menu.Items.OfType<MenuItem>().Single(entry => Equals(entry.Header, "Paste and Go"));
            Check(item.Visibility == Visibility.Visible && editor.Text == "q" && blank.Url == Address.Blank,
                $"Opening the start tab menu leaves the draft in place (active={window.IsActive}, focus={editor.IsKeyboardFocused}).");
            Check(written == null || GetClipboardSequenceNumber() == written, "The fixture still owns the URL.");
            item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Check(window.Active == blank && blank.Url == url && blank.Draft == "" && space.Tabs.Count == count,
                "Paste and Go replaces the draft in the same start tab.");
            await WaitFor(window.GetPage(blank), url, token);
        }
        finally
        {
            if (written != null && GetClipboardSequenceNumber() == written) Clipboard.Clear();
            window.CloseRequested();
        }
    }

    private static void ExerciseAddressPasteMenu()
    {
        var editor = new TextBox { Text = "q" };
        var ordinary = new TextBox();
        var scope = new StackPanel();
        FocusManager.SetIsFocusScope(scope, true);
        scope.Children.Add(editor);
        scope.Children.Add(ordinary);
        FocusManager.SetFocusedElement(scope, editor);

        var reads = 0;
        var current = true;
        var visits = new List<string>();
        IDataObject? clipboard = null;
        AddressFieldMenu.Attach(editor, () => current, target => visits.Add(Address.ForCopy(target)), () =>
        {
            reads++;
            return clipboard;
        });
        var menu = editor.ContextMenu;
        void OpenMenu() => menu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent));
        Check(!menu.HasItems && reads == 0, "Opening the field creates no commands and does not read the clipboard.");
        var prepared = ((AddressFieldMenu.EditorMenu)menu).Prepare();
        var go = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Paste and Go"));
        void InvokeGo() => go.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

        Check(reads == 0 && go == prepared && go.Visibility == Visibility.Collapsed && ordinary.ContextMenu == null &&
            menu.Items.OfType<MenuItem>().Any(item => item.Command == ApplicationCommands.Paste &&
                item.CommandTarget == editor), "Only the address editor adds Paste and Go and still offers ordinary Paste.");

        const string url = "https://xn--r8jz45g.jp:8443/path?q=%41#here";
        clipboard = AddressFieldMenu.LinkData(new Uri("https://user:password@例え.jp:8443/path?q=%41#here"));
        Check(Equals(clipboard.GetData(DataFormats.UnicodeText), url), "Dragged address text carries the full link without credentials.");
        clipboard.SetData(DataFormats.UnicodeText, "Link title");
        OpenMenu();
        Check(go.Visibility == Visibility.Visible && reads == 1 && visits.Count == 0 && editor.Text == "q",
            "The menu recognizes a native Windows URL payload without changing the address draft.");
        InvokeGo();
        Check(reads == 2 && visits.SequenceEqual([url]), "The action re-reads the native URL and opens it once.");

        clipboard = new DataObject(DataFormats.UnicodeText, " example.test/path?q=go#here\r\n");
        OpenMenu();
        Check(go.Visibility == Visibility.Visible, "The menu accepts a copied website without a scheme.");
        InvokeGo();
        Check(visits.LastOrDefault() == "https://example.test/path?q=go#here", "The action keeps the bare website's query and fragment.");
        clipboard = new DataObject(DataFormats.UnicodeText, "words to look up");
        InvokeGo();
        OpenMenu();
        Check(go.Visibility == Visibility.Collapsed && visits.Count == 2, "Invalid clipboard text hides the action and defeats a stale click.");

        clipboard = new DataObject(DataFormats.UnicodeText, "https://example.test/other");
        OpenMenu();
        var atOpen = reads;
        FocusManager.SetFocusedElement(scope, ordinary);
        InvokeGo();
        FocusManager.SetFocusedElement(scope, editor);
        current = false;
        InvokeGo();
        Check(reads == atOpen && visits.Count == 2, "A stale editor or focus change prevents both navigation and a clipboard read.");
    }
}
