namespace Search.Windows;

internal static partial class SmokeTest
{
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
        var go = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Paste and Go"));
        void OpenMenu() => menu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent));
        void InvokeGo() => go.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

        Check(reads == 0 && ordinary.ContextMenu == null &&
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
