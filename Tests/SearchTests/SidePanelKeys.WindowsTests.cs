using Microsoft.Web.WebView2.Wpf;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExercisePanelKeys(BrowserWindow owner, TabPage tab, WebView2CompositionControl panel,
        string origin, CancellationToken token)
    {
        var core = panel.CoreWebView2!;
        var url = origin + "/panel-autofocus";
        const string html = """
            <!doctype html><textarea autofocus></textarea>
            <script>document.querySelector("textarea").focus()</script>
            """;
        core.WebResourceRequested += (_, args) =>
        {
            if (args.Request.Uri == url)
                args.Response = core.Environment.CreateWebResourceResponse(
                    new MemoryStream(System.Text.Encoding.UTF8.GetBytes(html)), 200, "OK", "Content-Type: text/html");
        };
        var loaded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        core.NavigationCompleted += (_, args) =>
        {
            if (core.Source == url) loaded.TrySetResult(args.IsSuccess);
        };
        var field = new TextBox { Text = "Tab editor" };
        var host = (Grid)tab.View;
        host.Children.Add(field);
        try
        {
            await Idle(owner, token);
            Check(field.Focus() && field.IsKeyboardFocused && FocusManager.GetFocusedElement(owner) == field,
                "The neighboring editor holds keyboard focus.");
            core.Navigate(url);
            Check(await loaded.Task.WaitAsync(TimeSpan.FromSeconds(15), token), "The panel loaded a document with autofocus.");
            await Task.Delay(500, token);
            Check(await core.ExecuteScriptAsync("document.activeElement.tagName").WaitAsync(token) == "\"TEXTAREA\"",
                "The page actually focused its own textarea.");
            Check(FocusManager.GetFocusedElement(owner) == field && field.IsKeyboardFocused &&
                !panel.IsKeyboardFocusWithin, "Panel navigation leaves the neighboring editor its keys.");
            panel.Focus();
            await Idle(owner, token);
            var focused = await core.ExecuteScriptAsync("document.hasFocus()").WaitAsync(token);
            Check(!field.IsKeyboardFocused && (panel.IsKeyboardFocusWithin || focused == "true"),
                $"A deliberate focus transfer reaches the panel. Focusable={panel.Focusable}, panel={panel.IsKeyboardFocusWithin}, " +
                $"document={focused}, editor={field.IsKeyboardFocused}, keyboard={Keyboard.FocusedElement?.GetType().Name}.");
        }
        finally { host.Children.Remove(field); }
    }
}
