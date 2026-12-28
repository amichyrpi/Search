using System.Windows.Automation;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseSideDividers(App app, CancellationToken token)
    {
        var prefs = app.Prefs;
        var saved = (prefs.Layout, prefs.Sidebar, prefs.SidebarWidth, prefs.ShowBookmarksBar, prefs.BookmarksInSidebar,
            prefs.ListPins, prefs.PinFolders, prefs.HideSidebarUntilHover, prefs.Narrowed, prefs.BookmarksNewTabOnly);
        prefs.Layout = TabLayout.Sidebar;
        prefs.Sidebar = SidebarState.Full;
        prefs.SidebarWidth = 250;
        prefs.ShowBookmarksBar = prefs.ListPins = prefs.PinFolders = true;
        prefs.HideSidebarUntilHover = prefs.Narrowed = prefs.BookmarksNewTabOnly = false;
        try
        {
            await ExerciseLooseRow(app, token);
            foreach (var (marks, squares, rows, group, folder, count) in new[]
            {
                (false, 0, 0, false, false, 0), (true, 0, 0, false, false, 1),
                (false, 1, 0, false, false, 1), (true, 1, 0, false, false, 1),
                (true, 2, 0, false, false, 1), (false, 0, 1, false, false, 1),
                (true, 0, 1, false, false, 2), (true, 1, 1, false, false, 2),
                (true, 1, 0, true, false, 2), (true, 1, 0, false, true, 2),
                (true, 0, 0, false, true, 1)
            })
            {
                prefs.BookmarksInSidebar = marks;
                var profile = "Profile-" + Guid.NewGuid().ToString("N");
                app.Library(profile).AddBookmark("Site", "https://bookmark.example/");
                var blank = new Tab();
                var section = new TabGroup { PinFolder = folder, Name = "Work" };
                var space = new Workspace { Profile = profile, ActiveId = blank.Id, Tabs = [blank,
                    new Tab { Url = "https://loose.example/" },
                    new Tab { Url = "https://second.example/", GroupId = group ? section.Id : null }] };
                if (group || folder) space.Groups.Add(section);
                for (int i = 0; i < squares + rows; i++)
                    space.Tabs.Add(new Tab { Url = $"https://pin{i}.example/", Pinned = true, PinnedAsRow = i >= squares });
                var window = app.OpenWindow(new WindowSession { SpaceId = space.Id, Spaces = [space] }, show: false);
                window.ShowActivated = window.ShowInTaskbar = false;
                window.WindowStartupLocation = WindowStartupLocation.Manual;
                window.Left = window.Top = -30000;
                try
                {
                    window.Show();
                    await Idle(window, token);
                    window.UpdateLayout();
                    var rules = VisualChildren(window).OfType<FrameworkElement>()
                        .Where(item => item.IsVisible && item.ActualHeight > 0 &&
                            AutomationProperties.GetAutomationId(item) is "SidebarBookmarksDivider" or "PinnedRowsDivider")
                        .Select(item => item.TranslatePoint(default, window).Y).Order().ToArray();
                    Check(rules.Length == count && (count < 2 || rules[1] - rules[0] > 20),
                        $"Separated rules for marks={marks}, squares={squares}, rows={rows}, group={group}, folder={folder}: expected {count}, got [{string.Join(", ", rules)}].");
                }
                finally { window.CloseRequested(); }
            }
        }
        finally
        {
            (prefs.Layout, prefs.Sidebar, prefs.SidebarWidth, prefs.ShowBookmarksBar, prefs.BookmarksInSidebar,
                prefs.ListPins, prefs.PinFolders, prefs.HideSidebarUntilHover, prefs.Narrowed, prefs.BookmarksNewTabOnly) = saved;
        }
    }
}
