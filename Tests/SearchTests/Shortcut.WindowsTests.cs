using System.Text.Json;
using System.Windows.Automation;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseShortcutNavigation(App app, string origin, CancellationToken token)
    {
        Check(app.IsTest && new Uri(origin).IsLoopback, "Use only local pages and a disposable shortcut profile.");
        var prefs = app.Prefs;
        var before = (prefs.FloatingNewTab, prefs.NewTabEveryTime, prefs.NewTabsPrivate, prefs.SettingsPage,
            prefs.DarkenPages, prefs.CloseAfterHours);
        var old = prefs.Shortcuts.ToArray();
        prefs.Shortcuts.Clear();
        prefs.FloatingNewTab = prefs.NewTabsPrivate = false;
        prefs.NewTabEveryTime = true;
        var window = app.OpenWindow(new WindowSession { Width = 1040, Height = 750 }, show: false);
        window.ShowActivated = window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -30000;
        window.Show();
        try
        {
            CheckShortcutLayouts(window);
            foreach (var path in new[] { "/switch-one", "/switch-two", "/switch-three" })
            {
                var tab = window.OpenTab(origin + path);
                await WaitFor(window.GetPage(tab), path, token);
            }
            await ExerciseHeldSwitcher(window, token);
            var active = window.Active!;
            var page = window.GetPage(active);
            var count = window.CurrentTabs.Count();
            Check(!window.RunShortcut(Key.Space, ModifierKeys.Control), "Unassigned Ctrl+Space stays available.");
            window.ShowSettingsCategory("Keyboard & Mouse");
            await Idle(window, token);
            var view = VisualChildren(window).OfType<WpfSettings>().Single();
            Button NewTab() => VisualChildren(view).OfType<Button>().Single(button =>
                AutomationProperties.GetName(button) == "New tab shortcut");
            NewTab().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(view.RecordShortcut(Key.Space, ModifierKeys.Control), "Record Ctrl+Space for New tab.");
            var loaded = JsonSerializer.Deserialize<Preferences>(JsonSerializer.Serialize(prefs))!;
            Check(BrowserWindow.ParseShortcut(loaded.Shortcuts["newTab"], out var key, out var mods) &&
                key == Key.Space && mods == ModifierKeys.Control &&
                window.ShortcutOwner(Key.T, ModifierKeys.Control, "") == null, "Rebinding frees Ctrl+T and persists.");
            window.CloseSettings();
            Check(window.RunShortcut(Key.Space, ModifierKeys.Control), "The assigned chord reaches New tab.");
            await Idle(window, token);
            Check(window.CurrentTabs.Count() == count + 1 && window.Active?.Url == Address.Blank,
                "The assigned chord opens one new blank tab.");
            window.Select(active);
            window.ShowSettingsCategory("Keyboard & Mouse");
            await Idle(window, token);
            view = VisualChildren(window).OfType<WpfSettings>().Single();
            NewTab().ContextMenu.Items.OfType<MenuItem>().Single(item => (string)item.Header == "Reset to Default")
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            window.CloseSettings();
            Check(window.ShortcutOwner(Key.T, ModifierKeys.Control, "")?.Id == "newTab" &&
                window.ShortcutOwner(Key.Space, ModifierKeys.Control, "") == null, "Reset restores only the default key.");

            prefs.DarkenPages = false;
            prefs.CloseAfterHours = 0;
            window.ShowSettingsCategory("Keyboard & Mouse");
            await Idle(window, token);
            view = VisualChildren(window).OfType<WpfSettings>().Single();
            var hunt = VisualChildren(view).OfType<TextBox>().Single(box =>
                AutomationProperties.GetName(box) == "Search commands or keys");
            hunt.Text = "Darken This Site";
            Check(!VisualChildren(view).OfType<Button>().Any(button =>
                AutomationProperties.GetName(button) == "Darken This Site shortcut"),
                "Disabled page darkening hides its shortcut from editor search.");
            hunt.Text = "Pause Darkening";
            Check(!VisualChildren(view).OfType<Button>().Any(button =>
                AutomationProperties.GetName(button) == "Pause Darkening shortcut"),
                "Disabled page darkening hides its pause shortcut too.");
            hunt.Text = "Archived Tabs";
            Check(!VisualChildren(view).OfType<Button>().Any(button =>
                AutomationProperties.GetName(button).StartsWith("Archived Tabs", StringComparison.Ordinal)),
                "Archived Tabs is hidden when automatic tab closing is off.");

            prefs.DarkenPages = true;
            prefs.CloseAfterHours = 24;
            prefs.Shortcuts["view.dusk"] = "Ctrl+Alt+Shift+D";
            view.Refresh();
            await Idle(window, token);
            view = VisualChildren(window).OfType<WpfSettings>().Single();
            hunt = VisualChildren(view).OfType<TextBox>().Single(box =>
                AutomationProperties.GetName(box) == "Search commands or keys");
            hunt.Text = "Darken This Site";
            var dusk = VisualChildren(view).OfType<Button>().Single(button =>
                AutomationProperties.GetName(button) == "Darken This Site shortcut");
            Check(AutomationProperties.GetItemStatus(dusk) == "Ctrl+Alt+Shift+D" &&
                JsonSerializer.Deserialize<Preferences>(JsonSerializer.Serialize(prefs))!.Shortcuts["view.dusk"] == "Ctrl+Alt+Shift+D",
                "Re-enabling page darkening restores its persisted custom shortcut in the editor.");
            hunt.Text = "Ctrl + Alt + Shift + D";
            Check(VisualChildren(view).OfType<Button>().Any(button =>
                AutomationProperties.GetName(button) == "Darken This Site shortcut"),
                "Searching the restored custom key accepts the menu-style spacing.");
            hunt.Text = "Archived Tabs";
            Check(VisualChildren(view).OfType<Button>().Any(button =>
                AutomationProperties.GetName(button).StartsWith("Archived Tabs", StringComparison.Ordinal)),
                "Archived Tabs returns to editor search when automatic tab closing is enabled.");
            window.CloseSettings();

            prefs.Shortcuts["back"] = "Ctrl+Left";
            prefs.Shortcuts["forward"] = "Ctrl+Right";
            window.FocusAddress(true);
            await Idle(window, token);
            Check(AddressEditor(window).IsKeyboardFocused && !window.RunShortcut(Key.Left, ModifierKeys.Control) &&
                !window.RunShortcut(Key.Right, ModifierKeys.Control), "The native editor keeps rebound caret movement.");
            window.RunShortcut(Key.Escape, ModifierKeys.None);
            await Idle(window, token);
            page.FocusPage();
            await page.Execute("""
                (() => {
                    document.body.innerHTML = '<input id="edit" value="hello world">';
                    const input = document.getElementById("edit");
                    input.focus(); input.setSelectionRange(11,11);
                })()
                """);
            for (var n = 0; n < 100 && !page.PageEditorFocused; n++) await Task.Delay(20, token);
            Check(page.PageEditorFocused && !window.RunShortcut(Key.Left, ModifierKeys.Control) &&
                !window.RunShortcut(Key.Right, ModifierKeys.Control),
                "Web inputs keep rebound Ctrl+arrow keys without navigating.");
            foreach (var action in new[] { "keyDown", "keyUp" })
                await page.Core!.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent",
                    $$"""{"type":"{{action}}","modifiers":2,"key":"ArrowLeft","code":"ArrowLeft","windowsVirtualKeyCode":37}""").WaitAsync(token);
            Check(await page.Execute("document.getElementById('edit').selectionStart") == "6",
                "The renderer moves the caret one word to the left.");
            await page.Execute("document.getElementById('edit').blur()");
            for (var n = 0; n < 100 && page.PageEditorFocused; n++) await Task.Delay(20, token);
            Check(!page.PageEditorFocused && window.RunShortcut(Key.Left, ModifierKeys.Control),
                "Leaving the field returns the rebound navigation shortcut.");
            await Idle(window, token);
            await ExerciseHiddenEditorKeys(window, page, token);
        }
        finally
        {
            window.CloseRequested();
            (prefs.FloatingNewTab, prefs.NewTabEveryTime, prefs.NewTabsPrivate, prefs.SettingsPage,
                prefs.DarkenPages, prefs.CloseAfterHours) = before;
            prefs.Shortcuts.Clear();
            foreach (var (id, gesture) in old) prefs.Shortcuts[id] = gesture;
        }
    }
}
