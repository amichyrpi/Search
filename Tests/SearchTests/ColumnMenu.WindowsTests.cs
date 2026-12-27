using System.Windows.Automation;
using System.Windows.Interop;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseColumnMenu(App app, string origin, CancellationToken token)
    {
        Check(BrowserWindow.ColumnPasteTarget(" example.test/docs ")?.AbsoluteUri == "https://example.test/docs" &&
            BrowserWindow.ColumnPasteTarget(origin)?.AbsoluteUri.TrimEnd('/') == origin,
            "The empty-area menu pastes complete URLs and bare domains.");
        foreach (var value in new[] { "", "text with a dot.example", "localhost", ".example.test", "file:///C:/test", "javascript:alert(1)", "https://user:pass@example.test/" })
            Check(BrowserWindow.ColumnPasteTarget(value) == null, "The column menu does not offer a search or local-file paste.");

        var saved = (app.Prefs.UsesSpaces, app.Prefs.PinFolders, app.Prefs.Layout, app.Prefs.Sidebar);
        app.Prefs.UsesSpaces = app.Prefs.PinFolders = true;
        app.Prefs.Layout = TabLayout.Sidebar;
        app.Prefs.Sidebar = SidebarState.Full;
        var profile = "Profile-" + Guid.NewGuid().ToString("N");
        var first = new Workspace { Name = "Research", Profile = profile, SeparateSignIns = true };
        var next = new Workspace { Name = "Reference", Profile = profile };
        var window = app.OpenWindow(new WindowSession { Spaces = [first, next], SpaceId = first.Id });
        try
        {
            await Idle(window, token);
            var menu = window.MakeColumnMenu(strip: false, copied: origin + "/column-menu");
            var strip = window.MakeColumnMenu(strip: true, copied: "words to search");
            string[] Labels(ContextMenu value) => value.Items.OfType<MenuItem>().Select(item => (string)item.Header).ToArray();
            Check(Labels(menu).Contains("New Folder") && Labels(menu).Contains("New Live Folder…") &&
                Labels(menu).Contains("Sidebar Settings…") && Labels(menu).Contains("Convert “Research” to Folder…"),
                "The empty sidebar offers folder, conversion and settings commands.");
            Check(Labels(strip).Contains("Tab Settings…") && !Labels(strip).Contains("New Folder") &&
                !Labels(strip).Contains("Paste and Go"), "The empty strip offers tab settings and omits column-only entries.");
            Check(menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Reopen Closed Tab")).InputGestureText == "Ctrl+Shift+T",
                "The reopen command shows the configured shortcut.");
            Check(VisualChildren(window).OfType<FrameworkElement>()
                .Any(element => element.ContextMenu is { } anchor &&
                    AutomationProperties.GetAutomationId(anchor) == "EmptySidebarMenu"),
                "The rendered sidebar retains a context menu entry point.");
            var paste = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Paste and Go"));
            paste.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            var tab = window.Active!;
            Check(tab.Url == origin + "/column-menu", "Paste and Go opens the address in a new foreground tab.");
            await WaitFor(window.GetPage(tab), "/column-menu", token);

            var library = app.Library(profile);
            var options = app.Runtime.CreateCoreWebView2ControllerOptions();
            options.ProfileName = first.SignInStore(profile);
            var controller = await app.Runtime.CreateCoreWebView2ControllerAsync(new WindowInteropHelper(window).Handle, options)
                .WaitAsync(token);
            controller.IsVisible = false;
            var deleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            controller.CoreWebView2.Profile.Deleted += (_, _) => deleted.TrySetResult();
            try
            {
                Check(await window.ConvertActiveSpaceToFolder() && window.ActiveProfileSpace.Id == next.Id &&
                    window.SpaceRows.All(row => row.Id != first.Id), "Conversion keeps the folder before removing the old space.");
                await deleted.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            }
            finally
            {
                if (!deleted.Task.IsCompleted) controller.Close();
            }
            Check(await window.BrowserProfile() is { } remaining && remaining.ProfileName == profile,
                "The old separate store was erased while the profile’s shared store remains usable.");
            Check(library.BookmarkTree().First().Label == "Research" &&
                library.BookmarkTree().First().Children.Single().Site?.Url == tab.Url,
                "The converted bookmarks live at the front of the profile's bookmarks.");
            var file = Path.Combine(app.DataPath, "space-conversion.txt");
            await File.WriteAllTextAsync(file, "A local bookmark", token);
            var fileAddress = new Uri(file).AbsoluteUri;
            window.OpenTab(fileAddress);
            Check(await window.ConvertActiveSpaceToFolder() && window.ActiveProfileSpace.Id == next.Id &&
                library.BookmarkTree().First().Label == "Reference", "Converting the last space keeps it open and saves the folder.");
            var folder = library.BookmarkTree().First();
            Check(window.ConvertBookmarkFolderToSpace(library, folder, "Recovered reference") &&
                window.ActiveProfileSpace.Name == "Recovered reference" &&
                window.ActiveProfileSpace.Tabs.Any(t => t.PinnedAsRow && t.PinHome == fileAddress) &&
                !library.BookmarkTree().Any(node => node.Path == folder.Path),
                "A local file round trips into a pinned row before the source folder is removed.");
        }
        finally
        {
            window.CloseRequested();
            (app.Prefs.UsesSpaces, app.Prefs.PinFolders, app.Prefs.Layout, app.Prefs.Sidebar) = saved;
        }
    }
}
