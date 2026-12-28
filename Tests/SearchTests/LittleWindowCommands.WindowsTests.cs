using System.Windows.Automation;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseLittleCommands(BrowserWindow preview, BrowserWindow behind, App app,
        TabPage page, CancellationToken token)
    {
        var commands = new[] { "closeWindow", "print", "file.savePage", "file.exportPDF", "edit.copyCleanLink",
            "paste", "tabs.mute", "reader", "view.dusk", "bookmark", "find", "duplicate", "pip" };
        Check(commands.All(id => preview.Shortcuts.Any(command => command.Id == id)),
            "Every Little page command is present in the shortcut editor.");
        const ModifierKeys chord = ModifierKeys.Control | ModifierKeys.Shift;
        var active = behind.Active;
        var tabs = behind.CurrentTabs.ToArray();
        var prefs = app.Prefs;
        var oldBinding = prefs.Shortcuts.GetValueOrDefault("newTab");
        var spaces = prefs.UsesSpaces;
        var title = VisualChildren(preview).OfType<Grid>().Single(grid => grid.Name == "LittleTitleBar");
        bool HitsTitle(double x, double y) => preview.InputHitTest(new Point(x, y)) == title;
        // Windows caption buttons occupy 138 DIPs, so sample the empty
        // line just past the buttons instead of a fixed macOS offset.
        var empty = title.TranslatePoint(new Point(4, title.ActualHeight / 2), preview);
        var middle = title.TranslatePoint(new Point(title.ActualWidth / 2, title.ActualHeight / 2), preview);
        Check(HitsTitle(middle.X, middle.Y) && HitsTitle(empty.X, empty.Y) && !HitsTitle(preview.ActualWidth - 40, 17) &&
            !HitsTitle(middle.X, preview.ActualHeight / 2),
            "The site and empty line drag the window. Open in and the page keep their own clicks.");
        try
        {
            Check(preview.RunShortcut(Key.O, chord) && preview.LittleMenuOpen &&
                !HitsTitle(middle.X, middle.Y) && preview.RunShortcut(Key.Down, ModifierKeys.None),
                "The spaces menu takes the arrows and prevents a title-bar drag.");
            Check(preview.RunShortcut(Key.O, chord) && !preview.LittleMenuOpen && HitsTitle(middle.X, middle.Y),
                "The same chord closes the menu and restores title-bar hit testing.");
            Check(preview.RunShortcut(Key.O, chord) && preview.RunShortcut(Key.Enter, ModifierKeys.None) &&
                !preview.LittleMenuOpen && !preview.IsClosed, "Reopening the menu clears the previously marked space.");
            prefs.UsesSpaces = false;
            Check(!preview.RunShortcut(Key.O, chord) && !preview.LittleMenuOpen,
                "Ctrl+Shift+O has no Little menu while spaces are disabled.");
            prefs.UsesSpaces = true;
            prefs.Shortcuts["newTab"] = "Ctrl+Shift+O";
            Check(!preview.RunShortcut(Key.O, chord) && !preview.LittleMenuOpen,
                "A custom shortcut takes precedence over the spaces menu.");
        }
        finally
        {
            prefs.UsesSpaces = spaces;
            if (oldBinding == null) prefs.Shortcuts.Remove("newTab");
            else prefs.Shortcuts["newTab"] = oldBinding;
        }

        Check(preview.RunShortcut(Key.P, ModifierKeys.Control) && preview.RunShortcut(Key.F, ModifierKeys.Control) &&
            preview.RunShortcut(Key.D, ModifierKeys.Control) && preview.RunShortcut(Key.P, chord),
            "Print, find, duplicate and float are handled by the preview.");
        await Idle(preview, token);
        Check(preview.PrintedLittleTab == page.Tab.Id && behind.PrintedLittleTab == null &&
            preview.CurrentTabs.Single() == page.Tab && !page.InPicture,
            "Printing targets the preview and unsupported commands cannot affect another page.");

        var library = preview.Library;
        var url = page.Tab.Url;
        var note = VisualChildren(preview).OfType<CapsuleBorder>().Single(border => border.Name == "LittleNote");
        Check(!library.Bookmarks.Any(site => site.Url == url), "Use a fresh bookmark target.");
        try
        {
            foreach (var reply in new[] { "Bookmarked", "Already a bookmark" })
            {
                Check(preview.RunShortcut(Key.B, chord), "Ctrl+Shift+B adds the preview page.");
                await Idle(preview, token);
                Check(note.IsVisible && !note.IsHitTestVisible && note.Child is TextBlock line && line.Text == reply &&
                    library.Bookmarks.Count(site => site.Url == url) == 1 &&
                    !VisualChildren(preview).Concat(VisualChildren(behind)).OfType<TextBox>().Any(box =>
                        AutomationProperties.GetName(box) == "Bookmark name"), "Bookmark without an editor: " + reply);
            }
        }
        finally
        {
            if (library.Bookmarks.FirstOrDefault(site => site.Url == url) is { } site) library.RemoveBookmark(site);
        }
        Check(await page.Execute(LocalMovie) == "true", "The preview has a local video.");
        for (var n = 0; n < 100 && await page.Execute("!testMovie.paused && testMovie.readyState>=2") != "true"; n++)
            await Task.Delay(25, token);
        Check(await page.Execute("!testMovie.paused && testMovie.readyState>=2") == "true" &&
            preview.RunShortcut(Key.M, chord), "Ctrl+Shift+M targets the playing preview.");
        for (var n = 0; n < 100 && await page.Execute("testMovie.paused") != "true"; n++) await Task.Delay(25, token);
        Check(await page.Execute("testMovie.paused") == "true" && behind.Active == active &&
            tabs.SequenceEqual(behind.CurrentTabs), "Stop Sound pauses the preview and leaves the browser's tabs alone.");
    }
}
