using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal static partial class SmokeTest
{
    // WebView2 owns the chooser and its completion. Intercept only this test
    // controller's dialogs, so no OS picker ever opens on the user's files.
    internal static async Task ExerciseFileChoice(App app, CancellationToken token)
    {
        Check(app.IsTest, "File choice uses a disposable browser profile.");
        var folder = Directory.CreateDirectory(Path.Combine(app.DataPath, "choice-" + Guid.NewGuid().ToString("N")));
        var selected = Path.Combine(folder.FullName, "selected.txt");
        File.WriteAllText(selected, "choice fixture");
        var file = Path.Combine(folder.FullName, "choose.html");
        File.WriteAllText(file, """
            <input id="pick" type="file">
            <script>
            window.answers = [];
            pick.oncancel = () => answers.push("cancel");
            pick.onchange = () => answers.push(pick.files[0]?.name);
            </script>
            """);
        var tab = new Tab { Url = new Uri(file).AbsoluteUri };
        var space = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N"), Tabs = [tab], ActiveId = tab.Id };
        var window = app.OpenWindow(new WindowSession { Spaces = [space], SpaceId = space.Id }, show: false);
        try
        {
            PresentTwinWindow(window);
            var page = window.GetPage(tab);
            await WaitFor(page, tab.Url, token);
            var core = page.Core!;
            Task<string> Send(string method, object parameters) =>
                core.CallDevToolsProtocolMethodAsync(method, JsonSerializer.Serialize(parameters)).WaitAsync(token);
            Task Pick() => Send("Runtime.evaluate", new { expression = "pick.showPicker()", userGesture = true });
            await Send("Page.enable", new { });
            await Send("Page.setInterceptFileChooserDialog", new { enabled = true, cancel = true });
            await Pick();
            Check(await page.Execute("answers") == """["cancel"]""", "The dismissed chooser reports cancellation once.");

            var receiver = core.GetDevToolsProtocolEventReceiver("Page.fileChooserOpened");
            var opened = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnOpen(object? sender, CoreWebView2DevToolsProtocolEventReceivedEventArgs args)
            {
                using var payload = JsonDocument.Parse(args.ParameterObjectAsJson);
                opened.TrySetResult(payload.RootElement.GetProperty("backendNodeId").GetInt32());
            }
            receiver.DevToolsProtocolEventReceived += OnOpen;
            try
            {
                await Send("Page.setInterceptFileChooserDialog", new { enabled = true });
                await Pick();
                var backendNodeId = await opened.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                await Send("DOM.setFileInputFiles", new { backendNodeId, files = new[] { selected } });
            }
            finally { receiver.DevToolsProtocolEventReceived -= OnOpen; }
            await Send("Page.setInterceptFileChooserDialog", new { enabled = false });
            Check(await page.Execute("answers") == """["cancel","selected.txt"]""",
                "A successful choice delivers the selected file once without a trailing cancellation.");
        }
        finally { window.CloseRequested(); }
    }
}
