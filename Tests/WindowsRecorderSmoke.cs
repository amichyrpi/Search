using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Windows.Automation;
using System.Windows.Threading;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseRecorder(App app, CancellationToken token)
    {
        Check(app.IsTest, "Recorder smoke requires an isolated test profile.");
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        listener.Start();
        var serving = ServeRecorder(listener, lifetime.Token);
        var origin = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        var oldPreferences = (app.Prefs.EnableDeveloperTools, app.Prefs.DeveloperToolsLite, app.Prefs.Welcomed);
        app.Prefs.EnableDeveloperTools = true;
        app.Prefs.DeveloperToolsLite = true;
        app.Prefs.Welcomed = true;
        var space = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N") };
        var window = app.OpenWindow(new WindowSession { Width = 1080, Height = 740, SpaceId = space.Id, Spaces = [space] });
        BrowserWindow? privateWindow = null;
        var files = Directory.CreateDirectory(Path.Combine(app.DataPath, "recorder-fixture-" + Guid.NewGuid().ToString("N")));
        var exported = Path.Combine(files.FullName, "captured.json");
        var imported = Path.Combine(files.FullName, "edited.json");
        try
        {
            var tab = window.OpenTab(origin + "/form?skip=capture-query#capture-fragment");
            var page = window.GetPage(tab);
            await Loaded(page, "/form");
            var core = page.Core!;
            var inspectorDocument = page.InspectorDocument;
            Check(window.CanShowRecorder, "Recorder must be available for the active regular HTTP page.");
            window.ShowWebInspector(page);
            Check(page.Inspector is not null, "The active fixture page must have an inspector.");
            await Idle(window, token);
            ClickInspectorTab(page.Inspector!, "Recorder");
            var pane = page.Inspector!.Recorder;
            await Until(() => pane.IsVisible, "The native Recorder tab did not open.");
            var settings = Find<CheckBox>("RecorderValues");
            Check(settings.IsChecked == false, "Typed values require explicit opt-in.");
            ClickControl("RecorderRecord");
            await Until(() => pane.Recording, "Recorder could not arm its isolated context.");
            await SendClick("name");
            await InspectorProtocol.Call(core, "Input.insertText", new { text = "quiet-default" }).WaitAsync(token);
            await Until(() => pane.Steps.Count >= 3, "The Recorder missed a trusted click.");
            ClickControl("RecorderStop");
            Check(!pane.Steps.Any(step => step.Action == RecorderAction.change), "Default capture excludes field values.");

            await page.Execute("document.getElementById('name').value = ''");
            settings.IsChecked = true;
            ClickControl("RecorderRecord");
            await Until(() => pane.Recording, "Recorder could not start its second session.");
            Check(await page.Execute("typeof window.searchRecorderStop") == "\"undefined\"",
                "The page cannot see Recorder's bridge or isolated state.");
            Check(await page.Execute("Object.getOwnPropertyNames(window).filter(name => /^SearchRecorder/.test(name)).length") == "0",
                "Recorder does not register a binding in the page world.");
            await page.Execute("""
                document.getElementById('synthetic').dispatchEvent(new MouseEvent('click', {bubbles:true,detail:1}));
                document.getElementById('name').dispatchEvent(new InputEvent('input', {bubbles:true,inputType:'insertText'}));
                document.getElementById('synthetic').dispatchEvent(new KeyboardEvent('keydown', {bubbles:true,key:'Enter'}));
                """);
            await SendClick("name");
            await InspectorProtocol.Call(core, "Input.insertText", new { text = "Ada" }).WaitAsync(token);
            await InspectorProtocol.Call(core, "Input.insertText", new { text = " Lovelace" }).WaitAsync(token);
            await Until(() => pane.Steps.Any(step => step.Value == "Ada Lovelace"), "Recorder missed the typed field value.");
            await SendClick("pass");
            await InspectorProtocol.Call(core, "Input.insertText", new { text = "hidden-password" }).WaitAsync(token);
            await SendClick("billing");
            await InspectorProtocol.Call(core, "Input.insertText", new { text = "hidden-payment" }).WaitAsync(token);
            var beforeFrame = pane.Steps.Count;
            await SendClick("child");
            await SendClick("send");
            await Loaded(page, "/done");
            await Until(() => pane.Steps.Any(step => step.Action == RecorderAction.click && step.Navigates),
                "Recorder missed the click’s navigation assertion.");
            await SendClick("done-button");
            await Until(() => pane.Steps.Count >= beforeFrame + 2, "Recorder did not rearm on the new document.");
            ClickControl("RecorderStop");
            Check(page.InspectorDocument > inspectorDocument && pane.Steps.Select(step => step.Action).SequenceEqual(
                new[] { RecorderAction.setViewport, RecorderAction.navigate, RecorderAction.click,
                    RecorderAction.change, RecorderAction.click, RecorderAction.click }),
                $"Unexpected captured sequence: {string.Join(", ", pane.Steps.Select(step => step.Summary))}");
            Check(pane.ExportFile(exported), "Recorder could not export its file.");
            var json = await File.ReadAllTextAsync(exported, token);
            Check(!new[] { "hidden-password", "hidden-payment", "capture-query", "capture-fragment", "#synthetic" }
                .Any(value => json.Contains(value, StringComparison.Ordinal)), "Sensitive or synthetic data appeared in the recording.");

            await File.WriteAllTextAsync(imported, """{"steps":[{"type":"navigate","url":"javascript:alert(1)"}]}""", token);
            Check(!pane.ImportFile(imported) && pane.Steps.Any(step => step.Value == "Ada Lovelace"),
                "A refused import preserves the existing recording.");
            await File.WriteAllTextAsync(imported, json.Replace("Ada Lovelace", "Grace Hopper", StringComparison.Ordinal), token);
            Check(pane.ImportFile(imported), "Recorder could not import the edited recording.");
            ClickControl("RecorderReplay");
            await Until(() => !pane.Busy, $"Replay did not finish: {pane.Status}");
            Check(pane.Status == "Replay finished" && page.Source is { AbsolutePath: "/done", Query: "?name=Grace+Hopper" } &&
                await page.Execute("document.body.dataset.replayed") == "\"yes\"",
                $"Replay did not change the field, submit the form and click after navigation. {pane.Status}");

            await File.WriteAllTextAsync(imported, $$"""
                {"steps":[{"type":"navigate","url":"{{origin}}/form"},
                          {"type":"change","selectors":[["#pass"]],"value":"blocked-value"},
                          {"type":"click","selectors":[["#send"]]}]}
                """, token);
            Check(pane.ImportFile(imported), "The bounded data file was refused before testing its page target.");
            ClickControl("RecorderReplay");
            await Until(() => !pane.Busy, "Protected-field replay did not stop.");
            Check(pane.Status.StartsWith("Step 2:", StringComparison.Ordinal) && page.Source?.AbsolutePath == "/form" &&
                await page.Execute("document.getElementById('pass').value") == "\"\"",
                "Replay stops at a protected field and leaves later steps untouched.");

            await File.WriteAllTextAsync(imported, """
                {"steps":[{"type":"waitForElement","selectors":[["#never"]]},
                          {"type":"change","selectors":[["#name"]],"value":"must-not-run"}]}
                """, token);
            Check(pane.ImportFile(imported), "Recorder could not import a wait step.");
            ClickControl("RecorderReplay");
            await Until(() => pane.Busy, "Recorder did not begin its wait.");
            ClickControl("RecorderStop");
            await Until(() => !pane.Busy, "Recorder did not cancel its wait.");
            Check(await page.Execute("document.getElementById('name').value") == "\"\"",
                "Cancelling replay leaves later actions untouched.");

            ClickControl("RecorderRecord");
            await Until(() => pane.Recording, "Recorder could not start before changing tabs.");
            var other = window.OpenTab(origin + "/done");
            await Loaded(window.GetPage(other), "/done");
            Check(!pane.Recording && !pane.Busy, "Backgrounding a tab stops its recording.");
            var count = pane.Steps.Count;
            await page.Execute("document.getElementById('synthetic').click()");
            Check(pane.Steps.Count == count, "The background recording stays stopped.");
            window.Select(tab);
            await Idle(window, token);
            ClickControl("RecorderRecord");
            await Until(() => pane.Recording, "Recorder could not restart before closing the dock.");
            window.CloseWebInspector();
            Check(!pane.Busy && pane.Steps.Count == 0, "Closing the inspector clears its in-memory recording.");

            privateWindow = app.OpenPrivateWindow(space.Profile, origin + "/form", focus: true);
            var privatePage = privateWindow.GetPage(privateWindow.Active!);
            await Loaded(privatePage, "/form");
            privateWindow.ShowWebInspector(privatePage);
            Check(!privateWindow.CanShowRecorder && privatePage.Inspector?.Recorder.IsVisible != true,
                "Recorder is unavailable in a private window.");

            T Find<T>(string id) where T : FrameworkElement => VisualChildren(window).OfType<T>().SingleOrDefault(item =>
                item.IsVisible && AutomationProperties.GetAutomationId(item) == id)
                ?? throw new InvalidOperationException($"The Recorder fixture could not find {id}.");

            void ClickControl(string id)
            {
                var button = Find<Button>(id);
                Check(button.IsEnabled, $"{id} should be available.");
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }

            async Task SendClick(string id)
            {
                var element = JsonSerializer.Serialize(id);
                var raw = await page.Execute($$"""
                    (() => {
                        const box = document.getElementById({{element}}).getBoundingClientRect();
                        return [box.x + box.width / 2, box.y + box.height / 2];
                    })()
                    """).WaitAsync(token);
                var points = JsonSerializer.Deserialize<double[]>(raw!)!;
                await InspectorProtocol.Call(core, "Input.dispatchMouseEvent",
                    new { type = "mousePressed", x = points[0], y = points[1], button = "left", clickCount = 1 }).WaitAsync(token);
                await InspectorProtocol.Call(core, "Input.dispatchMouseEvent",
                    new { type = "mouseReleased", x = points[0], y = points[1], button = "left", clickCount = 1 }).WaitAsync(token);
            }
        }
        finally
        {
            privateWindow?.Close();
            window.Close();
            (app.Prefs.EnableDeveloperTools, app.Prefs.DeveloperToolsLite, app.Prefs.Welcomed) = oldPreferences;
            lifetime.Cancel();
            await serving;
        }

        async Task Until(Func<bool> done, string reason)
        {
            for (var attempt = 0; attempt < 400; attempt++)
            {
                if (done()) return;
                await Task.Delay(50, token);
            }
            throw new InvalidOperationException(reason);
        }

        async Task Loaded(TabPage page, string path)
        {
            await page.StartAsync().WaitAsync(token);
            await Until(() => !page.Loading && page.Source?.AbsolutePath == path, $"The Recorder fixture did not load {path}.");
            Check(await page.Execute("document.readyState").WaitAsync(token) == "\"complete\"",
                $"The Recorder fixture did not finish loading {path}.");
        }
    }

    private const string RecorderForm = """
        <!doctype html><meta charset="utf-8"><title>Recorder fixture</title>
        <style>body{margin:12px} input,button,iframe{display:block;margin:6px} iframe{width:180px;height:60px}</style>
        <form action="/done"><input id="name" name="name"><button id="send">Send</button></form>
        <input id="pass" type="password"><input id="billing" autocomplete="cc-number">
        <button id="synthetic">Synthetic</button><iframe id="child" src="/frame"></iframe>
        <script>
        Document.prototype.querySelector = () => { throw Error('page selector replacement'); };
        CSS.escape = () => { throw Error('page CSS replacement'); };
        EventTarget.prototype.addEventListener = () => { throw Error('page listener replacement'); };
        JSON.stringify = () => { throw Error('page JSON replacement'); };
        </script>
        """;

    private static async Task ServeRecorder(TcpListener listener, CancellationToken token)
    {
        var clients = new List<Task>();
        try
        {
            while (true)
            {
                var client = await listener.AcceptTcpClientAsync(token);
                clients.RemoveAll(task => task.IsCompletedSuccessfully);
                clients.Add(ServeClient(client));
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        await Task.WhenAll(clients);

        async Task ServeClient(TcpClient client)
        {
            using (client)
            {
                try
                {
                    using var stream = client.GetStream();
                    using var reader = new StreamReader(stream);
                    var request = await reader.ReadLineAsync(token);
                    if (string.IsNullOrEmpty(request)) return;
                    while (await reader.ReadLineAsync(token) is { Length: > 0 }) { }
                    var path = request.Split(' ').ElementAtOrDefault(1)?.Split('?')[0];
                    var html = path switch
                    {
                        "/form" => RecorderForm,
                        "/done" => """<!doctype html><button id="done-button" onclick="document.body.dataset.replayed='yes'">Done</button>""",
                        "/frame" => """<!doctype html><button style="width:100%;height:40px">In a frame</button>""",
                        _ => ""
                    };
                    var bytes = Encoding.UTF8.GetBytes(html);
                    await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\n" +
                        $"Content-Length: {bytes.Length}\r\nContent-Type: text/html; charset=utf-8\r\nConnection: close\r\n\r\n"), token);
                    await stream.WriteAsync(bytes, token);
                }
                catch (Exception error) when (error is IOException or OperationCanceledException) { }
            }
        }
    }
}
