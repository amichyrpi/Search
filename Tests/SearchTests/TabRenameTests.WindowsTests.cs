namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseTabRename(App app, string origin, CancellationToken token)
    {
        var p = app.Prefs;
        var before = (p.Layout, p.Sidebar, p.Narrowed, p.HideSidebarUntilHover, p.ListPins, p.ListedPinTiles);
        var pin = new Tab { Pinned = true, Url = origin + "/rename-pin", Title = "Pinned", Name = "My pin" };
        var loose = new Tab { Name = "Loose" };
        var space = new Workspace { Tabs = [pin, loose], ActiveId = loose.Id };
        var window = app.OpenWindow(new WindowSession { SpaceId = space.Id, Spaces = [space] }, show: false);
        try
        {
            p.Layout = TabLayout.AcrossTop;
            p.Sidebar = SidebarState.Full;
            p.Narrowed = p.HideSidebarUntilHover = p.ListPins = p.ListedPinTiles = false;
            window.ShowActivated = false;
            window.Show();
            await Layout(true, true);
            await Edit(pin, "Across", Key.Enter);
            Check(pin.Name == "Across", "Rename edits the pinned tab in the strip.");
            p.Layout = TabLayout.Sidebar;
            await Layout(true, false);
            await Edit(loose, "Cancel this", Key.Escape);
            Check(loose.Name == "Loose", "Escape discards the rename.");
            p.ListPins = pin.PinnedAsRow = true;
            await Layout(true, true);
            await Edit(pin, "  ", Key.Enter);
            Check(pin.Name == null, "Clearing a listed pin restores its page title.");
            p.ListedPinTiles = true;
            await Layout(true, false);
            p.ListedPinTiles = false;
            p.Sidebar = SidebarState.Icons;
            await Layout(false, false);
        }
        finally
        {
            window.CloseRequested();
            (p.Layout, p.Sidebar, p.Narrowed, p.HideSidebarUntilHover, p.ListPins, p.ListedPinTiles) = before;
        }

        async Task Layout(bool canEditLoose, bool canEditPin)
        {
            window.RefreshPreferences();
            await Idle(window, token);
            Check((window.RenameRow(loose) != null) == canEditLoose && (window.RenameRow(pin) != null) == canEditPin,
                $"Rename must have a title to edit in {p.Layout}, {p.Sidebar}, listed={p.ListPins}.");
        }

        async Task Edit(Tab tab, string value, Key key)
        {
            window.RenameFromMenu(tab);
            await Idle(window, token);
            var editor = window.TabNameEditor ?? throw new InvalidOperationException("Rename did not open a field.");
            Check(editor.IsVisible && editor.ActualWidth >= 40 && editor.Text == tab.Label,
                "Rename starts with the displayed name and room to type.");
            editor.Text = value;
            editor.CaretIndex = value.Length;
            editor.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, Environment.TickCount,
                editor, null) { RoutedEvent = Keyboard.LostKeyboardFocusEvent });
            await Idle(window, token);
            Check(window.TabNameEditor == editor && editor.Text == value && editor.CaretIndex == value.Length,
                "A transient focus loss neither saves the name nor resets the draft caret.");
            editor.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window)!,
                Environment.TickCount, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            await Idle(window, token);
            Check(window.TabNameEditor == null, "Commit or cancellation releases the editor.");
        }
    }
}
