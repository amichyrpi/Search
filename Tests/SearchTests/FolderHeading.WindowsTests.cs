using System.Windows.Automation;
using System.Windows.Threading;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static void CheckIconFolder(Button row, bool collapsed)
    {
        FrameworkElement Part(string name) => VisualChildren(row).OfType<FrameworkElement>()
            .Single(item => AutomationProperties.GetAutomationId(item) == name);
        var arrow = Part("SectionDisclosure");
        var mark = Part("FolderMark");
        var center = mark.TranslatePoint(new Point(mark.ActualWidth / 2, mark.ActualHeight / 2), row);
        Check(row.ActualHeight == Metrics.iconTile && row.ActualWidth == Metrics.iconTile &&
            Math.Abs(center.X - row.ActualWidth / 2) <= 1 && Math.Abs(center.Y - row.ActualHeight / 2) <= 1 &&
            !VisualChildren(row).OfType<TextBlock>().Any(label => label.IsVisible && label.Text.Length > 0),
            "An icon-only folder has a centered folder glyph in a full tile, without a text abbreviation.");
        Check(((RotateTransform)arrow.RenderTransform).GetAnimationBaseValue(RotateTransform.AngleProperty)
                .Equals(collapsed ? -90d : 0d) && mark.Width == (collapsed ? 15 : 12),
            $"The compact folder and disclosure must agree (collapsed={collapsed}, angle={((RotateTransform)arrow.RenderTransform).Angle}, width={mark.Width}).");
    }

    private static async Task ExerciseFolderHeadings(App app, CancellationToken token)
    {
        var prefs = app.Prefs;
        var saved = (prefs.Layout, prefs.Sidebar, prefs.NarrowsToIcons, prefs.HideSidebarUntilHover,
            prefs.ListPins, prefs.PinFolders, prefs.ArcSidebar, prefs.RoomyTabs, prefs.ShowBookmarksBar, prefs.BookmarksInSidebar);
        prefs.Layout = TabLayout.Sidebar;
        prefs.Sidebar = SidebarState.Full;
        prefs.NarrowsToIcons = prefs.HideSidebarUntilHover = false;
        prefs.ListPins = prefs.PinFolders = prefs.RoomyTabs = true;
        prefs.ShowBookmarksBar = prefs.BookmarksInSidebar = true;
        prefs.ArcSidebar = false;

        var outer = new TabGroup { PinFolder = true, Name = "Reading", Collapsed = true };
        var inner = new TabGroup { PinFolder = true, Name = "Today", ParentId = outer.Id };
        var group = new TabGroup { Name = "Notes" };
        var active = new Tab { Url = Address.Blank };
        var member = new Tab { Url = "https://example.invalid/notes", Title = "Note", GroupId = group.Id };
        var profile = "Profile-" + Guid.NewGuid().ToString("N");
        var library = app.Library(profile);
        library.AddBookmarkFolder("Reference");
        library.AddBookmark("Example", "https://example.invalid/", "Reference");
        var space = new Workspace { Profile = profile, Tabs = [active, member], ActiveId = active.Id, Groups = [outer, inner, group] };
        var window = app.OpenWindow(new WindowSession { SpaceId = space.Id, Spaces = [space] }, show: false);
        window.ShowActivated = false;
        window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -30000;
        window.Show();

        try
        {
            await Ready();
            var folderHeading = RequiredHeading(outer);
            var groupHeading = RequiredHeading(group);
            Check(folderHeading.ActualHeight == 36 && groupHeading.ActualHeight == 24 &&
                Disclosure(groupHeading).Visibility == Visibility.Hidden,
                "Roomy folder rows retain tab height and group headings reserve their hover disclosure.");
            Check(Heading(inner) is null && AutomationProperties.GetItemStatus(folderHeading) == "Collapsed folder",
                "A collapsed folder exposes its state and hides its nested heading.");

            CheckFolders(folderHeading, collapsed: true);
            Click(folderHeading);
            Check(!outer.Collapsed, "The first click opens the pin folder immediately.");
            await Ready();
            DoubleClick(RequiredHeading(outer));
            await Ready();
            folderHeading = RequiredHeading(outer);
            groupHeading = RequiredHeading(group);
            var field = window.TabNameEditor ?? throw new InvalidOperationException("The folder double-click did not start renaming.");
            Check(outer.Collapsed && field.Text == "Reading" && VisualChildren(folderHeading).Contains(field),
                "Double-click opens the name field in a full folder heading and keeps its disclosure state.");
            field.Text = "  Reading list  ";
            Press(field, Key.Enter);
            Check(outer.Name == "Reading list" && window.TabNameEditor == null &&
                AutomationProperties.GetName(folderHeading) == outer.Name, "Enter saves the trimmed name and updates its accessible label.");

            Press(groupHeading, Key.F2);
            field = window.TabNameEditor ?? throw new InvalidOperationException("F2 did not start group renaming.");
            field.Text = "Discard this";
            Press(field, Key.Escape);
            Check(group.Name == "Notes" && !group.Collapsed && window.TabNameEditor == null,
                "F2 edits the group name and Escape cancels the draft.");

            Press(folderHeading, Key.Right);
            await Ready();
            var nestedHeading = RequiredHeading(inner);
            var expanded = RequiredHeading(outer);
            Check(!outer.Collapsed && nestedHeading.AllowDrop && AutomationProperties.GetItemStatus(expanded) == "Expanded folder" &&
                ((RotateTransform)Disclosure(expanded).RenderTransform).GetAnimationBaseValue(RotateTransform.AngleProperty) is 0d,
                "Right expands the folder, restores nested drop targets and points the disclosure down.");
            Click(BookmarkHeading());
            Check(library.SideExpandedBookmarkFolders.Contains("Reference"), "The bookmark folder opens on the same click.");
            await Ready();
            CheckFolders(expanded, collapsed: false);
            var outerTitle = Title(expanded, outer.Name);
            var innerTitle = Title(nestedHeading, inner.Name);
            Check(Math.Abs(innerTitle.TranslatePoint(new Point(), nestedHeading).X -
                outerTitle.TranslatePoint(new Point(), expanded).X - 14) < .1,
                "Folders indent their title by fourteen DIPs per level.");

            prefs.ArcSidebar = true;
            prefs.RoomyTabs = false;
            window.RefreshPreferences();
            await Ready();
            expanded = RequiredHeading(outer);
            Check(expanded.ActualHeight == 28 && VisualChildren(expanded).Concat(VisualChildren(BookmarkHeading())).All(item =>
                AutomationProperties.GetAutomationId(item) != "SectionDisclosure"),
                "The Arc folder layout uses its folder mark and the regular tab height.");

            outer.Collapsed = inner.Collapsed = true;
            window.CreatePinFolder(inner);
            await Ready();
            var created = space.Groups.Single(folder => folder.ParentId == inner.Id);
            field = window.TabNameEditor ?? throw new InvalidOperationException("The nested folder name is missing.");
            Check(!outer.Collapsed && !inner.Collapsed && VisualChildren(RequiredHeading(created)).Contains(field),
                "Creating a nested folder reveals its inline name field even when its ancestors were collapsed.");
            field.Text = "Discard this name";
            Press(field, Key.Escape);
            Check(created.Name == "New Folder" && window.TabNameEditor == null,
                "Escape keeps the newly created folder and discards the edited name.");

            prefs.Sidebar = SidebarState.Icons;
            window.RefreshPreferences();
            await Ready();
            var compact = RequiredHeading(outer);
            CheckIconFolder(compact, collapsed: false);
            CheckIconFolder(BookmarkHeading(), collapsed: true);
            Check(AutomationProperties.GetName(compact) == "Reading list" &&
                Title(RequiredHeading(group), "N").FontSize == 9.5,
                "The full folder name stays accessible and regular tab groups keep their initials.");
            Click(compact);
            Check(outer.Collapsed, "Icon folders also fold on the first click.");
            await Ready();
            CheckIconFolder(RequiredHeading(outer), collapsed: true);
            Check(Heading(inner) == null, "Folding the tile hides nested folder tiles.");
            Press(RequiredHeading(outer), Key.Right);
            await Ready();
            CheckIconFolder(RequiredHeading(outer), collapsed: false);
            CheckIconFolder(RequiredHeading(inner), collapsed: false);
        }
        finally
        {
            window.CloseRequested();
            (prefs.Layout, prefs.Sidebar, prefs.NarrowsToIcons, prefs.HideSidebarUntilHover,
                prefs.ListPins, prefs.PinFolders, prefs.ArcSidebar, prefs.RoomyTabs, prefs.ShowBookmarksBar, prefs.BookmarksInSidebar) = saved;
        }

        Task Ready() => window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle, token).Task;
        Button RequiredHeading(TabGroup item) =>
            Heading(item) ?? throw new InvalidOperationException($"Missing heading for {item.Name}.");
        Button? Heading(TabGroup item) => VisualChildren(window).OfType<Button>().SingleOrDefault(row =>
            AutomationProperties.GetAutomationId(row) == "SectionHeading-" + item.Id);
        Button BookmarkHeading() => VisualChildren(window).OfType<Button>().Single(row =>
            AutomationProperties.GetName(row) == "Reference" && row.DataContext is BookmarkNode);
        void CheckFolders(Button pin, bool collapsed)
        {
            var bookmark = BookmarkHeading();
            foreach (var row in new[] { pin, bookmark })
            {
                var arrow = Disclosure(row);
                var turn = (RotateTransform)arrow.RenderTransform;
                var mark = VisualChildren(row).OfType<FrameworkElement>().Single(item =>
                    AutomationProperties.GetAutomationId(item) == "FolderMark");
                Check(arrow.Width == 10 && arrow.Margin.Right == 6 &&
                    (double)turn.GetAnimationBaseValue(RotateTransform.AngleProperty) == (collapsed ? -90 : 0) &&
                    mark.Width == (collapsed ? 17 : 17 * .8),
                    "Pin and bookmark folders use the same disclosure, angle and roomy folder mark.");
            }
            var label = Title(pin, outer.Name);
            var other = Title(bookmark, "Reference");
            Check(Math.Abs(label.TranslatePoint(default, pin).X - other.TranslatePoint(default, bookmark).X) <= .5 &&
                label.FontSize == other.FontSize && label.FontWeight == other.FontWeight && label.Foreground == other.Foreground,
                "The two folder labels align and share their typography and color.");
        }
        static FrameworkElement Disclosure(Button row) => VisualChildren(row).OfType<FrameworkElement>().Single(item =>
            AutomationProperties.GetAutomationId(item) == "SectionDisclosure");
        static TextBlock Title(Button row, string text) => VisualChildren(row).OfType<TextBlock>().Single(item => item.Text == text);
        static void Click(Button row) => PlainInput(() => row.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
        static void DoubleClick(Button row) => row.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
            { RoutedEvent = Control.PreviewMouseDoubleClickEvent });
        void Press(UIElement element, Key key) => PlainInput(() => element.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,
            PresentationSource.FromVisual(window)!, Environment.TickCount, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent }));
    }
}
