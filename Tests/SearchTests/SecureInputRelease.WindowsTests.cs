namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseHiddenEditorKeys(BrowserWindow window, TabPage page, CancellationToken token)
    {
        var other = window.CurrentTabs.First(tab => tab != page.Tab && tab.Url != Address.Blank);
        var view = page.FindView;
        view.Focus();
        await page.Execute("""
            (() => {
                document.body.innerHTML = '<input type="password" autocomplete="off">';
                document.querySelector("input").focus();
            })()
            """);
        for (var n = 0; n < 100 && !page.PageEditorFocused; n++) await Task.Delay(20, token);
        Check(page.PageEditorFocused && (view.IsKeyboardFocusWithin || await page.Execute("document.hasFocus()") == "true"),
            "The active WebView has an empty focused password field.");
        window.Select(other);
        await Idle(window, token);
        Check(!view.IsVisible && !view.IsKeyboardFocusWithin && !page.PageEditorFocused,
            "Hiding the WebView releases keyboard focus and its editor shortcut guard.");
        window.FocusAddress(true);
        await Idle(window, token);
        var field = AddressEditor(window);
        Check(field.IsKeyboardFocused, "The new tab's own editor can take the keys.");
        page.SetVisible(false);
        Check(field.IsKeyboardFocused, "Hiding an unrelated view leaves the focused sibling alone.");
        window.RunShortcut(Key.Escape, ModifierKeys.None);
        window.Select(page.Tab);
        await Idle(window, token);
    }
}
